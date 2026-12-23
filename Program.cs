using System.Security.Claims;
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
builder.Services.AddSingleton<WindowsRemoteExecutor>();
builder.Services.AddHostedService<InstallTaskWorker>();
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
            var user = await store.ReadAsync(state => state.Users.FirstOrDefault(item =>
                item.Id == userId && item.SecurityStamp == stamp));
            if (user is null)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }
            if (context.Principal?.IsInRole("admin") != user.IsAdmin ||
                context.Principal?.HasClaim("must_change_password", "true") != user.MustChangePassword)
            {
                context.ReplacePrincipal(AccountEndpoints.CreatePrincipal(user));
                context.ShouldRenew = true;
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
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        if (!context.Request.Path.StartsWithSegments("/api/auth/login"))
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "请先登录。" });
                return;
            }
            var mustChangePassword = context.User.HasClaim("must_change_password", "true");
            var allowedDuringPasswordChange =
                context.Request.Path.StartsWithSegments("/api/auth/password") ||
                context.Request.Path.StartsWithSegments("/api/auth/logout") ||
                context.Request.Path.StartsWithSegments("/api/auth/me");
            if (mustChangePassword && !allowedDuringPasswordChange)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "请先修改初始密码，再使用管理功能。" });
                return;
            }
            var isAdminOnlyOperation =
                context.Request.Path.StartsWithSegments("/api/users") ||
                (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method)) &&
                (context.Request.Path.StartsWithSegments("/api/servers") ||
                 context.Request.Path.StartsWithSegments("/api/apps"));
            if (isAdminOnlyOperation && !context.User.IsInRole("admin"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "当前账号没有执行此管理操作的权限。" });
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

app.MapPost("/api/servers", async (
    CreateServerRequest request,
    PortalStateStore store,
    WindowsRemoteExecutor remoteExecutor,
    HttpContext context) =>
{
    var name = request.Name?.Trim() ?? "";
    if (!WindowsRemoteExecutor.IsValidTarget(name))
    {
        return Results.Json(new { error = "请输入有效的 Windows 主机名或 FQDN；Kerberos WinRM 不接受 IP 地址。" }, statusCode: 400);
    }

    var exists = await store.ReadAsync(state => state.Servers.Any(server =>
        string.Equals(server.Name, name, StringComparison.OrdinalIgnoreCase)));
    if (exists)
    {
        return Results.Json(new { error = "该 Server 名称已存在。" }, statusCode: 409);
    }

    RemoteExecutionResult connection;
    try
    {
        connection = await remoteExecutor.TestConnectionAsync(name, context.RequestAborted);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
    {
        return Results.Json(new { error = $"无法启动 WinRM 连接测试：{exception.Message}" }, statusCode: 502);
    }
    if (!connection.Success || connection.MachineName is null)
    {
        return Results.Json(new
        {
            error = connection.Error ?? "WinRM 连接失败。",
            machineName = connection.MachineName
        }, statusCode: 502);
    }

    var server = new ServerRecord
    {
        Id = Guid.NewGuid().ToString(),
        Name = name,
        CreatedAt = UtcNow(),
        ConnectionStatus = "connected",
        RemoteMachineName = connection.MachineName,
        LastConnectedAt = UtcNow()
    };
    var added = await store.MutateAsync(state =>
    {
        if (state.Servers.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        state.Servers.Add(server);
        return true;
    });
    if (!added)
    {
        return Results.Json(new { error = "该 Server 名称已存在。" }, statusCode: 409);
    }
    return Results.Json(new { server = PublicServer(server) }, statusCode: 201);
});

app.MapPost("/api/servers/{id}/test", async (
    string id,
    PortalStateStore store,
    WindowsRemoteExecutor remoteExecutor,
    HttpContext context) =>
{
    var server = await store.ReadAsync(state => state.Servers.FirstOrDefault(item => item.Id == id));
    if (server is null) return Results.Json(new { error = "找不到该 Server。" }, statusCode: 404);
    if (!WindowsRemoteExecutor.IsValidTarget(server.Name))
    {
        return Results.Json(new { error = "服务器名称无效，请删除后重新添加有效的 Windows 主机名。" }, statusCode: 400);
    }

    RemoteExecutionResult result;
    try
    {
        result = await remoteExecutor.TestConnectionAsync(server.Name, context.RequestAborted);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
    {
        result = RemoteExecutionResult.Failed($"无法启动 WinRM 连接测试：{exception.Message}");
    }
    await store.MutateAsync(state =>
    {
        var current = state.Servers.FirstOrDefault(item => item.Id == id);
        if (current is null) return false;
        current.ConnectionStatus = result.Success ? "connected" : "failed";
        current.RemoteMachineName = result.MachineName;
        current.LastConnectedAt = result.Success ? UtcNow() : current.LastConnectedAt;
        current.ConnectionError = result.Success ? null : result.Error;
        return true;
    });
    return result.Success
        ? Results.Json(new { machineName = result.MachineName })
        : Results.Json(new { error = result.Error ?? "WinRM 连接失败。" }, statusCode: 502);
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
        item.ExecutionMode,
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

    var executionMode = form["executionMode"].FirstOrDefault() ?? "silent";
    if (executionMode is not ("silent" or "interactiveWizard"))
    {
        return Results.Json(new { error = "安装执行方式无效。" }, statusCode: 400);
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
    if (executionMode == "interactiveWizard" && argsTemplate.Count > 0)
    {
        return Results.Json(new { error = "交互式向导模式不使用静默参数模板，请清空该模板。" }, statusCode: 400);
    }

    var allowedPlaceholders = new HashSet<string>(
        ["installName", "brokerUrl", "username", "password", "datasource", "databaseName", "databaseSchema", "sourceQueue"],
        StringComparer.Ordinal);
    var placeholders = System.Text.RegularExpressions.Regex.Matches(string.Join("\n", argsTemplate), @"\{[^{}]+\}");
    if (executionMode == "silent" && placeholders.Any(match => !allowedPlaceholders.Contains(match.Value[1..^1])))
    {
        return Results.Json(new { error = "参数模板包含不支持的占位符。" }, statusCode: 400);
    }

    var record = new AppRecord
    {
        Id = Guid.NewGuid().ToString(),
        Name = originalName,
        StoredName = $"{Guid.NewGuid():N}.upload",
        ExecutionMode = executionMode,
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
        record.ExecutionMode,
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
            task.SubmittedBy,
            task.Status,
            task.CreatedAt,
            FinishedAt = task.FinishedAt,
            ExitCode = task.ExitCode,
            Error = task.Error,
            task.Logs
        }).ToList());
    return Results.Json(tasks);
});

app.MapPost("/api/install-tasks", async (InstallTaskRequest request, HttpContext context, PortalStateStore store) =>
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
            SubmittedBy = context.User.Identity?.Name ?? "未知用户",
            Status = "queued",
            CreatedAt = UtcNow(),
            Logs = [new TaskLogEntry(UtcNow(), "任务已提交，等待后台执行。")],
            Values = values
        };
        state.Tasks.Add(task);
        return new InstallTaskResult(new { task.Id, task.Status }, null);
    });
    return result.Error is not null
        ? Results.Json(new { error = result.Error }, statusCode: 400)
        : Results.Json(result.Task, statusCode: 202);
});

await app.RunAsync();

static object PublicServer(ServerRecord server) => new
{
    server.Id,
    server.Name,
    server.CreatedAt,
    server.ConnectionStatus,
    server.RemoteMachineName,
    server.LastConnectedAt,
    server.ConnectionError
};

static bool ActiveFor(PortalState state, Func<TaskRecord, bool> predicate) =>
    state.Tasks.Any(task => predicate(task) && task.Status is "queued" or "running");

static string UtcNow() => DateTimeOffset.UtcNow.ToString("O");
sealed record DeleteResult(int StatusCode, string? Error);
sealed record DeleteAppResult(int StatusCode, string? Error, string? StoredName = null);
sealed record InstallTaskResult(object? Task, string? Error);
