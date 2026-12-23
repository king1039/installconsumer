param(
    [Parameter(Mandatory = $true)]
    [string]$PayloadPath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms

$payload = Get-Content -LiteralPath $PayloadPath -Raw | ConvertFrom-Json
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
    $windows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
        [System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.Condition]::TrueCondition
    )

    foreach ($window in $windows) {
        if (
            $window.Current.ProcessId -eq $installerProcess.Id -and
            $window.Current.Name -like 'Setup -*'
        ) {
            return $window
        }
    }

    return $null
}

function Get-PageSignature {
    param([System.Windows.Automation.AutomationElement[]]$Elements)

    return (($Elements |
        Where-Object {
            -not $_.Current.IsOffscreen -and
            $_.Current.Name -and
            $_.Current.ControlType -in @(
                [System.Windows.Automation.ControlType]::Text,
                [System.Windows.Automation.ControlType]::Button
            )
        } |
        ForEach-Object { $_.Current.Name } |
        Sort-Object -Unique) -join '|')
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
    $deadline = [DateTime]::UtcNow.AddMilliseconds([int]$payload.timeoutMilliseconds)
    $window = $null

    while ($null -eq $window -and [DateTime]::UtcNow -lt $deadline) {
        if ($installerProcess.WaitForExit(500)) {
            $result.exitCode = $installerProcess.ExitCode
            Assert-RequiredFieldsMatched
            if ($result.exitCode -notin @(0, 1641, 3010)) {
                throw "安装程序在显示向导前退出，退出代码：$($result.exitCode)。"
            }
            $result.success = $true
            break
        }

        $window = Get-SetupWindow
    }

    if (-not $result.success -and $null -eq $window) {
        throw '等待安装向导窗口超时。请确认目标机上 IIS 应用程序池账号已登录且桌面未锁定。'
    }

    $lastSignature = $null
    $pageNumber = 1
    $installClicked = $false

    while (-not $result.success -and [DateTime]::UtcNow -lt $deadline) {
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

        $window.SetFocus()

        $elements = $window.FindAll(
            [System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition
        )
        $signature = Get-PageSignature -Elements $elements
        if ($null -ne $lastSignature -and $signature -eq $lastSignature) {
            throw '点击向导按钮后页面没有变化；请确认目标桌面处于解锁状态。'
        }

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
                    }
                    break
                }
            }
        }
        $matchedFields = @($matchedFields | Sort-Object Top)

        for ($index = 0; $index -lt $matchedFields.Count; $index++) {
            $field = $matchedFields[$index]
            $valueProperty = $payload.values.PSObject.Properties[$field.Key]
            if ($null -eq $valueProperty) {
                throw "任务缺少字段 '$($field.Key)'，无法填写 '$($field.Label)'。"
            }
            $value = [string]$valueProperty.Value
            [void]$matchedFieldKeys.Add($field.Key)

            [System.Windows.Forms.SendKeys]::SendWait('^a')
            if ($value.Length -gt 0) {
                [System.Windows.Forms.Clipboard]::SetText($value)
                [System.Windows.Forms.SendKeys]::SendWait('^v')
            }
            Start-Sleep -Milliseconds 250
            Write-TaskProgress "已填写：$($field.Label)"

            if ($index -lt ($matchedFields.Count - 1)) {
                [System.Windows.Forms.SendKeys]::SendWait('{TAB}')
            }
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
            $lastSignature = $signature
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
            $lastSignature = $signature
            Invoke-WizardButton -Button $nextButton -WindowTitle $window.Current.Name
            $pageNumber++
            Start-Sleep -Milliseconds 800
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
    if (-not $result.success -and $installerProcess -and -not $installerProcess.HasExited) {
        try {
            $installerProcess.Kill()
            $installerProcess.WaitForExit()
        } catch {
            $result.error = "无法关闭失败的安装进程：$($_.Exception.Message)"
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
