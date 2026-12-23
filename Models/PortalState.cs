namespace InstallConsumer.Models;

public sealed class PortalState
{
    public string ExecutionMode { get; set; } = "";
    public List<ServerRecord> Servers { get; set; } = [];
    public List<AppRecord> Apps { get; set; } = [];
    public List<TaskRecord> Tasks { get; set; } = [];
    public List<UserRecord> Users { get; set; } = [];
}

public sealed class UserRecord
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public string PasswordSalt { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string SecurityStamp { get; set; } = "";
    public bool IsAdmin { get; set; }
    public bool MustChangePassword { get; set; }
    public string CreatedAt { get; set; } = "";
}

public sealed class ServerRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string ConnectionStatus { get; set; } = "unknown";
    public string? RemoteMachineName { get; set; }
    public string? LastConnectedAt { get; set; }
    public string? ConnectionError { get; set; }
}

public sealed class AppRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string StoredName { get; set; } = "";
    public string ExecutionMode { get; set; } = "interactiveWizard";
    public List<string> ArgsTemplate { get; set; } = [];
    public string CreatedAt { get; set; } = "";
}

public sealed class TaskRecord
{
    public string Id { get; set; } = "";
    public string ServerId { get; set; } = "";
    public string AppId { get; set; } = "";
    public string AppName { get; set; } = "";
    public string SubmittedBy { get; set; } = "";
    public string Status { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    public int? ExitCode { get; set; }
    public string? Error { get; set; }
    public Dictionary<string, string>? Values { get; set; }
    public List<TaskLogEntry> Logs { get; set; } = [];
}

public sealed record TaskLogEntry(string Timestamp, string Message);

public sealed record CreateServerRequest(string? Name);
public sealed record LoginRequest(string? Username, string? Password);
public sealed record CreateUserRequest(string? Username, string? Password);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record InstallTaskRequest(
    string? ServerId,
    string? AppId,
    string? InstallName,
    string? BrokerUrl,
    string? Username,
    string? Password,
    string? Datasource,
    string? DatabaseName,
    string? DatabaseSchema,
    string? SourceQueue);
