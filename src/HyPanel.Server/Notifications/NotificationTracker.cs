namespace HyPanel.Server.Notifications;

/// <summary>
/// A state worth a notification while it lasts, such as "node X is offline". <see cref="Key"/> identifies one
/// occurrence: the event is sent when the key first appears and has lasted <see cref="Hold"/>, and not again while it
/// stays. When the key goes away the recovery event (if any) is sent, but only if <see cref="HealthyKey"/> is among
/// the healthy facts, so a deleted node or a disabled service does not read as "recovered".
/// </summary>
internal sealed record NotificationCondition(
    string Key,
    string Type,
    string Title,
    string Message,
    IReadOnlyDictionary<string, string> Data,
    string? Link = null,
    TimeSpan Hold = default,
    string? RecoveryType = null,
    string? RecoveryTitle = null,
    string? RecoveryMessage = null,
    string? HealthyKey = null);

/// <summary>Turns successive snapshots of conditions into events. The first snapshot is only a baseline.</summary>
internal sealed class NotificationTracker
{
    private readonly Dictionary<string, NotificationCondition> notified = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> pending = new(StringComparer.Ordinal);
    private bool baselined;

    public IReadOnlyList<NotificationEvent> Step(IReadOnlyCollection<NotificationCondition> conditions,
        IReadOnlySet<string> healthy, DateTimeOffset now)
    {
        var events = new List<NotificationEvent>();
        var current = new Dictionary<string, NotificationCondition>(StringComparer.Ordinal);
        foreach (var condition in conditions) current.TryAdd(condition.Key, condition);

        if (!baselined)
        {
            // What is already wrong when the panel starts was there before it; only changes from here on are news.
            foreach (var (key, condition) in current) notified[key] = condition;
            baselined = true;
            return events;
        }

        foreach (var (key, condition) in current)
        {
            if (notified.ContainsKey(key)) continue;
            if (!pending.TryGetValue(key, out var since)) pending[key] = since = now;
            if (now - since < condition.Hold) continue;
            pending.Remove(key);
            notified[key] = condition;
            events.Add(new NotificationEvent(Guid.NewGuid(), condition.Type, condition.Title, condition.Message, now,
                condition.Data, condition.Link));
        }

        foreach (var key in pending.Keys.Where(key => !current.ContainsKey(key)).ToArray()) pending.Remove(key);

        foreach (var (key, condition) in notified.Where(item => !current.ContainsKey(item.Key)).ToArray())
        {
            notified.Remove(key);
            if (condition.RecoveryType is null || !healthy.Contains(condition.HealthyKey ?? key)) continue;
            events.Add(new NotificationEvent(Guid.NewGuid(), condition.RecoveryType, condition.RecoveryTitle!,
                condition.RecoveryMessage!, now, condition.Data, condition.Link));
        }

        return events;
    }
}
