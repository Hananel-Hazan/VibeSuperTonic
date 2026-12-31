using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Avalonia;
using VibeSuperTonic.Core.Settings;

namespace VibeSuperTonic.Ui.Services;

/// <summary>
/// Process-wide serialized read and read-modify-write access to <c>settings.json</c>
/// and <c>pronunciations.json</c> off the UI thread.
///
/// <para>Every mutation acquires a per-path <see cref="SemaphoreSlim"/>, re-reads the
/// latest on-disk JSON inside the lock, applies the caller's mutator, and persists
/// atomically through <see cref="SettingsDocument.Write"/> so concurrent saves across
/// tabs or banners never lose keys.</para>
/// </summary>
public static class SettingsStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static bool ForceOffloadForTest { get; set; }

    private static bool ShouldOffload =>
        ForceOffloadForTest || Application.Current is App;

    private static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try { return Path.GetFullPath(path.Trim()); }
        catch { return path.Trim(); }
    }

    private static SemaphoreSlim GateFor(string normalizedPath) =>
        Gates.GetOrAdd(normalizedPath, static _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Read <paramref name="path"/> under the per-path semaphore, offloading to the
    /// thread pool when running in the desktop application.
    /// </summary>
    public static Task<JsonObject> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizePath(path);
        if (ShouldOffload)
            return Task.Run(() => ReadCoreAsync(normalized, cancellationToken), cancellationToken);
        return ReadCoreAsync(normalized, cancellationToken);
    }

    /// <summary>
    /// Atomically read-modify-write <paramref name="path"/> under the per-path semaphore
    /// (offloaded to the thread pool in the desktop application). Re-reads the latest disk
    /// state inside the lock before invoking <paramref name="mutator"/>, and writes only
    /// when <paramref name="mutator"/> returns <c>true</c>.
    /// </summary>
    public static Task<bool> UpdateAsync(
        string path,
        Func<JsonObject, bool> mutator,
        bool stampSchema = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        string normalized = NormalizePath(path);
        if (ShouldOffload)
            return Task.Run(() => UpdateCoreAsync(normalized, mutator, stampSchema, cancellationToken), cancellationToken);
        return UpdateCoreAsync(normalized, mutator, stampSchema, cancellationToken);
    }

    private static async Task<JsonObject> ReadCoreAsync(string normalized, CancellationToken cancellationToken)
    {
        var gate = GateFor(normalized);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return SettingsDocument.Read(normalized);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<bool> UpdateCoreAsync(
        string normalized,
        Func<JsonObject, bool> mutator,
        bool stampSchema,
        CancellationToken cancellationToken)
    {
        var gate = GateFor(normalized);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var root = SettingsDocument.Read(normalized);
            if (!mutator(root))
                return false;

            SettingsDocument.Write(normalized, root, stampSchema);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }
}
