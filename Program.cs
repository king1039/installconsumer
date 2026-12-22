using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using InstallConsumer.Models;
using InstallConsumer.Services;
using InstallConsumer.Endpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Diagnostics;

const long defaultMaxUploadBytes = 536870912;
var configuredMaxUploadBytes = Environment.GetEnvironmentVariable("MAX_UPLOAD_BYTES");
var maxUploadBytes = defaultMaxUploadBytes;
if (configuredMaxUploadBytes is not null &&
    (!long.TryParse(configuredMaxUploadBytes, out maxUploadBytes) || maxUploadBytes < 1))
{
    throw new InvalidOperationException("MAX_UPLOAD_BYTES must be a positive integer.");
}
if (maxUploadBytes > long.MaxValue - 1048576)
{
    throw new InvalidOperationException("MAX_UPLOAD_BYTES is too large.");
}
var maxRequestBytes = maxUploadBytes + 1048576;

var applicationRoot = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "public"))
    ? AppContext.BaseDirectory
    : Directory.GetCurrentDirectory();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = applicationRoot,
    WebRootPath = Path.Combine(applicationRoot, "public")
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxRequestBytes);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = maxRequestBytes);
builder.Services.AddSingleton<PortalStateStore>();
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "InstallConsumer.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return context.Response.WriteAsJsonAsync(new { error = "请先登录。" });
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return context.Response.WriteAsJsonAsync(new { error = "当前账号没有此操作权限。" });
        };
        options.Events.OnValidatePrincipal = async context =>
        {
            if (!context.HttpContext.Request.Path.StartsWithSegments("/api")) return;
            var userId = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            var stamp = context.Principal?.FindFirst("security_stamp")?.Value;
            var store = context.HttpContext.RequestServices.GetRequiredService<PortalStateStore>();
            var valid = await store.ReadAsync(state => state.Users.Any(user =>
                user.Id == userId && user.SecurityStamp == stamp));
            if (!valid)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });
builder.Services.AddAuthorization();

var app = builder.Build();
var stateStore = app.Services.GetRequiredService<PortalStateStore>();
await stateStore.InitializeAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        app.Logger.LogError(exception, "Unhandled request failure.");
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(new { error = "服务器处理请求失败。" });
    }));
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") &&
        !context.Request.Path.StartsWithSegments("/api/agent"))
    {
        if (!context.Request.Path.StartsWithSegments("/api/auth/login"))
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "请先登录。" });
                return;
            }
            if (context.Request.Path.StartsWithSegments("/api/users") && !context.User.IsInRole("admin"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "当前账号没有用户管理权限。" });
                return;
            }
            context.Items["authenticatedUser"] = context.User.Identity.Name;
        }
    }
    await next();
});

app.MapAccountEndpoints();

app.MapGet("/api/status", (HttpContext context) =>
    Results.Json(new { ok = true, user = context.Items["authenticatedUser"] }));

app.MapGet("/api/servers", async (PortalStateStore store) =>
{
    var servers = await store.ReadAsync(state => state.Servers.Select(PublicServer).ToList());
    return Results.Json(servers);
});

app.MapPost("/api/servers", async (CreateServerRequest request, PortalStateStore store) =>
{
    var name = request.Name?.Trim() ?? "";
    if (name.Length is 0 or > 100)
    {
        return Results.Json(new { error = "Server 名称必填，且不能超过 100 个字符。" }, statusCode: 400);
    }

    var result = await store.MutateAsync(state =>
    {
        if (state.Servers.Any(server => string.Equals(server.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return new CreateServerResult(null, null, "该 Server 名称已存在。");
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var server = new ServerRecord
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            TokenHash = TokenHash(token),
            CreatedAt = UtcNow()
        };
        state.Servers.Add(server);
        return new CreateServerResult(PublicServer(server), token, null);
    });
    if (result.Error is not null)
    {
        return Results.Json(new { error = result.Error }, statusCode: 409);
    }
    return Results.Json(new { server = result.Server, agentToken = result.Token }, statusCode: 201);
});

app.MapDelete("/api/servers/{id}", async (string id, PortalStateStore store) =>
{
    var result = await store.MutateAsync(state =>
    {
        var server = state.Servers.FirstOrDefault(item => item.Id == id);
        if (server is null) return new DeleteResult(404, "找不到该 Server。");
        if (ActiveFor(state, task => task.ServerId == server.Id))
        {
            return new DeleteResult(409, "该 Server 仍有排队或执行中的任务，暂时不能删除。");
        }
        state.Servers.Remove(server);
        return new DeleteResult(0, null);
    });
    return result.Error is null ? Results.NoContent() : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
});

app.MapGet("/api/apps", async (PortalStateStore store) =>
{
    var apps = await store.ReadAsync(state => state.Apps.Select(item => new
    {
        item.Id,
        item.Name,
        item.ArgsTemplate,
        item.CreatedAt
    }).ToList());
    return Results.Json(apps);
});

app.MapPost("/api/apps", async (HttpContext context, PortalStateStore store) =>
{
    if (!context.Request.HasFormContentType)
    {
        return Results.Json(new { error = "请选择 EXE 文件。" }, statusCode: 400);
    }

    var form = await context.Request.ReadFormAsync();
    var file = form.Files.GetFile("exe");
    if (file is null)
    {
        return Results.Json(new { error = "请选择 EXE 文件。" }, statusCode: 400);
    }
    if (file.Length > maxUploadBytes)
    {
        return Results.Json(new { error = "文件超过上传大小限制。" }, statusCode: 413);
    }

    var originalName = Path.GetFileName(file.FileName);
    if (!string.Equals(Path.GetExtension(originalName), ".exe", StringComparison.OrdinalIgnoreCase))
    {
        return Results.Json(new { error = "只允许上传 .exe 文件。" }, statusCode: 400);
    }

    var argsTemplate = (form["argsTemplate"].FirstOrDefault() ?? "")
        .Split(["\r\n", "\n"], StringSplitOptions.None)
        .Select(argument => argument.Trim())
        .Where(argument => argument.Length > 0)
        .ToList();
    if (argsTemplate.Count > 100 || argsTemplate.Any(argument => argument.Length > 2048))
    {
        return Results.Json(new { error = "参数模板最多 100 行，每行不能超过 2048 个字符。" }, statusCode: 400);
    }
    var allowedPlaceholders = new HashSet<string>(
        ["installName", "brokerUrl", "username", "password", "datasource", "databaseName", "databaseSchema", "sourceQueue"],
        StringComparer.Ordinal);
    var placeholders = System.Text.RegularExpressions.Regex.Matches(string.Join("\n", argsTemplate), @"\{[^{}]+\}");
    if (placeholders.Any(match => !allowedPlaceholders.Contains(match.Value[1..^1])))
    {
        return Results.Json(new { error = "参数模板包含不支持的占位符。" }, statusCode: 400);
    }

    var record = new AppRecord
    {
        Id = Guid.NewGuid().ToString(),
        Name = originalName,
        StoredName = $"{Guid.NewGuid():N}.upload",
        ArgsTemplate = argsTemplate,
        CreatedAt = UtcNow()
    };
    var uploadPath = Path.Combine(store.UploadDirectory, record.StoredName);
    try
    {
        await using (var stream = File.Create(uploadPath))
        {
            await file.CopyToAsync(stream);
        }
        await store.MutateAsync(state =>
        {
            state.Apps.Add(record);
            return true;
        });
    }
    catch
    {
        File.Delete(uploadPath);
        throw;
    }
    return Results.Json(new
    {
        record.Id,
        record.Name,
        record.ArgsTemplate,
        record.CreatedAt
    }, statusCode: 201);
}).DisableAntiforgery();

app.MapDelete("/api/apps/{id}", async (string id, PortalStateStore store) =>
{
    var result = await store.MutateAsync(state =>
    {
        var record = state.Apps.FirstOrDefault(item => item.Id == id);
        if (record is null) return new DeleteAppResult(404, "找不到该 EXE 文件。");
        if (ActiveFor(state, task => task.AppId == record.Id))
        {
            return new DeleteAppResult(409, "该 EXE 仍有关联的排队或执行中任务，暂时不能删除。");
        }
        state.Apps.Remove(record);
        return new DeleteAppResult(0, null, record.StoredName);
    });
    if (result.Error is not null)
    {
        return Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
    }
    if (result.StoredName is null)
    {
        throw new InvalidOperationException("Deleted installer is missing its stored file name.");
    }
    var storedName = Path.GetFileName(result.StoredName);
    if (storedName == result.StoredName)
    {
        var filePath = Path.Combine(store.UploadDirectory, storedName);
        if (File.Exists(filePath)) File.Delete(filePath);
    }
    return Results.NoContent();
});

app.MapGet("/api/tasks", async (PortalStateStore store) =>
{
    var tasks = await store.ReadAsync(state => state.Tasks
        .OrderByDescending(task => task.CreatedAt, StringComparer.Ordinal)
        .Take(50)
        .Select(task => new
        {
            task.Id,
            ServerName = state.Servers.FirstOrDefault(server => server.Id == task.ServerId)?.Name ?? "已删除的 Server",
            task.AppName,
            task.Status,
            task.CreatedAt,
            FinishedAt = task.FinishedAt,
            ExitCode = task.ExitCode,
            Error = task.Error
        }).ToList());
    return Results.Json(tasks);
});

app.MapPost("/api/install-tasks", async (InstallTaskRequest request, PortalStateStore store) =>
{
    var values = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["installName"] = request.InstallName ?? "",
        ["brokerUrl"] = request.BrokerUrl ?? "",
        ["username"] = request.Username ?? "",
        ["password"] = request.Password ?? "",
        ["datasource"] = request.Datasource ?? "",
        ["databaseName"] = request.DatabaseName ?? "",
        ["databaseSchema"] = request.DatabaseSchema ?? "",
        ["sourceQueue"] = request.SourceQueue ?? ""
    };
    foreach (var (field, value) in values)
    {
        var maxLength = field == "password" ? 2048 : 512;
        if (value.Length > maxLength)
        {
            return Results.Json(new { error = $"字段 {field} 的内容无效或过长。" }, statusCode: 400);
        }
    }
    if (string.IsNullOrWhiteSpace(values["installName"]))
    {
        return Results.Json(new { error = "请输入安装后的名称。" }, statusCode: 400);
    }

    var result = await store.MutateAsync(state =>
    {
        var server = state.Servers.FirstOrDefault(item => item.Id == request.ServerId);
        var installer = state.Apps.FirstOrDefault(item => item.Id == request.AppId);
        if (server is null) return new InstallTaskResult(null, "请选择有效的 Server。");
        if (installer is null) return new InstallTaskResult(null, "请选择有效的 EXE 文件。");
        var task = new TaskRecord
        {
            Id = Guid.NewGuid().ToString(),
            ServerId = server.Id,
            AppId = installer.Id,
            AppName = installer.Name,
            Status = "queued",
            CreatedAt = UtcNow(),
            Values = values
        };
        state.Tasks.Add(task);
        return new InstallTaskResult(new { task.Id, task.Status }, null);
    });
    return result.Error is not null
        ? Results.Json(new { error = result.Error }, statusCode: 400)
        : Results.Json(result.Task, statusCode: 202);
});

app.MapGet("/api/agent/tasks/next", async (HttpContext context, PortalStateStore store) =>
{
    var server = await AuthenticateAgentAsync(context, store);
    if (server is null) return Results.Json(new { error = "代理身份验证失败。" }, statusCode: 401);

    var result = await store.MutateAsync(state =>
    {
        var currentServer = state.Servers.FirstOrDefault(item => item.Id == server.Id);
        if (currentServer is null) return new AgentNextResult(401);
        currentServer.LastSeenAt = UtcNow();
        var task = state.Tasks.FirstOrDefault(item => item.ServerId == currentServer.Id && item.Status == "queued");
        if (task is null) return new AgentNextResult(204);
        var installer = state.Apps.FirstOrDefault(item => item.Id == task.AppId);
        if (installer is null)
        {
            task.Status = "failed";
            task.Error = "安装包已不存在。";
            task.FinishedAt = UtcNow();
            task.Values = null;
            return new AgentNextResult(204);
        }
        task.Status = "running";
        task.StartedAt = UtcNow();
        var values = task.Values ?? new Dictionary<string, string>();
        task.Values = null;
        return new AgentNextResult(200, new
        {
            task.Id,
            AppName = installer.Name,
            installer.ArgsTemplate,
            Values = values,
            PackageUrl = $"/api/agent/tasks/{task.Id}/package"
        });
    });
    if (result.StatusCode == 204) return Results.NoContent();
    if (result.StatusCode == 401) return Results.Json(new { error = "代理已被注销。" }, statusCode: 401);
    return Results.Json(result.Task);
});

app.MapPost("/api/agent/heartbeat", async (HttpContext context, PortalStateStore store) =>
{
    var server = await AuthenticateAgentAsync(context, store);
    if (server is null) return Results.Json(new { error = "代理身份验证失败。" }, statusCode: 401);
    var updated = await store.MutateAsync(state =>
    {
        var currentServer = state.Servers.FirstOrDefault(item => item.Id == server.Id);
        if (currentServer is null) return false;
        currentServer.LastSeenAt = UtcNow();
        return true;
    });
    return updated ? Results.NoContent() : Results.Json(new { error = "代理已被注销。" }, statusCode: 401);
});

app.MapGet("/api/agent/tasks/{id}/package", async (string id, HttpContext context, PortalStateStore store) =>
{
    var server = await AuthenticateAgentAsync(context, store);
    if (server is null) return Results.Json(new { error = "代理身份验证失败。" }, statusCode: 401);
    var installerName = await store.ReadAsync(state =>
    {
        var task = state.Tasks.FirstOrDefault(item =>
            item.Id == id && item.ServerId == server.Id && item.Status == "running");
        return task is null ? null : state.Apps.FirstOrDefault(item => item.Id == task.AppId);
    });
    if (installerName is null) return Results.Json(new { error = "找不到此任务的安装包。" }, statusCode: 404);
    var storedName = Path.GetFileName(installerName.StoredName);
    if (storedName != installerName.StoredName) return Results.Json(new { error = "找不到此任务的安装包。" }, statusCode: 404);
    var filePath = Path.Combine(store.UploadDirectory, storedName);
    if (!File.Exists(filePath)) return Results.Json(new { error = "找不到此任务的安装包。" }, statusCode: 404);
    return Results.File(filePath, "application/octet-stream", installerName.Name);
});

app.MapPost("/api/agent/tasks/{id}/result", async (string id, TaskResultRequest request, HttpContext context, PortalStateStore store) =>
{
    var server = await AuthenticateAgentAsync(context, store);
    if (server is null) return Results.Json(new { error = "代理身份验证失败。" }, statusCode: 401);
    var status = request.Status;
    if (status is not ("success" or "failed"))
    {
        return Results.Json(new { error = "任务状态无效。" }, statusCode: 400);
    }
    var updated = await store.MutateAsync(state =>
    {
        var task = state.Tasks.FirstOrDefault(item =>
            item.Id == id && item.ServerId == server.Id && item.Status == "running");
        if (task is null) return false;
        task.Status = status;
        task.FinishedAt = UtcNow();
        task.ExitCode = request.ExitCode;
        task.Error = request.Error is { Length: > 0 and <= 500 } ? request.Error : null;
        task.Values = null;
        return true;
    });
    return updated ? Results.NoContent() : Results.Json(new { error = "找不到正在执行的任务。" }, statusCode: 404);
});

await app.RunAsync();

static object PublicServer(ServerRecord server) => new
{
    server.Id,
    server.Name,
    server.CreatedAt,
    server.LastSeenAt
};

static bool ActiveFor(PortalState state, Func<TaskRecord, bool> predicate) =>
    state.Tasks.Any(task => predicate(task) && task.Status is "queued" or "running");

static string TokenHash(string token) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

static string UtcNow() => DateTimeOffset.UtcNow.ToString("O");

static async Task<ServerRecord?> AuthenticateAgentAsync(HttpContext context, PortalStateStore store)
{
    var serverId = context.Request.Headers["X-Agent-Id"].FirstOrDefault() ?? "";
    var authorization = context.Request.Headers["Authorization"].FirstOrDefault() ?? "";
    var token = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? authorization["Bearer ".Length..]
        : "";
    return await store.ReadAsync(state =>
    {
        var server = state.Servers.FirstOrDefault(item => item.Id == serverId);
        if (server is null) return null;
        var providedHash = Encoding.UTF8.GetBytes(TokenHash(token));
        var storedHash = Encoding.UTF8.GetBytes(server.TokenHash);
        return providedHash.Length == storedHash.Length &&
            CryptographicOperations.FixedTimeEquals(providedHash, storedHash)
            ? server
            : null;
    });
}

sealed record CreateServerResult(object? Server, string? Token, string? Error);
sealed record DeleteResult(int StatusCode, string? Error);
sealed record DeleteAppResult(int StatusCode, string? Error, string? StoredName = null);
sealed record InstallTaskResult(object? Task, string? Error);
sealed record AgentNextResult(int StatusCode, object? Task = null);
