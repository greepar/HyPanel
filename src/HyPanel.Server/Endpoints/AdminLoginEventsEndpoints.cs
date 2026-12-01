using HyPanel.Server.Persistence;

namespace HyPanel.Server.Endpoints;

/// <summary>The login log on the settings page: every sign-in attempt, newest first.</summary>
internal static class AdminLoginEventsEndpoints
{
    private const int MaximumListed = 500;

    public static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/api/admin/v1/login-events", ListAsync);

    private static async Task<IResult> ListAsync(HttpRequest request, AdminAuthorization authorization,
        SqliteServerRepository repository, CancellationToken ct, int? limit = null, bool failures = false)
    {
        var access = await authorization.AuthorizeAsync(request, ct);
        if (access != AdminAccessResult.Allowed) return AdminAuthorization.Failure(access);
        var events = await repository.GetLoginEventsAsync(Math.Clamp(limit ?? 100, 1, MaximumListed), failures, ct);
        return Results.Json([.. events.Select(item => new LoginEventResponse(item.Id, item.OccurredAtUtc, item.Username,
                item.Method, item.Result, item.IpAddress, item.UserAgent))],
            ServerJsonSerializerContext.Default.LoginEventResponseArray);
    }
}
