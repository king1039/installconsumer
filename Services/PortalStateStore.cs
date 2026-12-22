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
    }

    public string DataDirectory { get; }
    public string UploadDirectory { get; }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(UploadDirectory);
        await _gate.WaitAsync();
        try
        {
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
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O")
                });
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
