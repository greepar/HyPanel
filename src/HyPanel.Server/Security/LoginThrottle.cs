namespace HyPanel.Server.Security;

/// <summary>
/// Locks out sign-in after repeated failures. Failures count per client address and account, so one address
/// guessing an account is locked out of it after <see cref="AccountLimit"/> failures, and per address across all
/// accounts, so it cannot spread its guesses (<see cref="AddressLimit"/>). An account is never locked for everyone:
/// that would let anyone lock the admin out by failing on purpose. Counts live in memory and restart with the panel.
/// </summary>
internal sealed class LoginThrottle(TimeProvider timeProvider)
{
    public const int AccountLimit = 5;
    public const int AddressLimit = 20;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);
    private const int MaximumEntries = 10_000;

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    /// <summary>How long the address must wait before trying <paramref name="account"/> again; null when it may.</summary>
    public TimeSpan? RetryAfter(string address, string? account)
    {
        var now = timeProvider.GetUtcNow();
        lock (gate)
        {
            var wait = Remaining(AddressKey(address), now);
            if (account is not null && Remaining(AccountKey(address, account), now) is { } accountWait)
                wait = wait is { } addressWait && addressWait > accountWait ? addressWait : accountWait;
            return wait;
        }
    }

    /// <summary>Counts a failure and returns how many tries the address has left on the account before it locks.</summary>
    public int Failed(string address, string? account)
    {
        var now = timeProvider.GetUtcNow();
        lock (gate)
        {
            if (entries.Count >= MaximumEntries) Prune(now);
            Count(AddressKey(address), AddressLimit, now);
            var left = AddressLimit - entries[AddressKey(address)].Failures;
            if (account is not null)
            {
                Count(AccountKey(address, account), AccountLimit, now);
                left = Math.Min(left, AccountLimit - entries[AccountKey(address, account)].Failures);
            }
            return Math.Max(0, left);
        }
    }

    /// <summary>A successful sign-in forgets the address's failures on that account.</summary>
    public void Succeeded(string address, string? account)
    {
        if (account is null) return;
        lock (gate) entries.Remove(AccountKey(address, account));
    }

    private static string AddressKey(string address) => $"a|{address}";
    private static string AccountKey(string address, string account) => $"u|{address}|{account}";

    private void Count(string key, int limit, DateTimeOffset now)
    {
        if (!entries.TryGetValue(key, out var entry) || now - entry.FirstFailure >= Window && entry.LockedUntil <= now)
            entry = new Entry(now, 0, DateTimeOffset.MinValue);
        entry = entry with { Failures = entry.Failures + 1 };
        if (entry.Failures >= limit) entry = entry with { LockedUntil = now + Lockout };
        entries[key] = entry;
    }

    private TimeSpan? Remaining(string key, DateTimeOffset now)
    {
        if (!entries.TryGetValue(key, out var entry)) return null;
        if (entry.LockedUntil > now) return entry.LockedUntil - now;
        // A lockout that ran out starts the count afresh.
        if (entry.Failures >= (key.StartsWith("a|", StringComparison.Ordinal) ? AddressLimit : AccountLimit))
            entries.Remove(key);
        return null;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, entry) in entries.ToArray())
            if (entry.LockedUntil <= now && now - entry.FirstFailure >= Window) entries.Remove(key);
    }

    private sealed record Entry(DateTimeOffset FirstFailure, int Failures, DateTimeOffset LockedUntil);
}
