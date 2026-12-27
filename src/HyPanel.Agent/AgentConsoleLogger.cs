namespace HyPanel.Agent;

/// <summary>Unix supervisors capture standard output and error directly.</summary>
internal sealed class AgentConsoleLogger<T>(IConfiguration config) : ILogger<T>
{
    private readonly LogLevel minimum = MinimumLevel(config);

    private static LogLevel MinimumLevel(IConfiguration config)
    {
        foreach (var prefix in new[] { "Logging:Console:LogLevel:", "Logging:LogLevel:" })
        {
            var category = typeof(T).FullName!;
            while (true)
            {
                if (Enum.TryParse<LogLevel>(config[prefix + category], true, out var level)) return level;
                var dot = category.LastIndexOf('.');
                if (dot < 0) break;
                category = category[..dot];
            }
            if (Enum.TryParse<LogLevel>(config[prefix + "Default"], true, out var fallback)) return fallback;
        }
        return LogLevel.Information;
    }

    public bool IsEnabled(LogLevel level) => level >= minimum && level != LogLevel.None;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(level)) return;
        var output = level >= LogLevel.Warning ? Console.Error : Console.Out;
        output.WriteLine($"{level} {typeof(T).Name}: {formatter(state, exception)}");
        if (exception is not null) output.WriteLine(exception);
    }
}
