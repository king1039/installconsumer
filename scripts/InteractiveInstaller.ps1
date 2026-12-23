param(
    [Parameter(Mandatory = $true)]
    [string]$PayloadPath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class WizardMouse
{
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extraInfo);
}
"@

$payload = [System.IO.File]::ReadAllText($PayloadPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
$resultPath = [string]$payload.resultPath
$progressPath = [string]$payload.progressPath
$startedPath = [string]$payload.startedPath
$utf8 = [System.Text.UTF8Encoding]::new($false)
$result = [ordered]@{
    success = $false
    exitCode = $null
    error = $null
    timedOut = $false
}
$installerProcess = $null
$script:installerProcessIds = [System.Collections.Generic.HashSet[int]]::new()
$script:lastProcessTreeRefresh = [DateTime]::MinValue
$script:unmatchedSetupProcessIds = [System.Collections.Generic.HashSet[int]]::new()
$script:setupWindowProcessId = 0
$fieldMap = [ordered]@{
    'Location Shortcut'                   = 'installName'
    'Broker-URI'                          = 'brokerUrl'
    'Username (without domain as prefix)' = 'username'
    'Password'                            = 'password'
    'Data Source'                         = 'datasource'
    'Database Name'                       = 'databaseName'
    'Database Schema'                     = 'databaseSchema'
    'Source Queue'                        = 'sourceQueue'
}
$matchedFieldKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

function Assert-RequiredFieldsMatched {
    $missing = @($fieldMap.Values | Where-Object { -not $matchedFieldKeys.Contains($_) })
    if ($missing.Count -gt 0) {
        throw "The setup wizard ended before these fields were matched: $($missing -join ', ')"
    }
}

function Write-TaskProgress {
    param([string]$Message)

    [System.IO.File]::AppendAllText(
        $progressPath,
        $Message + [Environment]::NewLine,
        $utf8
    )
}

function Normalize-Label {
    param([string]$Name)

    return ($Name -replace '[：:]\s*$', '').Trim()
}

function Get-SetupWindow {
    if (
        $script:installerProcessIds.Count -gt 0 -and
        ([DateTime]::UtcNow - $script:lastProcessTreeRefresh).TotalSeconds -ge 2
    ) {
        $script:lastProcessTreeRefresh = [DateTime]::UtcNow
        try {
            $processes = @(Get-CimInstance -ClassName Win32_Process -ErrorAction Stop)
            $foundChild = $true
            while ($foundChild) {
                $foundChild = $false
                foreach ($process in $processes) {
                    if (
                        $script:installerProcessIds.Contains([int]$process.ParentProcessId) -and
                        $script:installerProcessIds.Add([int]$process.ProcessId)
                    ) {
                        $foundChild = $true
                    }
                }
            }
        } catch {
            Write-TaskProgress "Could not read the installer process tree: $($_.Exception.Message)"
        }
    }

    $windows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
        [System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.Condition]::TrueCondition
    )

    foreach ($window in $windows) {
        if (
            $window.Current.Name -like 'Setup -*'
        ) {
            $windowProcessId = [int]$window.Current.ProcessId
            if ($script:installerProcessIds.Contains($windowProcessId)) {
                $script:setupWindowProcessId = $windowProcessId
                return $window
            }
            if ($script:unmatchedSetupProcessIds.Add($windowProcessId)) {
                Write-TaskProgress "Found Setup window PID=$windowProcessId, but it is not yet associated with installer PID=$($installerProcess.Id)."
            }
        }
    }

    return $null
}

function Get-PageSignature {
    param([System.Windows.Automation.AutomationElement[]]$Elements)

    return (($Elements |
        Where-Object {
            -not $_.Current.IsOffscreen -and
            $_.Current.ControlType -in @(
                [System.Windows.Automation.ControlType]::Text,
                [System.Windows.Automation.ControlType]::Button,
                [System.Windows.Automation.ControlType]::Edit,
                [System.Windows.Automation.ControlType]::ComboBox,
                [System.Windows.Automation.ControlType]::CheckBox,
                [System.Windows.Automation.ControlType]::RadioButton
            )
        } |
        ForEach-Object {
            $rectangle = $_.Current.BoundingRectangle
            '{0}|{1}|{2}|{3}' -f
                $_.Current.ControlType.ProgrammaticName,
                $_.Current.Name,
                [int]$rectangle.X,
                [int]$rectangle.Y
        } |
        Sort-Object) -join '|')
}

function Wait-ForPageChange {
    param(
        [string]$PreviousSignature,
        [int]$TimeoutMilliseconds = 10000
    )

    $transitionDeadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMilliseconds)
    while ([DateTime]::UtcNow -lt $transitionDeadline) {
        Start-Sleep -Milliseconds 250
        $candidateWindow = Get-SetupWindow
        if ($null -eq $candidateWindow) {
            continue
        }
        $candidateElements = $candidateWindow.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition
        )
        $candidateSignature = Get-PageSignature -Elements $candidateElements
        if ($candidateSignature -cne $PreviousSignature) {
            return $true
        }
    }

    return $false
}

function Get-WizardButton {
    param(
        [System.Windows.Automation.AutomationElement[]]$Elements,
        [string]$Name
    )

    $fallbackButton = $null
    $buttonWithoutBounds = $null
    foreach ($element in $Elements) {
        if (
            $element.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and
            -not $element.Current.IsOffscreen -and
            $element.Current.IsEnabled -and
            $element.Current.Name -match "^\s*$Name\b"
        ) {
            $rectangle = $element.Current.BoundingRectangle
            if ($rectangle.Width -gt 0 -and $rectangle.Height -gt 0) {
                return $element
            }
            if ($element.Current.NativeWindowHandle -ne 0 -and $null -eq $fallbackButton) {
                $fallbackButton = $element
            } elseif ($null -eq $buttonWithoutBounds) {
                $buttonWithoutBounds = $element
            }
        }
    }

    if ($null -ne $fallbackButton) {
        return $fallbackButton
    }
    return $buttonWithoutBounds
}

function Set-WizardWindowFocus {
    param([System.Windows.Automation.AutomationElement]$Window)

    try {
        $Window.SetFocus()
        return
    } catch {
        $focusError = $_.Exception.Message
    }

    $shell = New-Object -ComObject WScript.Shell
    if (-not $shell.AppActivate([int]$Window.Current.ProcessId)) {
        throw "Could not activate the setup wizard window. UI Automation SetFocus error: $focusError"
    }
}

function Invoke-WizardButton {
    param(
        [System.Windows.Automation.AutomationElement]$Button,
        [string]$Name,
        [string]$PreviousSignature
    )

    $lastError = $null
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        $window = Get-SetupWindow
        if ($null -eq $window) {
            if ($Name -eq 'Finish' -or $installerProcess.HasExited) {
                return
            }
            $lastError = 'The setup wizard window is unavailable.'
            Write-TaskProgress "Attempt $attempt/3 to click $Name failed: $lastError"
            Start-Sleep -Seconds 1
            continue
        }
        $elements = $window.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition
        )
        if ((Get-PageSignature -Elements $elements) -cne $PreviousSignature) {
            Write-TaskProgress "The wizard page changed after requesting $Name; skipping a repeated click."
            return
        }

        $currentButton = Get-WizardButton -Elements $elements -Name $Name
        if ($null -eq $currentButton -or -not $currentButton.Current.IsEnabled) {
            $lastError = 'The button is missing or disabled.'
            Write-TaskProgress "Attempt $attempt/3 to click $Name failed: $lastError"
            Start-Sleep -Seconds 1
            continue
        }

        $actionStarted = $false
        $actionMethod = $null
        $pattern = $null
        try {
            if ($currentButton.TryGetCurrentPattern(
                [System.Windows.Automation.InvokePattern]::Pattern,
                [ref]$pattern
            )) {
                try {
                    $pattern.Invoke()
                    $actionStarted = $true
                    $actionMethod = 'UI Automation'
                } catch {
                    $lastError = $_.Exception.Message
                    Write-TaskProgress "Attempt $attempt/3: UI Automation could not click ${Name}: $lastError"
                }
            }
        } catch {
            $lastError = $_.Exception.Message
            Write-TaskProgress "Attempt $attempt/3: Could not access the $Name button through UI Automation: $lastError"
        }

        if (-not $actionStarted) {
            $windowHandle = [IntPtr]$currentButton.Current.NativeWindowHandle
            if ($windowHandle -ne [IntPtr]::Zero) {
                try {
                    $messageResult = [IntPtr]::Zero
                    $sendResult = [WizardMouse]::SendMessageTimeout(
                        $windowHandle,
                        [uint32]0x00F5,
                        [IntPtr]::Zero,
                        [IntPtr]::Zero,
                        [uint32]0x0002,
                        [uint32]1500,
                        [ref]$messageResult
                    )
                    if ($sendResult -ne [IntPtr]::Zero) {
                        $actionStarted = $true
                        $actionMethod = 'native button click'
                    } else {
                        $lastError = 'The native button click timed out.'
                    }
                } catch {
                    $lastError = $_.Exception.Message
                }
            }
        }

        if (-not $actionStarted) {
            $rectangle = $currentButton.Current.BoundingRectangle
            $x = [int]($rectangle.Left + ($rectangle.Width / 2))
            $y = [int]($rectangle.Top + ($rectangle.Height / 2))
            if ($rectangle.Width -gt 0 -and $rectangle.Height -gt 0 -and [WizardMouse]::SetCursorPos($x, $y)) {
                [WizardMouse]::mouse_event([uint32]2, [uint32]0, [uint32]0, [uint32]0, [UIntPtr]::Zero)
                [WizardMouse]::mouse_event([uint32]4, [uint32]0, [uint32]0, [uint32]0, [UIntPtr]::Zero)
                $actionStarted = $true
                $actionMethod = "screen coordinates ($x, $y)"
            } else {
                $lastError = 'The button has no clickable screen position.'
            }
        }

        if (-not $actionStarted) {
            $wizardHandle = [IntPtr]$window.Current.NativeWindowHandle
            if ($wizardHandle -ne [IntPtr]::Zero) {
                if ([WizardMouse]::GetForegroundWindow() -ne $wizardHandle) {
                    [void][WizardMouse]::SetForegroundWindow($wizardHandle)
                    Start-Sleep -Milliseconds 100
                }
                if ([WizardMouse]::GetForegroundWindow() -eq $wizardHandle) {
                    [WizardMouse]::keybd_event([byte]0x0D, [byte]0, [uint32]0, [UIntPtr]::Zero)
                    [WizardMouse]::keybd_event([byte]0x0D, [byte]0, [uint32]2, [UIntPtr]::Zero)
                    $actionStarted = $true
                    $actionMethod = 'Enter key'
                } else {
                    $lastError = 'Could not bring the setup wizard to the foreground.'
                }
            }
            if (-not $actionStarted) {
                Write-TaskProgress "Attempt $attempt/3 to click $Name failed: $lastError"
                Start-Sleep -Seconds 1
                continue
            }
        }

        if ($actionStarted) {
            Write-TaskProgress "Attempt $attempt/3: activated $Name via $actionMethod."
        }

        if ($Name -eq 'Install') {
            return
        }
        $transitionDeadline = [DateTime]::UtcNow.AddSeconds(3)
        while ([DateTime]::UtcNow -lt $transitionDeadline) {
            Start-Sleep -Milliseconds 200
            $updatedWindow = Get-SetupWindow
            if ($null -eq $updatedWindow) {
                return
            }
            $updatedElements = $updatedWindow.FindAll(
                [System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.Condition]::TrueCondition
            )
            if ((Get-PageSignature -Elements $updatedElements) -cne $PreviousSignature) {
                Write-TaskProgress "$Name click succeeded on attempt $attempt/3."
                return
            }
        }
        $lastError = "No wizard page change was detected after attempt $attempt."
        if ($attempt -lt 3) {
            Write-TaskProgress "$lastError Retrying $Name ($($attempt + 1)/3)."
        }
    }

    throw "Could not click $Name after 3 attempts. $lastError"
}

try {
    [System.IO.File]::WriteAllText($startedPath, 'started', $utf8)
    Write-TaskProgress 'Interactive installation task started.'

    $installerProcess = Start-Process -FilePath ([string]$payload.installerPath) -PassThru
    [void]$script:installerProcessIds.Add([int]$installerProcess.Id)
    $deadline = [DateTime]::UtcNow.AddMilliseconds([int]$payload.timeoutMilliseconds)
    $windowDeadline = [DateTime]::UtcNow.AddSeconds(120)
    $lastWindowWaitProgressAt = [DateTime]::UtcNow
    $window = $null

    while (
        $null -eq $window -and
        [DateTime]::UtcNow -lt $deadline -and
        [DateTime]::UtcNow -lt $windowDeadline
    ) {
        $processExited = $installerProcess.WaitForExit(500)
        $window = Get-SetupWindow
        if ($null -eq $window -and $processExited) {
            $result.exitCode = $installerProcess.ExitCode
            Assert-RequiredFieldsMatched
            if ($result.exitCode -notin @(0, 1641, 3010)) {
                throw "The installer exited before displaying the wizard. Exit code: $($result.exitCode)."
            }
            $result.success = $true
            break
        }
        if (
            $null -eq $window -and
            ([DateTime]::UtcNow - $lastWindowWaitProgressAt).TotalSeconds -ge 10
        ) {
            Write-TaskProgress "Waiting to identify the setup wizard window (installer PID=$($installerProcess.Id))."
            $lastWindowWaitProgressAt = [DateTime]::UtcNow
        }
    }

    if (-not $result.success -and $null -eq $window) {
        throw "The setup wizard window was not identified within 120 seconds. Installer PID=$($installerProcess.Id). Check that the target desktop is unlocked and review the Setup window PID in the progress log."
    }

    Write-TaskProgress "Setup wizard window identified: $($window.Current.Name) (PID=$($window.Current.ProcessId))."
    $pageNumber = 1
    $installClicked = $false

    while (-not $result.success -and [DateTime]::UtcNow -lt $deadline) {
        if (-not $installClicked) {
            Write-TaskProgress "Checking setup wizard page $pageNumber."
        }
        $window = Get-SetupWindow
        if ($null -eq $window) {
            if ($installerProcess.WaitForExit(1000)) {
                $result.exitCode = $installerProcess.ExitCode
                Assert-RequiredFieldsMatched
                $result.success = $result.exitCode -in @(0, 1641, 3010)
                if (-not $result.success) {
                    $result.error = "Installer exited with code $($result.exitCode)."
                }
                break
            }

            Start-Sleep -Milliseconds 500
            continue
        }

        Set-WizardWindowFocus -Window $window

        $elements = $window.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition
        )
        $signature = Get-PageSignature -Elements $elements

        $matchedFields = @()
        foreach ($label in $fieldMap.Keys) {
            foreach ($element in $elements) {
                if (
                    -not $element.Current.IsOffscreen -and
                    (Normalize-Label $element.Current.Name) -ieq $label
                ) {
                    $matchedFields += [pscustomobject]@{
                        Label = $label
                        Key   = $fieldMap[$label]
                        Top   = $element.Current.BoundingRectangle.Top
                        Left  = $element.Current.BoundingRectangle.Left
                    }
                    break
                }
            }
        }
        $matchedFields = @($matchedFields | Sort-Object Top)

        $editElements = @($elements | Where-Object {
            -not $_.Current.IsOffscreen -and
            $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Edit
        } | Sort-Object { $_.Current.BoundingRectangle.Top })
        $usedEditIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

        for ($index = 0; $index -lt $matchedFields.Count; $index++) {
            $field = $matchedFields[$index]
            $valueProperty = $payload.values.PSObject.Properties[$field.Key]
            if ($null -eq $valueProperty) {
                throw "Task is missing field '$($field.Key)', required to fill '$($field.Label)'."
            }
            $value = [string]$valueProperty.Value

            Write-TaskProgress "Filling: $($field.Label)"
            $edit = $null
            $bestDistance = [double]::PositiveInfinity
            foreach ($candidate in $editElements) {
                $candidateId = $candidate.GetRuntimeId() -join '.'
                if ($usedEditIds.Contains($candidateId)) {
                    continue
                }
                $rectangle = $candidate.Current.BoundingRectangle
                $verticalDistance = [Math]::Abs($rectangle.Top - $field.Top)
                if (
                    $verticalDistance -le 100 -and
                    $rectangle.Left -ge ($field.Left - 20) -and
                    $verticalDistance -lt $bestDistance
                ) {
                    $edit = $candidate
                    $bestDistance = $verticalDistance
                }
            }
            if ($null -eq $edit -and $editElements.Count -eq 1) {
                $edit = $editElements[0]
            }
            if ($null -eq $edit) {
                throw "Could not find the input for '$($field.Label)'. Stopped to avoid filling the wrong field."
            }

            $valuePattern = $null
            if (-not $edit.TryGetCurrentPattern(
                [System.Windows.Automation.ValuePattern]::Pattern,
                [ref]$valuePattern
            )) {
                throw "The input for '$($field.Label)' does not support automated entry."
            }
            $valuePattern.SetValue($value)
            [void]$usedEditIds.Add(($edit.GetRuntimeId() -join '.'))
            [void]$matchedFieldKeys.Add($field.Key)
            Write-TaskProgress "Filled: $($field.Label)"
        }

        $finishButton = Get-WizardButton -Elements $elements -Name 'Finish'
        $installButton = Get-WizardButton -Elements $elements -Name 'Install'
        $nextButton = Get-WizardButton -Elements $elements -Name 'Next'

        if ($null -ne $finishButton) {
            Assert-RequiredFieldsMatched
            Write-TaskProgress 'The setup wizard reached the Finish page. Clicking Finish.'
            Invoke-WizardButton -Button $finishButton -Name 'Finish' -PreviousSignature $signature
            if (-not $installerProcess.WaitForExit(60000)) {
                throw 'The installer did not exit within 60 seconds after Finish was clicked.'
            }
            $result.exitCode = $installerProcess.ExitCode
            Assert-RequiredFieldsMatched
            $result.success = $result.exitCode -in @(0, 1641, 3010)
            if (-not $result.success) {
                $result.error = "Installer exited with code $($result.exitCode)."
            } else {
                Write-TaskProgress 'Setup wizard completed.'
            }
            break
        }

        if ($null -ne $installButton) {
            Assert-RequiredFieldsMatched
            Write-TaskProgress 'Reached the installation page. Clicking Install.'
            Invoke-WizardButton -Button $installButton -Name 'Install' -PreviousSignature $signature
            $installClicked = $true
            Write-TaskProgress 'Install clicked; waiting for installation to finish...'
            Start-Sleep -Seconds 1
            continue
        }

        if ($null -ne $nextButton) {
            if ($matchedFields.Count -eq 0) {
                Write-TaskProgress "Page $pageNumber has no matching preset fields; keeping the defaults."
            }
            Invoke-WizardButton -Button $nextButton -Name 'Next' -PreviousSignature $signature
            if (-not (Wait-ForPageChange -PreviousSignature $signature)) {
                throw "No page change detected within 10 seconds after clicking Next on page $pageNumber."
            }
            $pageNumber++
            continue
        }

        if ($installClicked) {
            Start-Sleep -Seconds 2
            continue
        }

        throw 'The wizard page has no recognized Next, Install, or Finish button.'
    }

    if (-not $result.success -and [DateTime]::UtcNow -ge $deadline) {
        $result.timedOut = $true
        $result.error = 'Interactive installation timed out after 2 hours.'
    }
}
catch {
    $result.error = $_.Exception.Message
}
finally {
    if (-not $result.success -and $installerProcess) {
        $stopError = $null
        if ($script:setupWindowProcessId -gt 0 -and $script:setupWindowProcessId -ne $installerProcess.Id) {
            try {
                $windowProcess = Get-Process -Id $script:setupWindowProcessId -ErrorAction SilentlyContinue
                if ($windowProcess -and -not $windowProcess.HasExited) {
                    $windowProcess.Kill()
                    if (-not $windowProcess.WaitForExit(10000)) {
                        throw "Setup wizard process $($script:setupWindowProcessId) did not exit within 10 seconds."
                    }
                }
            } catch {
                $stopError = $_.Exception.Message
            }
        }
        try {
            if (-not $installerProcess.HasExited) {
                $installerProcess.Kill()
                if (-not $installerProcess.WaitForExit(10000)) {
                    throw "Installer launcher process $($installerProcess.Id) did not exit within 10 seconds."
                }
            }
        } catch {
            $stopError = if ($stopError) {
                "$stopError；$($_.Exception.Message)"
            } else {
                $_.Exception.Message
            }
        }
        if ($stopError) {
            $stopError = "Could not stop the failed installer process: $stopError"
            $result.error = if ($result.error) {
                "$($result.error)；$stopError"
            } else {
                $stopError
            }
        }
    }

    [System.IO.File]::WriteAllText(
        $resultPath,
        (ConvertTo-Json -InputObject $result -Compress -Depth 5),
        $utf8
    )
}

if (-not $result.success) {
    exit 1
}
