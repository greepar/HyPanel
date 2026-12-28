using HyPanel.Server.Persistence;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;

namespace HyPanel.Server.Releases;

internal sealed class InstallCodeService(TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<string, InstallCodeEntry> entries = new(StringComparer.Ordinal);

    public string Issue(string platform, EnrollmentTokenIssue issue, string baseUrl)
    {
        var expiresAtUtc = issue.Token.ExpiresAtUtc;
        RemoveExpired();
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            if (entries.TryAdd(code, new InstallCodeEntry(platform, issue.PlaintextToken, baseUrl, expiresAtUtc, issue.Token.Id))) return code;
        }

        throw new InvalidOperationException("Could not allocate a unique temporary install code.");
    }

    public async Task<InstallCodeEntry?> LookupAsync(string? code, SqliteServerRepository repository,
        CancellationToken cancellationToken)
    {
        if (code is null || code.Length != 6 || code.Any(character => character is < '0' or > '9') ||
            !entries.TryGetValue(code, out var entry)) return null;

        // Downloads can be retried. Enrollment atomically consumes the token in SQLite.
        var token = await repository.GetEnrollmentTokenAsync(entry.TokenId, cancellationToken);
        if (token is { ConsumedAtUtc: null } && token.ExpiresAtUtc > timeProvider.GetUtcNow()) return entry;
        entries.TryRemove(new KeyValuePair<string, InstallCodeEntry>(code, entry));
        return null;
    }

    private void RemoveExpired()
    {
        var nowUtc = timeProvider.GetUtcNow();
        foreach (var pair in entries)
            if (pair.Value.ExpiresAtUtc <= nowUtc) entries.TryRemove(pair);
    }
}

internal sealed record InstallCodeEntry(string Platform, string EnrollmentToken, string BaseUrl, DateTimeOffset ExpiresAtUtc, Guid TokenId);
