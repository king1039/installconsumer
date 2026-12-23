using System.Text.RegularExpressions;
using InstallConsumer.Models;

namespace InstallConsumer.Services;

public sealed class InstallTaskWorker(
    PortalStateStore store,
    WindowsRemoteExecutor remoteExecutor,
    ILogger<InstallTaskWorker> logger) : BackgroundService
{
    private static readonly HashSet<string> AllowedPlaceholders = new(
        ["installName", "brokerUrl", "username", "password", "datasource", "databaseName", "databaseSchema", "sourceQueue"],
        StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var work = await ClaimNextAsync();
                if (work is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }

                RemoteExecutionResult result;
                try
                {
                    result = await remoteExecutor.InstallAsync(
                        work.ServerName,
                        work.TaskId,
                        work.PackagePath,
                        work.ExecutionMode,
                        work.Arguments,
                        work.Values,
                        stoppingToken,
                        message => AddProgressAsync(work.TaskId, message));
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    result = RemoteExecutionResult.Failed("门户停止时安装任务被中断，请检查目标服务器后再重试。");
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Remote installation failed for task {TaskId} on {ServerName}.", work.TaskId, work.ServerName);
                    result = RemoteExecutionResult.Failed(exception.Message);
                }

                await CompleteAsync(work, result);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Install task worker encountered an unexpected error.");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private async Task<InstallWorkItem?> ClaimNextAsync()
    {
        var hasQueuedTasks = await store.ReadAsync(state => state.Tasks.Any(item => item.Status == "queued"));
        if (!hasQueuedTasks) return null;

        return await store.MutateAsync<InstallWorkItem?>(state =>
        {
            var task = state.Tasks.FirstOrDefault(item => item.Status == "queued");
            if (task is null) return null;

            var server = state.Servers.FirstOrDefault(item => item.Id == task.ServerId);
            var installer = state.Apps.FirstOrDefault(item => item.Id == task.AppId);
            var storedName = installer?.StoredName ?? "";
            if (server is null || installer is null || Path.GetFileName(storedName) != storedName)
            {
                FailQueuedTask(task, "目标服务器或安装包不存在。");
                return null;
            }
            if (!WindowsRemoteExecutor.IsValidTarget(server.Name))
            {
                FailQueuedTask(task, "目标服务器名称无效，请删除后重新添加有效的 Windows 主机名。");
                return null;
            }

            var packagePath = Path.Combine(store.UploadDirectory, storedName);
            if (!File.Exists(packagePath))
            {
                FailQueuedTask(task, "服务器上的安装包文件不存在。");
                return null;
            }

            var values = task.Values ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var arguments = new List<string>(installer.ArgsTemplate.Count);
            if (installer.ExecutionMode == "silent")
            {
                foreach (var template in installer.ArgsTemplate)
                {
                    var invalidPlaceholder = Regex.Matches(template, @"\{([^{}]+)\}")
                        .Cast<Match>()
                        .FirstOrDefault(match => !AllowedPlaceholders.Contains(match.Groups[1].Value));
                    if (invalidPlaceholder is not null)
                    {
                        FailQueuedTask(task, "安装包参数模板包含不支持的占位符。");
                        return null;
                    }
                    arguments.Add(Regex.Replace(template, @"\{([^{}]+)\}", match =>
                        values.TryGetValue(match.Groups[1].Value, out var value) ? value : ""));
                }
            }
            else if (installer.ExecutionMode != "interactiveWizard")
            {
                FailQueuedTask(task, "安装包执行方式无效。");
                return null;
            }

            task.Status = "running";
            task.StartedAt = UtcNow();
            task.Values = null;
            AddLog(task, "后台执行器已领取任务。");
            return new InstallWorkItem(
                task.Id,
                server.Id,
                server.Name,
                packagePath,
                installer.ExecutionMode,
                arguments,
                new Dictionary<string, string>(values, StringComparer.Ordinal));
        });
    }

    private Task<bool> CompleteAsync(InstallWorkItem work, RemoteExecutionResult result) =>
        store.MutateAsync(state =>
        {
            var task = state.Tasks.FirstOrDefault(item => item.Id == work.TaskId && item.Status == "running");
            if (task is null) return false;
            task.Status = result.Success ? "success" : "failed";
            task.FinishedAt = UtcNow();
            task.ExitCode = result.ExitCode;
            var error = result.Error is { Length: > 0 } message
                ? message[..Math.Min(message.Length, 2000)]
                : "未提供详细错误信息。";
            task.Error = result.Success ? null : error;
            task.Values = null;
            AddLog(task, result.Success
                ? $"安装完成，退出代码：{result.ExitCode?.ToString() ?? "无"}。"
                : $"安装失败详情：{error.Replace("\r", " ").Replace("\n", " ")}");

            var server = state.Servers.FirstOrDefault(item => item.Id == work.ServerId);
            if (server is not null)
            {
                server.ConnectionStatus = result.MachineName is null ? "failed" : "connected";
                server.RemoteMachineName = result.MachineName;
                server.LastConnectedAt = result.MachineName is null ? server.LastConnectedAt : UtcNow();
                server.ConnectionError = result.MachineName is null ? result.Error : null;
            }
            return true;
        });

    private Task<bool> AddProgressAsync(string taskId, string message) =>
        store.MutateAsync(state =>
        {
            var task = state.Tasks.FirstOrDefault(item => item.Id == taskId && item.Status == "running");
            if (task is null) return false;
            AddLog(task, message);
            return true;
        });

    private static void FailQueuedTask(TaskRecord task, string error)
    {
        task.Status = "failed";
        task.FinishedAt = UtcNow();
        task.Error = error;
        task.Values = null;
        AddLog(task, $"任务未能启动：{error}");
    }

    private static void AddLog(TaskRecord task, string message)
    {
        task.Logs ??= [];
        task.Logs.Add(new TaskLogEntry(UtcNow(), message));
        if (task.Logs.Count > 200) task.Logs.RemoveAt(0);
    }

    private static string UtcNow() => DateTimeOffset.UtcNow.ToString("O");

    private sealed record InstallWorkItem(
        string TaskId,
        string ServerId,
        string ServerName,
        string PackagePath,
        string ExecutionMode,
        IReadOnlyList<string> Arguments,
        IReadOnlyDictionary<string, string> Values);
}
