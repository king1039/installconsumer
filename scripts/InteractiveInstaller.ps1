param(
    [Parameter(Mandatory = $true)]
    [string]$PayloadPath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms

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
        throw "安装向导提前结束，以下字段未匹配：$($missing -join ', ')"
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
            Write-TaskProgress "读取安装进程树失败：$($_.Exception.Message)"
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
                Write-TaskProgress "发现 Setup 窗口 PID=$windowProcessId，但暂未关联到安装进程 PID=$($installerProcess.Id)。"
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

    foreach ($element in $Elements) {
        if (
            $element.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and
            $element.Current.Name -match "^\s*$Name\b"
        ) {
            return $element
        }
    }

    return $null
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
        throw "无法激活安装向导窗口。UI Automation SetFocus 错误：$focusError"
    }
}

function Invoke-WizardButton {
    param(
        [System.Windows.Automation.AutomationElement]$Button,
        [string]$WindowTitle
    )

    $pattern = $null
    if ($Button.TryGetCurrentPattern(
        [System.Windows.Automation.InvokePattern]::Pattern,
        [ref]$pattern
    )) {
        $pattern.Invoke()
        return
    }

    $shell = New-Object -ComObject WScript.Shell
    if (-not $shell.AppActivate($WindowTitle)) {
        throw "无法激活安装向导，不能点击 $($Button.Current.Name)。"
    }

    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
}

try {
    [System.IO.File]::WriteAllText($startedPath, 'started', $utf8)
    Write-TaskProgress '交互式安装任务已启动。'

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
                throw "安装程序在显示向导前退出，退出代码：$($result.exitCode)。"
            }
            $result.success = $true
            break
        }
        if (
            $null -eq $window -and
            ([DateTime]::UtcNow - $lastWindowWaitProgressAt).TotalSeconds -ge 10
        ) {
            Write-TaskProgress "等待识别安装向导窗口（安装进程 PID=$($installerProcess.Id)）。"
            $lastWindowWaitProgressAt = [DateTime]::UtcNow
        }
    }

    if (-not $result.success -and $null -eq $window) {
        throw "120 秒内未识别到安装向导窗口。安装进程 PID=$($installerProcess.Id)，请检查目标桌面是否解锁，以及进度日志中的 Setup 窗口 PID。"
    }

    Write-TaskProgress "已识别安装向导窗口：$($window.Current.Name)（PID=$($window.Current.ProcessId)）。"
    $pageNumber = 1
    $installClicked = $false

    while (-not $result.success -and [DateTime]::UtcNow -lt $deadline) {
        if (-not $installClicked) {
            Write-TaskProgress "正在检查第 $pageNumber 页的安装向导控件。"
        }
        $window = Get-SetupWindow
        if ($null -eq $window) {
            if ($installerProcess.WaitForExit(1000)) {
                $result.exitCode = $installerProcess.ExitCode
                Assert-RequiredFieldsMatched
                $result.success = $result.exitCode -in @(0, 1641, 3010)
                if (-not $result.success) {
                    $result.error = "安装程序退出代码 $($result.exitCode)。"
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
                throw "任务缺少字段 '$($field.Key)'，无法填写 '$($field.Label)'。"
            }
            $value = [string]$valueProperty.Value

            Write-TaskProgress "正在填写：$($field.Label)"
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
                throw "找不到字段 '$($field.Label)' 对应的输入框，已停止以避免误填其他字段。"
            }

            $valuePattern = $null
            if (-not $edit.TryGetCurrentPattern(
                [System.Windows.Automation.ValuePattern]::Pattern,
                [ref]$valuePattern
            )) {
                throw "字段 '$($field.Label)' 的输入框不支持自动填写。"
            }
            $valuePattern.SetValue($value)
            [void]$usedEditIds.Add(($edit.GetRuntimeId() -join '.'))
            [void]$matchedFieldKeys.Add($field.Key)
            Write-TaskProgress "已填写：$($field.Label)"
        }

        $finishButton = Get-WizardButton -Elements $elements -Name 'Finish'
        $installButton = Get-WizardButton -Elements $elements -Name 'Install'
        $nextButton = Get-WizardButton -Elements $elements -Name 'Next'

        if ($null -ne $finishButton) {
            Assert-RequiredFieldsMatched
            Write-TaskProgress '安装向导已到达 Finish 页面，正在点击 Finish。'
            Invoke-WizardButton -Button $finishButton -WindowTitle $window.Current.Name
            if (-not $installerProcess.WaitForExit(60000)) {
                throw '已点击 Finish，但安装程序未在 60 秒内退出。'
            }
            $result.exitCode = $installerProcess.ExitCode
            Assert-RequiredFieldsMatched
            $result.success = $result.exitCode -in @(0, 1641, 3010)
            if (-not $result.success) {
                $result.error = "安装程序退出代码 $($result.exitCode)。"
            } else {
                Write-TaskProgress '安装向导已完成。'
            }
            break
        }

        if ($null -ne $installButton) {
            Assert-RequiredFieldsMatched
            Write-TaskProgress '已到达安装页面，正在点击 Install。'
            Invoke-WizardButton -Button $installButton -WindowTitle $window.Current.Name
            $installClicked = $true
            Write-TaskProgress 'Install 已点击，等待安装完成...'
            Start-Sleep -Seconds 1
            continue
        }

        if ($null -ne $nextButton) {
            if ($matchedFields.Count -eq 0) {
                Write-TaskProgress "第 $pageNumber 页没有匹配的预设字段，保留默认值。"
            }
            Invoke-WizardButton -Button $nextButton -WindowTitle $window.Current.Name
            if (-not (Wait-ForPageChange -PreviousSignature $signature)) {
                throw "第 $pageNumber 页点击 Next 后 10 秒内未检测到页面变化。"
            }
            $pageNumber++
            continue
        }

        if ($installClicked) {
            Start-Sleep -Seconds 2
            continue
        }

        throw '向导页面没有可识别的 Next、Install 或 Finish 按钮。'
    }

    if (-not $result.success -and [DateTime]::UtcNow -ge $deadline) {
        $result.timedOut = $true
        $result.error = '交互式安装超过 2 小时，已超时。'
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
                        throw "安装向导进程 $($script:setupWindowProcessId) 在 10 秒内未能退出。"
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
                    throw "安装启动进程 $($installerProcess.Id) 在 10 秒内未能退出。"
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
            $stopError = "无法关闭失败的安装进程：$stopError"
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
