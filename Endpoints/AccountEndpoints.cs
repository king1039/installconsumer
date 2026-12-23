using System.Security.Claims;
using InstallConsumer.Models;
using InstallConsumer.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace InstallConsumer.Endpoints;

public static class AccountEndpoints
{
    private const string DefaultNewUserPassword = "12345678";
    private static readonly (string Salt, string Hash) DummyCredential = PasswordCredentials.Create(Guid.NewGuid().ToString());

    public static void MapAccountEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth/login", Login);
        app.MapPost("/api/auth/logout", (Delegate)Logout);
        app.MapGet("/api/auth/me", CurrentUser);
        app.MapPost("/api/auth/password", ChangePassword);
        app.MapGet("/api/users", ListUsers);
        app.MapPost("/api/users", CreateUser);
        app.MapDelete("/api/users/{id}", DeleteUser);
    }

    private static async Task<IResult> Login(LoginRequest request, HttpContext context, PortalStateStore store)
    {
        var username = request.Username?.Trim() ?? "";
        var password = request.Password ?? "";
        if (password.Length > 128)
        {
            return Results.Json(new { error = "Invalid username or password." }, statusCode: 401);
        }

        var user = await store.ReadAsync(state => state.Users.FirstOrDefault(
            item => string.Equals(item.Username, username, StringComparison.OrdinalIgnoreCase)));
        var validPassword = user is null
            ? PasswordCredentials.Verify(password, DummyCredential.Salt, DummyCredential.Hash)
            : PasswordCredentials.Verify(password, user.PasswordSalt, user.PasswordHash);
        if (user is null || !validPassword)
        {
            return Results.Json(new { error = "Invalid username or password." }, statusCode: 401);
        }

        await context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            CreatePrincipal(user),
            new AuthenticationProperties
            {
                IsPersistent = true,
                AllowRefresh = true
            });
        return Results.Json(PublicUser(user));
    }

    private static async Task<IResult> Logout(HttpContext context)
    {
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.NoContent();
    }

    private static IResult CurrentUser(HttpContext context) =>
        Results.Json(new
        {
            id = context.User.FindFirstValue(ClaimTypes.NameIdentifier),
            username = context.User.Identity?.Name,
            isAdmin = context.User.IsInRole("admin"),
            mustChangePassword = context.User.HasClaim("must_change_password", "true")
        });

    private static async Task<IResult> ChangePassword(
        ChangePasswordRequest request,
        HttpContext context,
        PortalStateStore store)
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var currentPassword = request.CurrentPassword ?? "";
        var newPassword = request.NewPassword ?? "";
        if (newPassword.Length is < 8 or > 128)
        {
            return Results.Json(new { error = "The new password must be between 8 and 128 characters." }, statusCode: 400);
        }

        var result = await store.MutateAsync(state =>
        {
            var user = state.Users.FirstOrDefault(item => item.Id == userId);
            if (user is null) return new ChangePasswordResult(null, "The current account does not exist.");
            if (!PasswordCredentials.Verify(currentPassword, user.PasswordSalt, user.PasswordHash))
            {
                return new ChangePasswordResult(null, "The current password is incorrect.");
            }
            if (PasswordCredentials.Verify(newPassword, user.PasswordSalt, user.PasswordHash))
            {
                return new ChangePasswordResult(null, "The new password must be different from the current password.");
            }

            var (salt, hash) = PasswordCredentials.Create(newPassword);
            user.PasswordSalt = salt;
            user.PasswordHash = hash;
            user.SecurityStamp = Guid.NewGuid().ToString();
            user.MustChangePassword = false;
            return new ChangePasswordResult(user, null);
        });
        if (result.Error is not null || result.User is null)
        {
            return Results.Json(new { error = result.Error ?? "Password change failed." }, statusCode: 400);
        }

        await context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            CreatePrincipal(result.User),
            new AuthenticationProperties { IsPersistent = true, AllowRefresh = true });
        return Results.NoContent();
    }

    private static async Task<IResult> ListUsers(PortalStateStore store)
    {
        var users = await store.ReadAsync(state => state.Users
            .OrderBy(user => user.Username, StringComparer.OrdinalIgnoreCase)
            .Select(PublicUser)
            .ToList());
        return Results.Json(users);
    }

    private static async Task<IResult> CreateUser(CreateUserRequest request, PortalStateStore store)
    {
        var username = request.Username?.Trim() ?? "";
        if (username.Length is < 3 or > 64 ||
            username.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
        {
            return Results.Json(new { error = "Username must be 3 to 64 characters and may contain only letters, numbers, periods, underscores, and hyphens." }, statusCode: 400);
        }

        var result = await store.MutateAsync(state =>
        {
            if (state.Users.Any(user => string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase)))
            {
                return new CreateUserResult(null, "That username already exists.");
            }
            var (salt, hash) = PasswordCredentials.Create(DefaultNewUserPassword);
            var user = new UserRecord
            {
                Id = Guid.NewGuid().ToString(),
                Username = username,
                PasswordSalt = salt,
                PasswordHash = hash,
                SecurityStamp = Guid.NewGuid().ToString(),
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                IsAdmin = false,
                MustChangePassword = true
            };
            state.Users.Add(user);
            return new CreateUserResult(PublicUser(user), null);
        });
        return result.Error is not null
            ? Results.Json(new { error = result.Error }, statusCode: 409)
            : Results.Json(result.User, statusCode: 201);
    }

    private static async Task<IResult> DeleteUser(string id, HttpContext context, PortalStateStore store)
    {
        var currentUserId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var result = await store.MutateAsync(state =>
        {
            var user = state.Users.FirstOrDefault(item => item.Id == id);
            if (user is null) return new DeleteUserResult(404, "User not found.");
            if (user.Id == currentUserId) return new DeleteUserResult(409, "You cannot delete the account you are signed in with.");
            if (user.IsAdmin && state.Users.Count(item => item.IsAdmin) <= 1)
            {
                return new DeleteUserResult(409, "The last administrator cannot be deleted.");
            }
            state.Users.Remove(user);
            return new DeleteUserResult(0, null);
        });
        return result.Error is null
            ? Results.NoContent()
            : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
    }

    public static ClaimsPrincipal CreatePrincipal(UserRecord user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.Username),
            new("security_stamp", user.SecurityStamp)
        };
        if (user.IsAdmin) claims.Add(new Claim(ClaimTypes.Role, "admin"));
        if (user.MustChangePassword) claims.Add(new Claim("must_change_password", "true"));
        return new ClaimsPrincipal(new ClaimsIdentity(
            claims,
            CookieAuthenticationDefaults.AuthenticationScheme));
    }

    private static object PublicUser(UserRecord user) => new
    {
        user.Id,
        user.Username,
        user.IsAdmin,
        user.MustChangePassword,
        user.CreatedAt
    };

    private sealed record ChangePasswordResult(UserRecord? User, string? Error);
    private sealed record CreateUserResult(object? User, string? Error);
    private sealed record DeleteUserResult(int StatusCode, string? Error);
}
