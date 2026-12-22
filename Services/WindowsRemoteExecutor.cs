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
    private static readonly string EncodedPowerShellScript =
        Convert.ToBase64String(Encoding.Unicode.GetBytes(PowerShellScript));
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
        $session = $null
        $remoteDirectory = $null
        try {
            Write-InstallProgress "PS> New-PSSession -ComputerName '$($payload.Target)' -Authentication Kerberos"
            $sessionOptions = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 30000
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
                Write-InstallProgress 'PS> Process.Start(installer.exe, [安装参数已隐藏])'
                Write-InstallProgress '准备通过 WinRM 启动安装程序。WinRM 是非交互会话，安装窗口通常不会显示在当前登录桌面。'
                $script:installResult = $null
                $installResult = Invoke-Command -Session $session -ScriptBlock {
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
                                    $process.WaitForExit()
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
                $installResult = $script:installResult
                $result.exitCode = $installResult.exitCode
                $result.timedOut = [bool]$installResult.timedOut
                Write-InstallProgress "安装程序已退出，退出代码：$($result.exitCode)"
                $result.success = -not $result.timedOut -and $result.exitCode -in @(0, 1641, 3010)
                if ($result.timedOut) {
                    $result.error = '安装程序运行超过 2 小时，已终止。'
                } elseif (-not $result.success) {
                    $result.error = "安装程序退出代码 $($result.exitCode)。"
                }
            }
        } catch {
            $result.error = $_.Exception.Message
            Write-InstallProgress '远程执行失败，请查看任务错误信息。'
        } finally {
            if ($session) {
                if ($remoteDirectory -and $result.exitCode -ne 1641) {
                    try {
                        Write-InstallProgress 'PS> Remove-Item -LiteralPath <目标机临时目录>'
                        Invoke-Command -Session $session -ScriptBlock {
                            param([string]$Directory)
                            Remove-Item -LiteralPath $Directory -Recurse -Force -ErrorAction Stop
                        } -ArgumentList $remoteDirectory -ErrorAction Stop
                        Write-InstallProgress '目标机临时文件已清理。'
                    } catch {
                        $result.success = $false
                        $result.error = '无法清理目标服务器上的安装临时文件。'
                    }
                }
                Remove-PSSession -Session $session -ErrorAction SilentlyContinue
            }
        }
        [Console]::Out.WriteLine((ConvertTo-Json -InputObject $result -Compress -Depth 5))
        if (-not $result.success) {
            exit 1
        }
        """;

    public async Task<RemoteExecutionResult> TestConnectionAsync(string target, CancellationToken cancellationToken)
    {
        var result = await RunPowerShellAsync(
            new PowerShellPayload("test", target, null, null, null, 0),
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
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        Func<string, Task> progressCallback) =>
        RunPowerShellAsync(
            new PowerShellPayload(
                "install",
                target,
                taskId,
                packagePath,
                JsonSerializer.Serialize(arguments),
                InstallerTimeoutMilliseconds),
            TimeSpan.FromMilliseconds(InstallerTimeoutMilliseconds + 60_000),
            cancellationToken,
            progressCallback);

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
        try
        {
            await File.WriteAllTextAsync(
                payloadPath,
                JsonSerializer.Serialize(payload, JsonOptions),
                new UTF8Encoding(false),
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
            process.StartInfo.ArgumentList.Add("-EncodedCommand");
            process.StartInfo.ArgumentList.Add(EncodedPowerShellScript);

            if (!process.Start())
            {
                return RemoteExecutionResult.Failed("无法启动 Windows PowerShell。");
            }

            var outputTask = ReadPowerShellOutputAsync(process.StandardOutput, progressCallback);
            var errorTask = process.StandardError.ReadToEndAsync();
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
                    await process.WaitForExitAsync(CancellationToken.None);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return RemoteExecutionResult.Failed("远程操作超时。");
            }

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
            return RemoteExecutionResult.Failed(
                process.ExitCode == 0
                    ? "远程操作没有返回有效结果。"
                    : $"PowerShell 远程操作失败，退出代码 {process.ExitCode}。");
        }
        finally
        {
            File.Delete(payloadPath);
        }
    }

    private static async Task<string> ReadPowerShellOutputAsync(
        StreamReader reader,
        Func<string, Task>? progressCallback)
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
        }
        return output.ToString();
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
        string? ArgumentsJson,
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
