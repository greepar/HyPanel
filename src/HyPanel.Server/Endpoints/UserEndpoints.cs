using System.Security.Cryptography;
using System.Text;
using HyPanel.Server.Persistence;
using HyPanel.Server.Security;
using Microsoft.Data.Sqlite;

namespace HyPanel.Server.Endpoints;

internal static class UserEndpoints
{
    internal const long MaximumBrowserSafeBytes = 9_007_199_254_740_991;
    internal const int MinimumPasswordLength = 6;
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/auth/v1/login", LoginAsync).RequireRateLimiting("login");
        endpoints.MapPost("/api/auth/v1/logout", LogoutAsync);
        endpoints.MapGet("/api/auth/v1/setup", SetupStatusAsync);
        endpoints.MapPost("/api/auth/v1/setup", SetupAsync).RequireRateLimiting("login");
        endpoints.MapGet("/api/user/v1/me", MeAsync);
        endpoints.MapGet("/api/admin/v1/users", GetUsersAsync);
        endpoints.MapPost("/api/admin/v1/users", CreateUserAsync);
        endpoints.MapPut("/api/admin/v1/users/{id:guid}", UpdateUserAsync);
        endpoints.MapDelete("/api/admin/v1/users/{id:guid}", DeleteUserAsync);
        endpoints.MapPost("/api/admin/v1/users/{id:guid}/traffic/reset", ResetTrafficAsync);
        endpoints.MapGet("/api/admin/v1/users/{id:guid}/services", GetServicesAsync);
        endpoints.MapGet("/api/admin/v1/users/{id:guid}/service-access", GetServiceAccessAsync);
        endpoints.MapPut("/api/admin/v1/users/{id:guid}/services/{serviceId:guid}", BindAsync);
        endpoints.MapDelete("/api/admin/v1/users/{id:guid}/services/{serviceId:guid}", UnbindAsync);
        endpoints.MapPost("/api/admin/v1/users/{id:guid}/services/{serviceId:guid}/credential/rotate", RotateCredentialAsync);
        endpoints.MapPost("/api/admin/v1/users/{id:guid}/services/{serviceId:guid}/credential/revoke", RevokeCredentialAsync);
        endpoints.MapGet("/api/admin/v1/usage", GetAdminUsageAsync);
        endpoints.MapGet("/api/admin/v1/usage/previous", GetPreviousUsageAsync);
        endpoints.MapGet("/api/user/v1/usage", GetUserUsageAsync);
        endpoints.MapGet("/api/user/v1/usage/breakdown", GetOwnUsageBreakdownAsync);
        endpoints.MapPost("/api/user/v1/subscription-token/rotate", RotateOwnSubscriptionTokenAsync);
        endpoints.MapGet("/api/user/v1/subscription-token", GetOwnTokenAsync);
    }

    private static async Task<IResult> LoginAsync(LoginRequest request, HttpContext http, SqliteServerRepository repository,
        PasswordService passwords, LoginThrottle throttle, TimeProvider time, CancellationToken ct)
    {
        var address = ClientAddress(http);
        if (!TryUsername(request.Username, out _, out var normalized) ||
            request.Password is not { Length: >= 1 and <= 256 })
        {
            await RecordLoginAsync(http, repository, time, request.Username, LoginMethods.Password, LoginResults.Failed, ct);
            return SignInFailed(http, throttle.Failed(address, null), "用户名或密码不正确");
        }
        if (throttle.RetryAfter(address, normalized) is { } wait)
        {
            await RecordLoginAsync(http, repository, time, request.Username, LoginMethods.Password, LoginResults.Locked, ct);
            return LockedOut(http, wait);
        }
        var (user, hash) = await repository.GetLoginUserAsync(normalized, ct);
        if (user is null || hash is null || !user.Enabled || user.ExpiresAtUtc <= time.GetUtcNow() ||
            !passwords.Verify(request.Password, hash))
        {
            await RecordLoginAsync(http, repository, time, request.Username, LoginMethods.Password, LoginResults.Failed, ct);
            return SignInFailed(http, throttle.Failed(address, normalized), "用户名或密码不正确");
        }
        throttle.Succeeded(address, normalized);
        await RecordLoginAsync(http, repository, time, user.Username, LoginMethods.Password, LoginResults.Success, ct);
        return await IssueSessionAsync(user, repository, time, ct, request.Remember);
    }

    internal static string ClientAddress(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    /// <summary>Writes the attempt to the login log; what was typed and the browser are cut to a sane length.</summary>
    internal static Task RecordLoginAsync(HttpContext http, SqliteServerRepository repository, TimeProvider time,
        string? username, string method, string result, CancellationToken ct)
    {
        static string? Cut(string? value, int length) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim() is var trimmed && trimmed.Length > length ? trimmed[..length] : value.Trim();
        return repository.RecordLoginEventAsync(new LoginEventRecord(Guid.NewGuid(), time.GetUtcNow(), Cut(username, 64),
            method, result, ClientAddress(http), Cut(http.Request.Headers.UserAgent.ToString(), 300)), ct);
    }

    /// <summary>429 with how long to wait, in minutes the user can read and in Retry-After.</summary>
    internal static IResult LockedOut(HttpContext http, TimeSpan wait)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(new ApiErrorResponse($"登录失败次数过多，请 {Math.Max(1, (seconds + 59) / 60)} 分钟后再试。"),
            ServerJsonSerializerContext.Default.ApiErrorResponse, statusCode: StatusCodes.Status429TooManyRequests);
    }

    /// <summary>A failed sign-in; the last couple of tries say how many are left before the lockout.</summary>
    internal static IResult SignInFailed(HttpContext http, int triesLeft, string reason) =>
        triesLeft switch
        {
            0 => LockedOut(http, LoginThrottle.Lockout),
            <= 2 => Results.Json(new ApiErrorResponse($"{reason}，再错 {triesLeft} 次将锁定 {(int)LoginThrottle.Lockout.TotalMinutes} 分钟。"),
                ServerJsonSerializerContext.Default.ApiErrorResponse, statusCode: StatusCodes.Status401Unauthorized),
            _ => Results.Unauthorized(),
        };

    private static async Task<IResult> SetupStatusAsync(SqliteServerRepository repository, CancellationToken ct) =>
        Results.Json(new SetupStatusResponse((await repository.GetUsersAsync(ct)).Count == 0),
            ServerJsonSerializerContext.Default.SetupStatusResponse);

    /// <summary>First run only: creates the initial administrator and signs it in.</summary>
    private static async Task<IResult> SetupAsync(SetupRequest request, HttpContext http, AdminTokenAuthentication bootstrap,
        SqliteServerRepository repository, PasswordService passwords, LoginThrottle throttle, TimeProvider time,
        CancellationToken ct)
    {
        var address = ClientAddress(http);
        if (throttle.RetryAfter(address, "#setup") is { } wait)
        {
            await RecordLoginAsync(http, repository, time, request.Username, LoginMethods.Setup, LoginResults.Locked, ct);
            return LockedOut(http, wait);
        }
        if (!bootstrap.Matches(request.Token))
        {
            await RecordLoginAsync(http, repository, time, request.Username, LoginMethods.Setup, LoginResults.Failed, ct);
            return SignInFailed(http, throttle.Failed(address, "#setup"), "安装令牌不正确");
        }
        if ((await repository.GetUsersAsync(ct)).Count != 0) return Results.Conflict();
        if (!TryUsername(request.Username, out var username, out var normalized) ||
            request.Password is not { Length: >= MinimumPasswordLength and <= 256 }) return Results.BadRequest();
        var issue = await repository.CreateUserAsync(Guid.NewGuid(), username, normalized, passwords.Hash(request.Password),
            "Admin", true, null, null, NewToken(), ct);
        await repository.SetUserGroupAsync(issue.User.Id, SqliteServerRepository.DefaultGroupId, ct);
        await RecordLoginAsync(http, repository, time, issue.User.Username, LoginMethods.Setup, LoginResults.Success, ct);
        return await IssueSessionAsync(issue.User, repository, time, ct);
    }

    /// <summary>A normal sign-in lasts a day; "stay signed in" lasts 30 days.</summary>
    internal static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(24);
    internal static readonly TimeSpan RememberedSessionLifetime = TimeSpan.FromDays(30);

    internal static async Task<IResult> IssueSessionAsync(UserRecord user, SqliteServerRepository repository,
        TimeProvider time, CancellationToken ct, bool remember = false)
    {
        var expiry = time.GetUtcNow() + (remember ? RememberedSessionLifetime : SessionLifetime);
        var issue = await repository.CreateSessionAsync(user, NewToken(), expiry, ct);
        return Results.Json(new LoginResponse(issue.Token, issue.ExpiresAtUtc, ToResponse(issue.User)),
            ServerJsonSerializerContext.Default.LoginResponse);
    }

    private static async Task<IResult> LogoutAsync(HttpRequest request, SqliteServerRepository repository,
        CancellationToken ct)
    {
        var token = UserAuthentication.GetBearer(request);
        if (token is not null) await repository.RevokeSessionAsync(token, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(HttpRequest request, UserAuthentication auth, CancellationToken ct)
    {
        var user = await auth.AuthenticateAsync(request, ct);
        return user is null
            ? Results.Unauthorized()
            : Results.Json(ToResponse(user), ServerJsonSerializerContext.Default.UserResponse);
    }

    private static async Task<IResult> GetUsersAsync(HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository repo, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var groups = await repo.GetUserGroupMapAsync(ct);
        return Results.Json([.. (await repo.GetUsersAsync(ct)).Select(user => ToResponse(user) with { GroupId = groups.GetValueOrDefault(user.Id) })],
            ServerJsonSerializerContext.Default.UserResponseArray);
    }

    private static async Task<IResult> CreateUserAsync(HttpRequest request, CreateUserRequest body,
        AdminAuthorization authorization, SqliteServerRepository repo,
        PasswordService passwords, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (!TryUsername(body.Username, out var username, out var normalized) ||
            body.Password is not { Length: >= MinimumPasswordLength and <= 256 } || body.Role is not ("Admin" or "User") ||
            !IsValidTrafficLimit(body.TrafficLimitBytes) || body.TrafficResetDay is not (null or >= 1 and <= 28))
            return Results.BadRequest();
        try
        {
            var issue = await repo.CreateUserAsync(Guid.NewGuid(), username, normalized, passwords.Hash(body.Password),
                body.Role, body.Enabled, body.TrafficLimitBytes, body.ExpiresAtUtc, NewToken(), ct);
            // Every user belongs to a group; its service list decides what the user can use.
            if (!await repo.SetUserGroupAsync(issue.User.Id, body.GroupId ?? SqliteServerRepository.DefaultGroupId, ct))
                await repo.SetUserGroupAsync(issue.User.Id, SqliteServerRepository.DefaultGroupId, ct);
            await repo.SetTrafficResetDayAsync(issue.User.Id, body.TrafficResetDay, ct);
            return Results.Json(new CreateUserResponse(ToResponse(issue.User with { TrafficResetDay = body.TrafficResetDay }), issue.SubscriptionToken),
                ServerJsonSerializerContext.Default.CreateUserResponse);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return Results.Conflict();
        }
    }

    private static async Task<IResult> UpdateUserAsync(Guid id, HttpRequest request, UpdateUserRequest body,
        AdminAuthorization authorization, SqliteServerRepository repo,
        PasswordService passwords, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        if (!TryUsername(body.Username, out var username, out var normalized) ||
            body.Password is not null and not { Length: >= MinimumPasswordLength and <= 256 } || body.Role is not ("Admin" or "User") ||
            !IsValidTrafficLimit(body.TrafficLimitBytes) || body.TrafficResetDay is not (null or >= 1 and <= 28))
            return Results.BadRequest();
        try
        {
            var user = await repo.UpdateUserAsync(id, username, normalized,
                body.Password is null ? null : passwords.Hash(body.Password), body.Role, body.Enabled,
                body.TrafficLimitBytes, body.ExpiresAtUtc, ct);
            if (user is null) return Results.NotFound();
            if (body.GroupId is { } groupId && !await repo.SetUserGroupAsync(id, groupId, ct)) return Results.BadRequest();
            await repo.SetTrafficResetDayAsync(id, body.TrafficResetDay, ct);
            return Results.Json(ToResponse(user with { TrafficResetDay = body.TrafficResetDay }) with { GroupId = body.GroupId },
                ServerJsonSerializerContext.Default.UserResponse);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return Results.Conflict();
        }
    }

    private static async Task<IResult> DeleteUserAsync(Guid id, HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository r, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return await r.DeleteUserAsync(id, ct) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> ResetTrafficAsync(Guid id, HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return await repository.ResetTrafficAsync(id, ct) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> GetServicesAsync(Guid id, HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository r, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return Results.Json([.. (await r.GetBoundServicesAsync(id, ct))],
            ServerJsonSerializerContext.Default.GuidArray);
    }

    private static async Task<IResult> BindAsync(Guid id, Guid serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository r, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return await r.BindServiceAsync(id, serviceId, ct) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> GetServiceAccessAsync(Guid id, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var bound = await repository.GetBoundServicesAsync(id, ct);
        var rows = new List<UserServiceAccessResponse>(bound.Count);
        foreach (var serviceId in bound)
        {
            var credential = (await repository.GetServiceCredentialsAsync(serviceId, false, ct))
                .SingleOrDefault(item => item.UserId == id);
            rows.Add(credential is null
                ? new UserServiceAccessResponse(serviceId, "Unsupported", false, false, false)
                : new UserServiceAccessResponse(serviceId, credential.Status, true, true, true));
        }
        return Results.Json([.. rows], ServerJsonSerializerContext.Default.UserServiceAccessResponseArray);
    }

    private static async Task<IResult> UnbindAsync(Guid id, Guid serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository r, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return await r.UnbindServiceAsync(id, serviceId, ct) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> RotateCredentialAsync(Guid id, Guid serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var credential = await repository.RotateServiceCredentialAsync(id, serviceId, ct);
        return credential is null ? Results.NotFound() : Results.NoContent();
    }

    private static async Task<IResult> RevokeCredentialAsync(Guid id, Guid serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository repository, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var credential = await repository.RevokeServiceCredentialAsync(id, serviceId, ct);
        return credential is null ? Results.NotFound() : Results.NoContent();
    }

    private static async Task<IResult> GetAdminUsageAsync(Guid? userId, Guid? serviceId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository r, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return Results.Json([.. (await r.GetUsageTotalsAsync(userId, serviceId, ct)).Select(ToResponse)],
            ServerJsonSerializerContext.Default.UsageTotalResponseArray);
    }

    private static async Task<IResult> GetPreviousUsageAsync(Guid? userId, HttpRequest request,
        AdminAuthorization authorization, SqliteServerRepository r, CancellationToken ct)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        return Results.Json([.. (await r.GetPreviousUsageAsync(userId, ct)).Select(period =>
                new PreviousUsagePeriodResponse(period.UserId, period.StartUtc, period.EndUtc,
                    [.. period.Entries.Select(ToResponse)]))],
            ServerJsonSerializerContext.Default.PreviousUsagePeriodResponseArray);
    }

    private static async Task<IResult> GetOwnUsageBreakdownAsync(HttpRequest request, UserAuthentication a,
        SqliteServerRepository r, CancellationToken ct)
    {
        var user = await a.AuthenticateAsync(request, ct);
        if (user is null) return Results.Unauthorized();
        var previous = (await r.GetPreviousUsageAsync(user.Id, ct)).SingleOrDefault();
        return Results.Json(new OwnUsageBreakdownResponse(
                [.. (await r.GetNamedUsageAsync(user.Id, ct)).Select(ToResponse)],
                previous is null ? null : new PreviousUsagePeriodResponse(previous.UserId, previous.StartUtc,
                    previous.EndUtc, [.. previous.Entries.Select(ToResponse)])),
            ServerJsonSerializerContext.Default.OwnUsageBreakdownResponse);
    }

    private static PreviousUsageEntryResponse ToResponse(PreviousUsageEntryRecord entry) =>
        new(entry.ServiceId, entry.NodeName, entry.ServiceName, entry.CountryCode, entry.UploadBytes, entry.DownloadBytes);

    private static async Task<IResult> GetUserUsageAsync(HttpRequest request, UserAuthentication a,
        SqliteServerRepository r, CancellationToken ct)
    {
        var user = await a.AuthenticateAsync(request, ct);
        return user is null
            ? Results.Unauthorized()
            : Results.Json([.. (await r.GetUsageTotalsAsync(user.Id, null, ct)).Select(ToResponse)],
                ServerJsonSerializerContext.Default.UsageTotalResponseArray);
    }

    private static async Task<IResult> GetOwnTokenAsync(HttpRequest request, UserAuthentication auth,
        SqliteServerRepository repository, CancellationToken ct)
    {
        var user = await auth.AuthenticateAsync(request, ct);
        if (user is null) return Results.Unauthorized();
        var token = await repository.GetSubscriptionTokenAsync(user.Id, ct);
        return token is null
            ? Results.NotFound()
            : Results.Json(new RotateSubscriptionTokenResponse(token, await SubscriptionUrlAsync(request, repository, token, ct)),
                ServerJsonSerializerContext.Default.RotateSubscriptionTokenResponse);
    }

    private static async Task<IResult> RotateOwnSubscriptionTokenAsync(HttpRequest request, UserAuthentication auth,
        SqliteServerRepository repository, CancellationToken ct)
    {
        var user = await auth.AuthenticateAsync(request, ct);
        if (user is null) return Results.Unauthorized();
        var token = await repository.ResetSubscriptionAsync(user.Id, NewToken(), ct);
        return token is null
            ? Results.Unauthorized()
            : Results.Json(new RotateSubscriptionTokenResponse(token, await SubscriptionUrlAsync(request, repository, token, ct)),
                ServerJsonSerializerContext.Default.RotateSubscriptionTokenResponse);
    }

    private static async Task<string> SubscriptionUrlAsync(HttpRequest request, SqliteServerRepository repository,
        string token, CancellationToken ct) =>
        $"{await PanelAddress.ResolveAsync(request, repository, ct)}/s/{Uri.EscapeDataString(token)}";

    internal static bool IsValidTrafficLimit(long? value) => value is null or >= 0 and <= MaximumBrowserSafeBytes;

    private static bool TryUsername(string? input, out string username, out string normalized)
    {
        username = (input ?? string.Empty).Normalize(NormalizationForm.FormKC).Trim();
        normalized = username.ToLowerInvariant();
        return username.Length is >= 3 and <= 64;
    }

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')
        .Replace('+', '-').Replace('/', '_');

    private static UserResponse ToResponse(UserRecord u) =>
        new(u.Id, u.Username, u.Role, u.Enabled, u.TrafficLimitBytes, u.ExpiresAtUtc, TrafficResetDay: u.TrafficResetDay);

    private static UsageTotalResponse ToResponse(UsageTotalRecord u) =>
        new(u.UserId, u.ServiceId, u.UploadBytes, u.DownloadBytes, u.UpdatedAtUtc);
}
