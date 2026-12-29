using System.Diagnostics;
using System.Text.Json;
using HyPanel.Shared.Contracts;

namespace HyPanel.Agent.Updates;

internal static class AgentUpdateEntrypoint
{
    public static bool TryRun(string[] args, out Task<int> result)
    {
        if (args is ["--self-test"])
        {
            var rid = BuildInfo.RuntimeIdentifier;
            // Old updaters require the staged binary to echo the exact RID of their pending offer.
            if (OperatingSystem.IsLinux() && Environment.ProcessPath is { } path &&
                path.EndsWith(".staged", StringComparison.Ordinal))
            {
                var directory = Environment.GetEnvironmentVariable("HYPANEL_DATA_DIR") ?? "/var/lib/hypanel-agent";
                var file = Path.Combine(directory, AgentUpdateStateStore.FileName);
                if (File.Exists(file))
                {
                    var offer = JsonSerializer.Deserialize(File.ReadAllBytes(file),
                        AgentSyncJsonSerializerContext.Default.AgentUpdateLocalState);
                    if (offer is not null && offer.TargetVersion == BuildInfo.Version &&
                        AgentPlatform.Canonical(offer.Rid) == rid &&
                        AgentUpdater.StagedExecutablePath(offer.InstallPath) == path)
                        rid = offer.Rid;
                }
            }
            Console.Out.WriteLine($"{BuildInfo.Version}\t{rid}");
            result = Task.FromResult(string.IsNullOrWhiteSpace(BuildInfo.Version)
                                     || string.IsNullOrWhiteSpace(BuildInfo.RuntimeIdentifier) ? 1 : 0);
            return true;
        }
        if (args is ["--update-helper", var pidText, var targetPath, var stagedPath, var updateIdText]
            && int.TryParse(pidText, out var pid) && Guid.TryParse(updateIdText, out var updateId))
        {
            result = RunWindowsHelperAsync(pid, targetPath, stagedPath, updateId);
            return true;
        }
        result = Task.FromResult(0);
        return false;
    }

    private static async Task<int> RunWindowsHelperAsync(int parentPid, string targetPath, string stagedPath, Guid updateId)
    {
        if (!OperatingSystem.IsWindows() || updateId == Guid.Empty || !IsWindowsAgentExecutable(targetPath)) return 2;
        var helperPath = Path.GetFullPath(Environment.ProcessPath ?? string.Empty);
        var target = Path.GetFullPath(targetPath);
        var staged = Path.GetFullPath(stagedPath);
        if (!IsValidWindowsHelperPaths(helperPath, target, staged)) return 2;
        var dataDirectory = Environment.GetEnvironmentVariable("HYPANEL_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDirectory)) return 2;
        var statePath = Path.Combine(dataDirectory, AgentUpdateStateStore.FileName);
        if (!File.Exists(statePath)) return 2;
        var state = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(statePath),
            AgentSyncJsonSerializerContext.Default.AgentUpdateLocalState);
        if (state is null || state.UpdateId != updateId || state.Status != AgentUpdateStatus.Applying
            || !Path.GetFullPath(state.InstallPath).Equals(target, StringComparison.OrdinalIgnoreCase)) return 2;
        try
        {
            using var parent = Process.GetProcessById(parentPid);
            var parentPath = Path.GetFullPath(parent.MainModule?.FileName ?? string.Empty);
            if (!parentPath.Equals(target, StringComparison.OrdinalIgnoreCase)) return 2;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await parent.WaitForExitAsync(timeout.Token);
            var previous = AgentUpdater.PreviousPath(target);
            AgentUpdater.ReplacePreservingOld(staged, target, previous);
            using var start = Process.Start(new ProcessStartInfo("sc.exe", "start HyPanelAgent")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (start is null) throw new InvalidOperationException();
            await start.WaitForExitAsync();
            return start.ExitCode == 0 ? 0 : 3;
        }
        catch
        {
            var previous = AgentUpdater.PreviousPath(target);
            if (File.Exists(previous))
            {
                AgentUpdater.TryDelete(target + ".failed");
                if (File.Exists(target)) File.Move(target, target + ".failed", overwrite: true);
                File.Move(previous, target, overwrite: true);
            }
            try
            {
                using var restart = Process.Start(new ProcessStartInfo("sc.exe", "start HyPanelAgent")
                { UseShellExecute = false, CreateNoWindow = true });
                if (restart is not null) await restart.WaitForExitAsync();
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Best effort: the service manager's recovery policy restarts the Agent anyway.
            }
            return 3;
        }
    }

    internal static bool IsValidWindowsHelperPaths(string helperPath, string targetPath, string stagedPath)
    {
        var target = Path.GetFullPath(targetPath);
        return Path.GetFullPath(helperPath).Equals(target + ".update-helper.exe", StringComparison.OrdinalIgnoreCase)
               && Path.GetFullPath(stagedPath).Equals(AgentUpdater.StagedExecutablePath(target),
                   StringComparison.OrdinalIgnoreCase)
               && IsWindowsAgentExecutable(target);
    }

    private static bool IsWindowsAgentExecutable(string path) =>
        Path.GetFileName(path).Equals("hypanel-agent.exe", StringComparison.OrdinalIgnoreCase);
}
