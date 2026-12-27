using System.Text;

namespace VibeSuperTonic.Core.IO;

/// <summary>
/// Crash-safe, multi-process-safe atomic file replacement shared across Core,
/// Daemon, Ui, Engine, and Launcher.
///
/// <para>Writes to a unique hidden sibling temp file in the destination folder
/// (so the final move stays on one filesystem), optionally restricts Unix
/// permissions to <c>0600</c> before moving, and cleans up the temp file on any
/// error. On Windows, falls back to retry / delete+move when an antivirus scanner
/// briefly holds the destination.</para>
/// </summary>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void WriteAllText(string path, string content, bool privatePermissions = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        Write(path, stream =>
        {
            using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: true);
            writer.Write(content);
        }, privatePermissions);
    }

    public static void WriteAllBytes(string path, ReadOnlySpan<byte> bytes, bool privatePermissions = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmp = TempPathFor(path);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush();
            }
            ApplyPermissionsIfRequested(tmp, privatePermissions);
            MoveIntoPlace(tmp, path);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    public static void Write(
        string path,
        Action<Stream> writeContent,
        bool privatePermissions = false,
        bool createDirectory = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writeContent);

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            if (createDirectory)
                Directory.CreateDirectory(dir);
            else if (!Directory.Exists(dir))
                throw new DirectoryNotFoundException($"Destination directory does not exist: {dir}");
        }

        string tmp = TempPathFor(path);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writeContent(fs);
                fs.Flush();
            }
            ApplyPermissionsIfRequested(tmp, privatePermissions);
            MoveIntoPlace(tmp, path);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static string TempPathFor(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        string name = Path.GetFileName(path);
        if (name.Length > 64) name = name[..64];
        return Path.Combine(dir, $".{name}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
    }

    private static void ApplyPermissionsIfRequested(string tmp, bool privatePermissions)
    {
        if (!privatePermissions || OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static void MoveIntoPlace(string tmp, string dest)
    {
        try
        {
            File.Move(tmp, dest, overwrite: true);
            return;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            // Transient sharing violation on Windows (AV / concurrent reader).
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            Thread.Sleep(25 * (attempt + 1));
            try
            {
                File.Move(tmp, dest, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 2 && ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        File.Move(tmp, dest, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort */ }
    }
}
