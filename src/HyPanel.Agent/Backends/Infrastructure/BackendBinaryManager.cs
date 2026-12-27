using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HyPanel.Shared.Contracts;

namespace HyPanel.Agent.Backends.Infrastructure;

public sealed class BackendBinaryManager(
    AgentEnrollmentOptions options,
    AgentCredentialStore credentialStore,
    HttpClient httpClient,
    bool isDevelopment,
    ILogger<BackendBinaryManager> logger,
    TimeProvider? timeProvider = null)
{
    private static readonly SemaphoreSlim DownloadLock = new(1, 1);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    private const long MaximumArtifactSize = 512L * 1024 * 1024;

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private static readonly TimeSpan VerificationInterval = TimeSpan.FromHours(1);
    // Guarded by DownloadLock. Only non-executing probes may reuse these checks.
    private readonly Dictionary<string, Verification> verified = new(StringComparer.Ordinal);
    private sealed record Verification(string Sha256, DateTime LastWriteUtc, long Timestamp);

    public string CurrentRid => RuntimeInformation.RuntimeIdentifier;

    /// <summary>
    /// Deletes backend binaries the applied desired state no longer references (older versions after an update, the
    /// standard Hysteria build once the AVX one is in use) and the directories they leave empty. Binaries that cannot
    /// be deleted, such as a running executable on Windows, are left for the next pass.
    /// </summary>
    public async Task PruneUnusedAsync(IReadOnlyList<BackendArtifact> keep, CancellationToken cancellationToken)
    {
        var root = Path.Combine(options.DataDirectory, "backends");
        if (!Directory.Exists(root)) return;
        var kept = keep.Select(artifact => Path.GetFullPath(Path.Combine(root, BinaryFolder(artifact), artifact.FileName)))
            .ToHashSet(StringComparer.Ordinal);
        await DownloadLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray())
            {
                if (kept.Contains(Path.GetFullPath(file))) continue;
                try
                {
                    File.Delete(file);
                    verified.Remove(Path.GetFullPath(file));
                    logger.LogInformation("Removed unused backend binary {File}.", Path.GetRelativePath(root, file));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
            foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length).ToArray())
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        finally
        {
            DownloadLock.Release();
        }
    }

    public Task<string> EnsureAsync(BackendArtifact artifact, CancellationToken cancellationToken) =>
        EnsureArtifactAsync(artifact, allowCached: false, cancellationToken);

    internal Task<string> EnsureForProbeAsync(BackendArtifact artifact, CancellationToken cancellationToken) =>
        EnsureArtifactAsync(artifact, allowCached: true, cancellationToken);

    private async Task<string> EnsureArtifactAsync(BackendArtifact artifact, bool allowCached,
        CancellationToken cancellationToken)
    {
        ValidateArtifact(artifact);
        var root = Path.Combine(options.DataDirectory, "backends");
        var destinationDirectory = Path.Combine(root, BinaryFolder(artifact));
        var destination = EnsureChildPath(destinationDirectory, artifact.FileName);
        string RememberVerifiedFile()
        {
            verified[destination] = new Verification(artifact.Sha256, File.GetLastWriteTimeUtc(destination),
                clock.GetTimestamp());
            return destination;
        }

        await DownloadLock.WaitAsync(cancellationToken);
        try
        {
            if (allowCached && verified.TryGetValue(destination, out var previous)
                && previous.Sha256 == artifact.Sha256
                && clock.GetElapsedTime(previous.Timestamp) < VerificationInterval)
            {
                var file = new FileInfo(destination);
                if (file.Exists && file.Length == artifact.Size && file.LastWriteTimeUtc == previous.LastWriteUtc)
                    return destination;
            }

            verified.Remove(destination);
            Directory.CreateDirectory(destinationDirectory);
            if (await IsExpectedFileAsync(destination, artifact, cancellationToken))
            {
                SetExecutable(destination);
                return RememberVerifiedFile();
            }

            // Agents before 0.5.38 kept a copy per backend type (backends/<type>/<version>/<rid>/<file>); reuse one.
            foreach (var legacy in Directory.Exists(root)
                         ? Directory.EnumerateFiles(root, artifact.FileName, SearchOption.AllDirectories)
                         : [])
            {
                if (Path.GetFullPath(legacy) == destination || !await IsExpectedFileAsync(legacy, artifact, cancellationToken))
                    continue;
                var copy = EnsureChildPath(destinationDirectory, $".{artifact.FileName}.{Guid.NewGuid():N}.tmp");
                try
                {
                    File.Copy(legacy, copy);
                    SetExecutable(copy);
                    File.Move(copy, destination, overwrite: true);
                }
                finally
                {
                    if (File.Exists(copy)) File.Delete(copy);
                }
                return RememberVerifiedFile();
            }

            DiskSpace.Require(destinationDirectory, artifact.Size);

            var credentials = await credentialStore.TryLoadAsync(cancellationToken)
                ?? throw new InvalidOperationException("Agent credentials are required to download a backend binary.");
            var panelUri = ValidatePanelUri(credentials.PanelBaseUrl);
            var assetUri = new Uri(panelUri, "/api/backend-releases/v1/assets/" + Uri.EscapeDataString(artifact.FileName));
            var temporary = EnsureChildPath(destinationDirectory, $".{artifact.FileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, assetUri);
                request.Headers.Add("X-HyPanel-Agent-Id", credentials.AgentId.ToString("D"));
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", credentials.AgentSecret);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(DownloadTimeout);
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                ValidateResponseOrigin(panelUri, response.RequestMessage?.RequestUri);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, timeout.Token);
                    if (read == 0) break;
                    total = checked(total + read);
                    if (total > artifact.Size) throw new InvalidDataException("Backend asset exceeded its declared size.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                }
                await output.FlushAsync(timeout.Token);
                if (total != artifact.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(artifact.Sha256)))
                {
                    throw new InvalidDataException("Backend asset size or SHA-256 did not match its declared artifact.");
                }
                SetExecutable(temporary);
                File.Move(temporary, destination, overwrite: true);
                return RememberVerifiedFile();
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        finally
        {
            DownloadLock.Release();
        }
    }

    /// <summary>
    /// One folder per released file. The file name already names the engine, version, platform and build variant, so
    /// backends sharing an engine (Xray REALITY and Hysteria 2 on Xray, every Mihomo protocol) share one copy.
    /// </summary>
    // The whole name: versions contain dots, so dropping an "extension" would merge different versions.
    private static string BinaryFolder(BackendArtifact artifact) => artifact.FileName;

    private async Task<bool> IsExpectedFileAsync(string path, BackendArtifact artifact, CancellationToken cancellationToken)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != artifact.Size) return false;
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(artifact.Sha256));
    }

    private void ValidateArtifact(BackendArtifact artifact)
    {
        if (artifact.Rid != CurrentRid || artifact.RequiresAvx && !CpuFeatures.SupportsX64V3 || artifact.Size is <= 0 or > MaximumArtifactSize || !IsSafeComponent(artifact.BackendType) || !IsSafeComponent(artifact.Version) || !IsSafeBaseName(artifact.FileName) ||
            artifact.Sha256.Length != 64 || artifact.Sha256.Any(character => !(character is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("The backend artifact is invalid for this Agent.");
    }

    private Uri ValidatePanelUri(string panelBaseUrl)
    {
        if (!Uri.TryCreate(panelBaseUrl, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(isDevelopment && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("The configured Panel URL must use HTTPS (except loopback HTTP in Development).");
        return uri;
    }

    private static void ValidateResponseOrigin(Uri panel, Uri? finalUri)
    {
        if (finalUri is null || !string.Equals(panel.Scheme, finalUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(panel.Host, finalUri.Host, StringComparison.OrdinalIgnoreCase) || panel.Port != finalUri.Port)
            throw new InvalidDataException("Backend download was redirected away from the configured Panel origin.");
    }

    private static bool IsSafeBaseName(string value) => Path.GetFileName(value) == value && IsSafeComponent(value);
    private static bool IsSafeComponent(string value) => !string.IsNullOrWhiteSpace(value) && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');
    private static string EnsureChildPath(string parent, string name)
    {
        var root = Path.GetFullPath(parent) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(parent, name));
        return path.StartsWith(root, StringComparison.Ordinal) ? path : throw new InvalidDataException("Path escapes its managed directory.");
    }

    private void SetExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { logger.LogWarning(exception, "Could not mark backend binary executable: {Path}", path); throw; }
    }
}
