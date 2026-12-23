using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InstallConsumer.Services;

public sealed class WindowsRemoteExecutor(PortalStateStore store, ILogger<WindowsRemoteExecutor> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private const int InstallerTimeoutMilliseconds = 2 * 60 * 60 * 1000;
    private const string ProgressPrefix = "INSTALLCONSUMER_PROGRESS:";
    private static readonly Regex TargetPattern = new(
        @"^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private const string PowerShellScript = """
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $ErrorActionPreference = 'Stop'
        function Write-InstallProgress([string]$Message) {
            [Console]::Out.WriteLine('INSTALLCONSUMER_PROGRESS:' + $Message)
            [Console]::Out.Flush()
        }
        $payload = [IO.File]::ReadAllText($env:INSTALLCONSUMER_PAYLOAD, [Text.Encoding]::UTF8) | ConvertFrom-Json
        $result = [ordered]@{
            success = $false
            machineName = $null
            exitCode = $null
            error = $null
            timedOut = $false
        }
        function Protect-InstallError([string]$Message) {
            $safeMessage = [string]$Message
            if ($payload.ValuesJson) {
                $values = $payload.ValuesJson | ConvertFrom-Json
                $passwordProperty = $values.PSObject.Properties['password']
                if ($passwordProperty -and $passwordProperty.Value) {
                    $safeMessage = $safeMessage.Replace([string]$passwordProperty.Value, '[已脱敏]')
                }
            }
            $safeMessage = $safeMessage -replace '[\r\n]+', ' '
            if ($safeMessage.Length -gt 1000) {
                $safeMessage = $safeMessage.Substring(0, 1000) + '…'
            }
            return $safeMessage
        }
        $session = $null
        $remoteDirectory = $null
        try {
            Write-InstallProgress "PS> New-PSSession -ComputerName '$($payload.Target)' -Authentication Kerberos"
            $sessionOptions = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 300000
            $session = New-PSSession -ComputerName $payload.Target -Authentication Kerberos -SessionOption $sessionOptions -ErrorAction Stop
            $result.machineName = [string](Invoke-Command -Session $session -ScriptBlock { [Environment]::MachineName } -ErrorAction Stop)
            Write-InstallProgress "WinRM 连接成功：$($result.machineName)"
            if ($payload.Mode -eq 'test') {
                $result.success = $true
            } else {
                Write-InstallProgress 'PS> Invoke-Command：准备目标机临时目录'
                $remoteDirectory = [string](Invoke-Command -Session $session -ScriptBlock {
                    param([string]$TaskId)
                    $directory = Join-Path (Join-Path $env:TEMP 'InstallConsumer') $TaskId
                    New-Item -ItemType Directory -Path $directory -Force | Out-Null
                    $directory
                } -ArgumentList $payload.TaskId -ErrorAction Stop)
                $remoteInstaller = Join-Path $remoteDirectory 'installer.exe'
                Write-InstallProgress "PS> Copy-Item -ToSession '$([IO.Path]::GetFileName($payload.PackagePath))' -> '$remoteInstaller'"
                Copy-Item -ToSession $session -Path $payload.PackagePath -Destination $remoteInstaller -Force -ErrorAction Stop
                Write-InstallProgress '安装包复制完成。'
                $script:installResult = $null
                if ($payload.InstallerMode -eq 'interactiveWizard') {
                    Write-InstallProgress '交互式模式：在目标机已登录桌面会话中启动安装向导。'
                    Invoke-Command -Session $session -ScriptBlock {
                        param(
                            [string]$InstallerPath,
                            [string]$TaskId,
                            [string]$ValuesJson,
                            [string]$AutomationScript,
                            [int]$TimeoutMilliseconds
                        )

                        $taskName = "InstallConsumer-$($TaskId -replace '[^A-Za-z0-9_-]', '')"
                        $taskRegistered = $false
                        $response = $null
                        $operationError = $null
                        $taskCleanupError = $null
                        $setupWindowProcessId = 0
                        try {
                            $taskDirectory = Join-Path (Join-Path $env:TEMP 'InstallConsumer') $TaskId
                            $runnerPath = Join-Path $taskDirectory 'InteractiveInstaller.ps1'
                            $runnerPayloadPath = Join-Path $taskDirectory 'interactive-payload.json'
                            $resultPath = Join-Path $taskDirectory 'interactive-result.json'
                            $progressPath = Join-Path $taskDirectory 'interactive-progress.log'
                            $startedPath = Join-Path $taskDirectory 'interactive-started.flag'
                            $utf8 = [System.Text.UTF8Encoding]::new($false)
                            $scriptUtf8 = [System.Text.UTF8Encoding]::new($true)
                            $values = $ValuesJson | ConvertFrom-Json
                            $runnerPayload = [ordered]@{
                                installerPath = $InstallerPath
                                values = $values
                                resultPath = $resultPath
                                progressPath = $progressPath
                                startedPath = $startedPath
                                timeoutMilliseconds = $TimeoutMilliseconds
                            }
                            [IO.File]::WriteAllText(
                                $runnerPath,
                                $AutomationScript,
                                $scriptUtf8
                            )
                            [IO.File]::WriteAllText(
                                $runnerPayloadPath,
                                (ConvertTo-Json -InputObject $runnerPayload -Compress -Depth 5),
                                $utf8
                            )
                            Remove-Item -LiteralPath $resultPath, $progressPath, $startedPath -Force -ErrorAction SilentlyContinue

                            $identity = [Security.Principal.WindowsIdentity]::GetCurrent().Name
                            $powerShellPath = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
                            $actionArguments = '-NoLogo -NoProfile -STA -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}" -PayloadPath "{1}"' -f $runnerPath, $runnerPayloadPath
                            $action = New-ScheduledTaskAction -Execute $powerShellPath -Argument $actionArguments -WorkingDirectory $taskDirectory
                            $principal = New-ScheduledTaskPrincipal -UserId $identity -LogonType Interactive -RunLevel Highest
                            $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::FromMilliseconds($TimeoutMilliseconds + 30000)) -MultipleInstances IgnoreNew
                            $definition = New-ScheduledTask -Action $action -Principal $principal -Settings $settings
                            Register-ScheduledTask -TaskName $taskName -InputObject $definition -Force -ErrorAction Stop | Out-Null
                            $taskRegistered = $true
                            Start-ScheduledTask -TaskName $taskName -ErrorAction Stop

                            $watch = [Diagnostics.Stopwatch]::StartNew()
                            $progressOffset = 0
                            $lastProgressAt = [DateTime]::UtcNow
                            $lastProgressMessage = '等待交互安装脚本启动。'
                            $started = $false
                            $installPhaseStarted = $false
                            while ($watch.ElapsedMilliseconds -lt ($TimeoutMilliseconds + 60000)) {
                                if (Test-Path -LiteralPath $startedPath) {
                                    $started = $true
                                }
                                if (Test-Path -LiteralPath $progressPath) {
                                    $progressText = [IO.File]::ReadAllText($progressPath, [Text.Encoding]::UTF8)
                                    if ($progressText.Length -gt $progressOffset) {
                                        $newText = $progressText.Substring($progressOffset)
                                        $progressOffset = $progressText.Length
                                        foreach ($line in ($newText -split "`r?`n")) {
                                            if ($line.Length -gt 0) {
                                                $lastProgressAt = [DateTime]::UtcNow
                                                $lastProgressMessage = $line
                                                if ($line -match '已识别安装向导窗口：.*PID=(\d+)') {
                                                    $setupWindowProcessId = [int]$Matches[1]
                                                }
                                                if ($line -like 'Install 已点击*') {
                                                    $installPhaseStarted = $true
                                                }
                                                [pscustomobject]@{ kind = 'progress'; message = $line }
                                            }
                                        }
                                    }
                                }
                                if (Test-Path -LiteralPath $resultPath) {
                                    $automationResult = [IO.File]::ReadAllText($resultPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
                                    $response = [pscustomobject]@{
                                        kind = 'result'
                                        success = [bool]$automationResult.success
                                        exitCode = $automationResult.exitCode
                                        timedOut = [bool]$automationResult.timedOut
                                        error = $automationResult.error
                                    }
                                    break
                                }
                                if (-not $started -and $watch.Elapsed.TotalSeconds -ge 30) {
                                    throw "交互安装任务未启动。请确认目标机上 IIS 应用程序池账号 '$identity' 已登录且桌面未锁定。"
                                }
                                if (
                                    $started -and
                                    -not $installPhaseStarted -and
                                    ([DateTime]::UtcNow - $lastProgressAt).TotalSeconds -ge 60
                                ) {
                                    $scheduledTask = Get-ScheduledTask -TaskName $taskName -ErrorAction Stop
                                    if ($scheduledTask.State -eq 'Running') {
                                        Stop-ScheduledTask -TaskName $taskName -ErrorAction Stop
                                    }
                                    throw "交互安装步骤超过 60 秒没有进度。最后状态：$lastProgressMessage"
                                }
                                if ($started -and $watch.Elapsed.TotalSeconds -ge 10) {
                                    $scheduledTask = Get-ScheduledTask -TaskName $taskName -ErrorAction Stop
                                    if ($scheduledTask.State -ne 'Running') {
                                        $taskInfo = Get-ScheduledTaskInfo -TaskName $taskName -ErrorAction Stop
                                        throw "交互安装任务已提前退出，未返回结果。Task Scheduler 结果码：$($taskInfo.LastTaskResult)。"
                                    }
                                }
                                if ($watch.ElapsedMilliseconds -ge ($TimeoutMilliseconds + 30000)) {
                                    $scheduledTask = Get-ScheduledTask -TaskName $taskName -ErrorAction Stop
                                    if ($scheduledTask.State -eq 'Running') {
                                        Stop-ScheduledTask -TaskName $taskName -ErrorAction Stop
                                    }
                                    $response = [pscustomobject]@{
                                        kind = 'result'
                                        success = $false
                                        exitCode = $null
                                        timedOut = $true
                                        error = '交互式安装运行超过 2 小时，已超时。'
                                    }
                                    break
                                }
                                Start-Sleep -Seconds 2
                            }

                            if ($null -eq $response) {
                                throw '交互式安装任务未返回结果。'
                            }
                        } catch {
                            $operationError = $_.Exception.Message
                        } finally {
                            if ($taskRegistered) {
                                try {
                                    $scheduledTask = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
                                    if ($null -ne $scheduledTask) {
                                        $mustStop = $null -eq $response -or $response.timedOut -or -not $response.success
                                        if ($scheduledTask.State -eq 'Running' -and $mustStop) {
                                            Stop-ScheduledTask -TaskName $taskName -ErrorAction Stop
                                        }
                                        $stopDeadline = [DateTime]::UtcNow.AddSeconds(10)
                                        while (
                                            $scheduledTask.State -eq 'Running' -and
                                            [DateTime]::UtcNow -lt $stopDeadline
                                        ) {
                                            Start-Sleep -Milliseconds 250
                                            $scheduledTask = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
                                            if ($null -eq $scheduledTask) {
                                                break
                                            }
                                        }
                                        if ($null -ne $scheduledTask -and $scheduledTask.State -eq 'Running') {
                                            Stop-ScheduledTask -TaskName $taskName -ErrorAction Stop
                                            $stopDeadline = [DateTime]::UtcNow.AddSeconds(10)
                                            while (
                                                $scheduledTask.State -eq 'Running' -and
                                                [DateTime]::UtcNow -lt $stopDeadline
                                            ) {
                                                Start-Sleep -Milliseconds 250
                                                $scheduledTask = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
                                                if ($null -eq $scheduledTask) {
                                                    break
                                                }
                                            }
                                        }
                                        if ($null -ne $scheduledTask -and $scheduledTask.State -eq 'Running') {
                                            throw '停止交互安装计划任务后，进程在 10 秒内仍未退出。'
                                        }
                                        if ($mustStop -and $setupWindowProcessId -gt 0) {
                                            $windowProcess = Get-Process -Id $setupWindowProcessId -ErrorAction SilentlyContinue
                                            if ($windowProcess) {
                                                Stop-Process -Id $setupWindowProcessId -Force -ErrorAction Stop
                                                if (-not $windowProcess.WaitForExit(10000)) {
                                                    throw "安装向导进程 $setupWindowProcessId 在 10 秒内未能退出。"
                                                }
                                            }
                                        }
                                        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
                                    }
                                } catch {
                                    $taskCleanupError = $_.Exception.Message
                                }
                            }
                        }

                        if ($operationError) {
                            $response = [pscustomobject]@{
                                kind = 'result'
                                success = $false
                                exitCode = $null
                                timedOut = $false
                                error = $operationError
                            }
                        }
                        if ($taskCleanupError) {
                            $cleanupMessage = "计划任务清理失败：$taskCleanupError"
                            if ($null -eq $response) {
                                $response = [pscustomobject]@{
                                    kind = 'result'
                                    success = $false
                                    exitCode = $null
                                    timedOut = $false
                                    error = $cleanupMessage
                                }
                            } else {
                                $response.success = $false
                                $response.error = if ($response.error) {
                                    "$($response.error)；$cleanupMessage"
                                } else {
                                    $cleanupMessage
                                }
                            }
                        }
                        $response
                    } -ArgumentList $remoteInstaller, $payload.TaskId, $payload.ValuesJson, $payload.AutomationScript, $payload.TimeoutMilliseconds -ErrorAction Stop | ForEach-Object {
                        if ($_.kind -eq 'progress') {
                            Write-InstallProgress $_.message
                        } else {
                            $script:installResult = $_
                        }
                    }
                } else {
                    Write-InstallProgress 'PS> Process.Start(installer.exe, [安装参数已隐藏])'
                    Write-InstallProgress '通过 WinRM 静默启动安装程序。'
                    Invoke-Command -Session $session -ScriptBlock {
                        param([string]$InstallerPath, [string]$ArgumentsJson, [int]$TimeoutMilliseconds)
                        function ConvertTo-CommandLineArgument([string]$Argument) {
                            if ($Argument.Length -gt 0 -and $Argument -notmatch '[\s"]') {
                                return $Argument
                            }
                            $builder = New-Object System.Text.StringBuilder
                            [void]$builder.Append([char]34)
                            $backslashes = 0
                            foreach ($character in $Argument.ToCharArray()) {
                                if ($character -eq [char]92) {
                                    $backslashes++
                                    continue
                                }
                                if ($character -eq [char]34) {
                                    for ($i = 0; $i -lt ($backslashes * 2 + 1); $i++) {
                                        [void]$builder.Append([char]92)
                                    }
                                    [void]$builder.Append([char]34)
                                } else {
                                    for ($i = 0; $i -lt $backslashes; $i++) {
                                        [void]$builder.Append([char]92)
                                    }
                                    [void]$builder.Append($character)
                                }
                                $backslashes = 0
                            }
                            for ($i = 0; $i -lt ($backslashes * 2); $i++) {
                                [void]$builder.Append([char]92)
                            }
                            [void]$builder.Append([char]34)
                            $builder.ToString()
                        }

                        $installerArguments = @($ArgumentsJson | ConvertFrom-Json)
                        $startInfo = New-Object System.Diagnostics.ProcessStartInfo
                        $startInfo.FileName = $InstallerPath
                        $startInfo.WorkingDirectory = [IO.Path]::GetDirectoryName($InstallerPath)
                        $startInfo.Arguments = [string]::Join(' ', @($installerArguments | ForEach-Object {
                            ConvertTo-CommandLineArgument ([string]$_)
                        }))
                        $startInfo.UseShellExecute = $false
                        $startInfo.CreateNoWindow = $true
                        $process = [Diagnostics.Process]::Start($startInfo)
                        if ($null -eq $process) {
                            throw '目标服务器未能创建安装进程。'
                        }
                        try {
                            [pscustomobject]@{
                                kind = 'progress'
                                message = "目标服务器已创建安装进程，PID=$($process.Id)。正在等待其退出。"
                            }
                            $stopwatch = [Diagnostics.Stopwatch]::StartNew()
                            while ($true) {
                                $remainingMilliseconds = $TimeoutMilliseconds - [int]$stopwatch.ElapsedMilliseconds
                                if ($remainingMilliseconds -le 0) {
                                    if (-not $process.HasExited) {
                                        $process.Kill()
                                        if (-not $process.WaitForExit(10000)) {
                                            throw '安装进程被终止后仍未退出（10 秒超时）。'
                                        }
                                    }
                                    return [pscustomobject]@{ kind = 'result'; exitCode = $null; timedOut = $true }
                                }
                                $waitMilliseconds = [Math]::Min(60000, $remainingMilliseconds)
                                if ($process.WaitForExit($waitMilliseconds)) {
                                    break
                                }
                                [pscustomobject]@{
                                    kind = 'progress'
                                    message = "安装程序仍在运行，已等待 $([int]$stopwatch.Elapsed.TotalMinutes) 分钟。"
                                }
                            }
                            return [pscustomobject]@{ kind = 'result'; exitCode = $process.ExitCode; timedOut = $false }
                        } finally {
                            $process.Dispose()
                        }
                    } -ArgumentList $remoteInstaller, $payload.ArgumentsJson, $payload.TimeoutMilliseconds -ErrorAction Stop | ForEach-Object {
                        if ($_.kind -eq 'progress') {
                            Write-InstallProgress $_.message
                        } else {
                            $script:installResult = $_
                        }
                    }
                }
                $installResult = $script:installResult
                $result.exitCode = $installResult.exitCode
                $result.timedOut = [bool]$installResult.timedOut
                if ($null -ne $result.exitCode) {
                    Write-InstallProgress "安装程序已退出，退出代码：$($result.exitCode)"
                } elseif ($installResult.error) {
                    Write-InstallProgress "交互安装未完成：$($installResult.error)"
                }
                $result.success = -not $result.timedOut -and $result.exitCode -in @(0, 1641, 3010)
                if ($payload.InstallerMode -eq 'interactiveWizard') {
                    $result.success = $result.success -and [bool]$installResult.success
                }
                if ($result.timedOut) {
                    $result.error = '安装程序运行超过 2 小时，已终止。'
                } elseif (-not $result.success) {
                    $result.error = if ($installResult.error) { [string]$installResult.error } else { "安装程序退出代码 $($result.exitCode)。" }
                }
            }
        } catch {
            $result.error = $_.Exception.Message
        } finally {
            if ($session) {
                if ($remoteDirectory -and $result.exitCode -ne 1641) {
                    try {
                        Write-InstallProgress 'PS> Remove-Item -LiteralPath <目标机临时目录>'
                        Invoke-Command -Session $session -ScriptBlock {
                            param([string]$Directory)
                            $cleanupDeadline = [DateTime]::UtcNow.AddSeconds(15)
                            $lastCleanupError = $null
                            while ([DateTime]::UtcNow -lt $cleanupDeadline) {
                                try {
                                    if (Test-Path -LiteralPath $Directory) {
                                        Remove-Item -LiteralPath $Directory -Recurse -Force -ErrorAction Stop
                                    }
                                    return
                                } catch {
                                    $lastCleanupError = $_.Exception.Message
                                    Start-Sleep -Milliseconds 500
                                }
                            }
                            throw "等待目标机临时目录释放超时（15 秒）：$lastCleanupError"
                        } -ArgumentList $remoteDirectory -ErrorAction Stop
                        Write-InstallProgress '目标机临时文件已清理。'
                    } catch {
                        $result.success = $false
                        $cleanupError = "无法清理目标服务器上的安装临时文件：$($_.Exception.Message)"
                        $result.error = if ($result.error) {
                            "$($result.error)；$cleanupError"
                        } else {
                            $cleanupError
                        }
                    }
                }
                Remove-PSSession -Session $session -ErrorAction SilentlyContinue
            }
        }
        if (-not $result.success) {
            if (-not $result.error) {
                $result.error = '远程执行未成功，未提供错误详情。'
            }
            $result.error = Protect-InstallError ([string]$result.error)
            Write-InstallProgress "失败详情：$($result.error)"
        }
        [Console]::Out.WriteLine((ConvertTo-Json -InputObject $result -Compress -Depth 5))
        if (-not $result.success) {
            exit 1
        }
        """;

    public async Task<RemoteExecutionResult> TestConnectionAsync(string target, CancellationToken cancellationToken)
    {
        var result = await RunPowerShellAsync(
            new PowerShellPayload("test", target, null, null, null, null, null, null, 0),
            TimeSpan.FromSeconds(60),
            cancellationToken);
        return result with { ExitCode = null };
    }

    public static bool IsValidTarget(string target) =>
        !string.IsNullOrWhiteSpace(target) &&
        !IPAddress.TryParse(target, out _) &&
        TargetPattern.IsMatch(target);

    public Task<RemoteExecutionResult> InstallAsync(
        string target,
        string taskId,
        string packagePath,
        string executionMode,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken,
        Func<string, Task> progressCallback) =>
        RunPowerShellAsync(
            new PowerShellPayload(
                "install",
                target,
                taskId,
                packagePath,
                executionMode,
                JsonSerializer.Serialize(arguments),
                JsonSerializer.Serialize(values),
                executionMode == "interactiveWizard" ? ReadInteractiveInstallerScript() : null,
                InstallerTimeoutMilliseconds),
            TimeSpan.FromMilliseconds(InstallerTimeoutMilliseconds + 60_000),
            cancellationToken,
            progressCallback);

    private static string ReadInteractiveInstallerScript()
    {
        using var resource = typeof(WindowsRemoteExecutor).Assembly.GetManifestResourceStream(
            "InstallConsumer.InteractiveInstaller.ps1")
            ?? throw new InvalidOperationException("Interactive installer script resource is missing.");
        using var reader = new StreamReader(resource, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private async Task<RemoteExecutionResult> RunPowerShellAsync(
        PowerShellPayload payload,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<string, Task>? progressCallback = null)
    {
        var jobDirectory = Path.Combine(store.DataDirectory, "remote-jobs");
        Directory.CreateDirectory(jobDirectory);
        var jobId = Guid.NewGuid().ToString("N");
        var payloadPath = Path.Combine(jobDirectory, $"{jobId}.json");
        var scriptPath = Path.Combine(jobDirectory, $"{jobId}.ps1");
        try
        {
            await File.WriteAllTextAsync(
                payloadPath,
                JsonSerializer.Serialize(payload, JsonOptions),
                new UTF8Encoding(false),
                cancellationToken);
            await File.WriteAllTextAsync(
                scriptPath,
                PowerShellScript,
                new UTF8Encoding(true),
                cancellationToken);

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = jobDirectory
                }
            };
            process.StartInfo.Environment["INSTALLCONSUMER_PAYLOAD"] = payloadPath;
            process.StartInfo.ArgumentList.Add("-NoLogo");
            process.StartInfo.ArgumentList.Add("-NoProfile");
            process.StartInfo.ArgumentList.Add("-NonInteractive");
            process.StartInfo.ArgumentList.Add("-ExecutionPolicy");
            process.StartInfo.ArgumentList.Add("Bypass");
            process.StartInfo.ArgumentList.Add("-File");
            process.StartInfo.ArgumentList.Add(scriptPath);

            if (!process.Start())
            {
                return RemoteExecutionResult.Failed("无法启动 Windows PowerShell。");
            }

            var outputTask = ReadPowerShellOutputAsync(process.StandardOutput, progressCallback, payload.ValuesJson);
            var errorTask = ReadPowerShellErrorAsync(process.StandardError, progressCallback, payload.ValuesJson);
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try
                    {
                        await process.WaitForExitAsync(shutdownTimeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        logger.LogError("PowerShell process {ProcessId} did not exit within 10 seconds after termination.", process.Id);
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                return RemoteExecutionResult.Failed("远程操作超时。");
            }

            await Task.WhenAll(outputTask, errorTask).WaitAsync(TimeSpan.FromSeconds(10));
            var output = await outputTask;
            var errorOutput = await errorTask;
            var result = ParseResult(output);
            if (result is not null)
            {
                return result;
            }

            logger.LogWarning(
                "PowerShell remoting exited with code {ExitCode}; stderr length {ErrorLength}.",
                process.ExitCode,
                errorOutput.Length);
            var errorDetail = RedactPassword(errorOutput.Trim(), payload.ValuesJson);
            if (errorDetail.Length > 2000)
            {
                errorDetail = errorDetail[..2000] + "…";
            }
            var errorMessage = process.ExitCode == 0
                ? "远程操作没有返回有效结果。"
                : $"PowerShell 远程操作失败，退出代码 {process.ExitCode}。";
            if (errorDetail.Length > 0)
            {
                errorMessage += $" 错误详情：{errorDetail}";
            }
            return RemoteExecutionResult.Failed(
                errorMessage);
        }
        finally
        {
            File.Delete(payloadPath);
            File.Delete(scriptPath);
        }
    }

    private static string RedactPassword(string text, string? valuesJson)
    {
        if (text.Length == 0 || string.IsNullOrEmpty(valuesJson)) return text;
        try
        {
            using var values = JsonDocument.Parse(valuesJson);
            foreach (var property in values.RootElement.EnumerateObject())
            {
                if (
                    string.Equals(property.Name, "password", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String &&
                    property.Value.GetString() is { Length: > 0 } password)
                {
                    return text.Replace(password, "[已脱敏]", StringComparison.Ordinal);
                }
            }
        }
        catch (JsonException)
        {
            return text;
        }
        return text;
    }

    private static async Task<string> ReadPowerShellOutputAsync(
        StreamReader reader,
        Func<string, Task>? progressCallback,
        string? valuesJson)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith(ProgressPrefix, StringComparison.Ordinal))
            {
                if (progressCallback is not null)
                {
                    await progressCallback(line[ProgressPrefix.Length..]);
                }
                continue;
            }
            output.AppendLine(line);
            if (
                progressCallback is not null &&
                line.Length > 0 &&
                !IsPowerShellResultLine(line))
            {
                var message = RedactPassword(line, valuesJson);
                if (message.Length > 2000) message = message[..2000] + "…";
                await progressCallback($"PowerShell: {message}");
            }
        }
        return output.ToString();
    }

    private static async Task<string> ReadPowerShellErrorAsync(
        StreamReader reader,
        Func<string, Task>? progressCallback,
        string? valuesJson)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            output.AppendLine(line);
            if (progressCallback is not null && line.Length > 0)
            {
                var message = RedactPassword(line, valuesJson);
                if (message.Length > 2000) message = message[..2000] + "…";
                await progressCallback($"PowerShell 错误: {message}");
            }
        }
        return output.ToString();
    }

    private static bool IsPowerShellResultLine(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("success", out _) &&
                document.RootElement.TryGetProperty("error", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static RemoteExecutionResult? ParseResult(string output)
    {
        var json = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (json is null) return null;
        try
        {
            var result = JsonSerializer.Deserialize<PowerShellResult>(json, JsonOptions);
            if (result is null) return null;
            return new RemoteExecutionResult(
                result.Success,
                result.MachineName,
                result.ExitCode,
                result.Error,
                result.TimedOut);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record PowerShellPayload(
        string Mode,
        string Target,
        string? TaskId,
        string? PackagePath,
        string? InstallerMode,
        string? ArgumentsJson,
        string? ValuesJson,
        string? AutomationScript,
        int TimeoutMilliseconds);

    private sealed record PowerShellResult(
        bool Success,
        string? MachineName,
        int? ExitCode,
        string? Error,
        bool TimedOut);
}

public sealed record RemoteExecutionResult(
    bool Success,
    string? MachineName,
    int? ExitCode,
    string? Error,
    bool TimedOut = false)
{
    public static RemoteExecutionResult Failed(string error) =>
        new(false, null, null, error);
}
