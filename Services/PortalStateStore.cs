using System.Text.Json;
using InstallConsumer.Models;

namespace InstallConsumer.Services;

public sealed class PortalStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _statePath;
    private readonly string _lockPath;

    public PortalStateStore(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var dataDirectory =
            Environment.GetEnvironmentVariable("INSTALLCONSUMER_DATA_DIR") ??
            configuration["InstallConsumer:DataDirectory"] ??
            Path.Combine(environment.ContentRootPath, "data");
        DataDirectory = Path.IsPathRooted(dataDirectory)
            ? Path.GetFullPath(dataDirectory)
            : Path.GetFullPath(dataDirectory, environment.ContentRootPath);
        UploadDirectory = Path.Combine(DataDirectory, "uploads");
        _statePath = Path.Combine(DataDirectory, "state.json");
        _lockPath = _statePath + ".lock";
    }

    public string DataDirectory { get; }
    public string UploadDirectory { get; }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(UploadDirectory);
        await _gate.WaitAsync();
        try
        {
            await using var stateLock = await AcquireStateLockAsync();
            var stateExists = File.Exists(_statePath);
            var state = stateExists
                ? await ReadStateUnlockedAsync()
                : new PortalState();
            var shouldWrite = !stateExists;
            if (state.Users.Count == 0)
            {
                var (salt, hash) = PasswordCredentials.Create("123456");
                state.Users.Add(new UserRecord
                {
                    Id = Guid.NewGuid().ToString(),
                    Username = "admin",
                    PasswordSalt = salt,
                    PasswordHash = hash,
                    SecurityStamp = Guid.NewGuid().ToString(),
                    IsAdmin = true,
                    MustChangePassword = true,
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O")
                });
                shouldWrite = true;
            }
            foreach (var admin in state.Users.Where(user =>
                user.IsAdmin &&
                string.Equals(user.Username, "admin", StringComparison.OrdinalIgnoreCase) &&
                PasswordCredentials.Verify("123456", user.PasswordSalt, user.PasswordHash)))
            {
                if (!admin.MustChangePassword)
                {
                    admin.MustChangePassword = true;
                    shouldWrite = true;
                }
            }
            foreach (var installer in state.Apps)
            {
                if (installer.ExecutionMode != "interactiveWizard" || installer.ArgsTemplate is not { Count: 0 })
                {
                    installer.ExecutionMode = "interactiveWizard";
                    installer.ArgsTemplate = [];
                    shouldWrite = true;
                }
            }
            if (state.ExecutionMode != "winrm")
            {
                foreach (var task in state.Tasks.Where(item => item.Status == "queued"))
                {
                    task.Status = "failed";
                    task.FinishedAt = DateTimeOffset.UtcNow.ToString("O");
                    task.Error = "The system has switched to WinRM remote installation. The old task was not executed automatically; verify the target and submit it again.";
                    task.Values = null;
                }
                state.ExecutionMode = "winrm";
                shouldWrite = true;
            }
            foreach (var task in state.Tasks.Where(item => item.Status == "running"))
            {
                task.Status = "failed";
                task.FinishedAt = DateTimeOffset.UtcNow.ToString("O");
                task.Error = "The installation was interrupted when the portal restarted. Check the target server before retrying.";
                task.Values = null;
                shouldWrite = true;
            }
            if (shouldWrite) await WriteStateUnlockedAsync(state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> ReadAsync<T>(Func<PortalState, T> read)
    {
        await _gate.WaitAsync();
        try
        {
            await using var stateLock = await AcquireStateLockAsync();
            return read(await ReadStateUnlockedAsync());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> MutateAsync<T>(Func<PortalState, T> mutate)
    {
        await _gate.WaitAsync();
        try
        {
            await using var stateLock = await AcquireStateLockAsync();
            var state = await ReadStateUnlockedAsync();
            var result = mutate(state);
            await WriteStateUnlockedAsync(state);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PortalState> ReadStateUnlockedAsync()
    {
        await using var stream = File.OpenRead(_statePath);
        return await JsonSerializer.DeserializeAsync<PortalState>(stream, JsonOptions)
            ?? throw new InvalidDataException("Portal state file is empty.");
    }

    private async Task<FileStream> AcquireStateLockAsync()
    {
        while (true)
        {
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
            {
                await Task.Delay(50);
            }
        }
    }

    private async Task WriteStateUnlockedAsync(PortalState state)
    {
        var temporaryPath = $"{_statePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions);
            }
            File.Move(temporaryPath, _statePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
