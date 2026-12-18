using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Telemetry;

namespace VibeSuperTonic.Core.Diagnostics;

/// <summary>Inputs collected to build a text-redacted diagnostics ZIP bundle.</summary>
public sealed record DiagBundleInput(
    string AppVersion,
    string? DataDir,
    StatusPayload? Status = null,
    ConfigPayload? Config = null,
    SessionSnapshot? Diagnostics = null,
    string? ExtraSummaryText = null,
    int MaxLogBytesPerFile = 256 * 1024);

/// <summary>
/// Builds a privacy-safe, text-redacted ZIP bundle for bug reports
/// (<c>vst-ctl diagnostics --bundle</c> on Linux and
/// <c>VibeSuperTonic.exe --diag</c> on Windows) with zero external packages.
///
/// <para><b>No spoken text leaks into the archive:</b> <c>StatusPayload.Text</c>,
/// <c>SessionSnapshot.TextSnippet</c>, and any log line carrying quoted spoken
/// payloads are scrubbed before writing.</para>
/// </summary>
public static class DiagBundle
{
    public const string RedactedMarker = "[REDACTED]";

    private static readonly Regex LogSnippetPattern = new(
        @"(?i)(\b(?:text|snippet|speaking|spoken|utterance)\s*[:=]\s*)(.+)$",
        RegexOptions.Compiled);

    /// <summary>Return a copy of <paramref name="status"/> with spoken text removed.</summary>
    public static StatusPayload RedactStatus(StatusPayload status) =>
        status.Text is null
            ? status
            : status with { Text = $"{RedactedMarker} ({status.Text.Length} chars)" };

    /// <summary>Return a serialized JSON copy of <paramref name="snapshot"/> with <c>CurrentText</c> removed.</summary>
    public static string RedactDiagnosticsJson(SessionSnapshot snapshot)
    {
        string raw = Protocol.Encode(snapshot);
        return RedactJson(raw);
    }

    /// <summary>Scrub any inline spoken-text snippets from a log line.</summary>
    public static string RedactLogLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return line;
        return LogSnippetPattern.Replace(line, m => m.Groups[1].Value + RedactedMarker);
    }

    /// <summary>Scrub any text-snippet keys from a JSON object tree (best effort).</summary>
    public static string RedactJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;
        try
        {
            var node = JsonNode.Parse(json);
            if (node is null) return json;
            ScrubNode(node);
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static void ScrubNode(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (string key in obj.Select(kv => kv.Key).ToArray())
            {
                if (key.Equals("TextSnippet", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("CurrentText", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("LastText", StringComparison.OrdinalIgnoreCase))
                {
                    if (obj[key] is not null) obj[key] = RedactedMarker;
                }
                else if (obj[key] is { } child)
                {
                    ScrubNode(child);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not null) ScrubNode(item);
            }
        }
    }

    /// <summary>
    /// Create a redacted diagnostics ZIP at <paramref name="outputZipPath"/>.
    /// Returns the list of entry names written into the archive.
    /// </summary>
    public static IReadOnlyList<string> Create(string outputZipPath, DiagBundleInput input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputZipPath);
        ArgumentNullException.ThrowIfNull(input);

        string fullOut = Path.GetFullPath(outputZipPath);
        string? outDir = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        string tempZip = Path.Combine(
            outDir ?? Path.GetTempPath(),
            $".diag-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");

        var entries = new List<string>();
        try
        {
            using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                string manifest = $"""
                    VibeSuperTonic Diagnostics Bundle (text-redacted)
                    Version:      {input.AppVersion}
                    CreatedUtc:   {DateTime.UtcNow:O}
                    OS:           {RuntimeInformation.OSDescription}
                    Architecture: {RuntimeInformation.ProcessArchitecture}
                    Runtime:      {RuntimeInformation.FrameworkDescription}
                    DataDir:      {input.DataDir ?? "(none)"}
                    Privacy:      Spoken text and snippets are stripped or replaced with {RedactedMarker}.
                    """;
                WriteTextEntry(zip, "manifest.txt", manifest + "\n", entries);

                if (input.Status is { } status)
                {
                    WriteTextEntry(zip, "status.json",
                        Protocol.Encode(RedactStatus(status)) + "\n", entries);
                }

                if (input.Config is { } config)
                {
                    WriteTextEntry(zip, "config.json",
                        Protocol.Encode(config) + "\n", entries);
                }

                if (input.Diagnostics is { } diag)
                {
                    WriteTextEntry(zip, "diagnostics.json",
                        RedactDiagnosticsJson(diag), entries);
                }

                if (!string.IsNullOrWhiteSpace(input.ExtraSummaryText))
                {
                    WriteTextEntry(zip, "summary.txt",
                        RedactLogContent(input.ExtraSummaryText), entries);
                }

                if (!string.IsNullOrWhiteSpace(input.DataDir) && Directory.Exists(input.DataDir))
                {
                    foreach (string name in new[] { "settings.json", "benchmark.json", "usage.json" })
                    {
                        string file = Path.Combine(input.DataDir, name);
                        if (!File.Exists(file)) continue;
                        try
                        {
                            string raw = File.ReadAllText(file);
                            WriteTextEntry(zip, name, RedactJson(raw), entries);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            WriteTextEntry(zip, $"{name}.error.txt", $"could not read {name}: {ex.Message}\n", entries);
                        }
                    }

                    string logsDir = Path.Combine(input.DataDir, "logs");
                    if (Directory.Exists(logsDir))
                    {
                        foreach (string logFile in Directory.EnumerateFiles(logsDir, "*.log").OrderBy(p => p, StringComparer.Ordinal))
                        {
                            string entryName = $"logs/{Path.GetFileName(logFile)}";
                            try
                            {
                                string tail = ReadTailText(logFile, input.MaxLogBytesPerFile);
                                WriteTextEntry(zip, entryName, RedactLogContent(tail), entries);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                WriteTextEntry(zip, $"{entryName}.error.txt", $"could not read log: {ex.Message}\n", entries);
                            }
                        }
                    }
                }
            }

            File.Move(tempZip, fullOut, overwrite: true);
            return entries;
        }
        catch
        {
            try { File.Delete(tempZip); } catch { }
            throw;
        }
    }

    private static string RedactLogContent(string text)
    {
        // A logged value can span lines: the Windows engine writes
        // spoken="<text>" and the text keeps its own line breaks, so the lines
        // after a redacted one, up to the next line that starts with a
        // timestamp or a date, are part of the same value and go too.
        // Measured on Windows 2026-12-18: the second line of a two-line
        // utterance reached the bundle.
        var sb = new StringBuilder(text.Length);
        using var reader = new StringReader(text);
        string? line;
        bool continuing = false;
        while ((line = reader.ReadLine()) is not null)
        {
            if (continuing && !StartsNewEntry(line))
            {
                sb.AppendLine(RedactedMarker);
                continue;
            }
            string redacted = RedactLogLine(line);
            continuing = redacted != line;
            sb.AppendLine(redacted);
        }
        return sb.ToString();
    }

    private static readonly Regex NewEntryPattern = new(
        @"^\s*(\[\d{2}:\d{2}|\d{4}-\d{2}-\d{2}|\d{2}:\d{2}:\d{2})", RegexOptions.Compiled);

    private static bool StartsNewEntry(string line) => NewEntryPattern.IsMatch(line);

    private static string ReadTailText(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long len = fs.Length;
        bool truncated = len > maxBytes;
        if (truncated) fs.Seek(len - maxBytes, SeekOrigin.Begin);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string content = sr.ReadToEnd();
        return truncated ? $"[truncated to last {maxBytes:N0} bytes]\n" + content : content;
    }

    private static void WriteTextEntry(ZipArchive zip, string name, string content, List<string> entries)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
        entries.Add(name);
    }
}
