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
public static partial class DiagBundle
{
    public const string RedactedMarker = "[REDACTED]";

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [GeneratedRegex(@"(?i)(\b(?:text|snippet|speaking|spoken|utterance|preview)\s*[:=]\s*)(.*)$")]
    private static partial Regex LogSnippetPattern();

    [GeneratedRegex(@"(?i)(\b(?:for\s+'|first\s+\d+\s+with\s+escapes\)?:\s*\[))(.+)$")]
    private static partial Regex EngineDumpPattern();

    [GeneratedRegex(@"^\s*(\[\d{2}:\d{2}|\d{4}-\d{2}-\d{2}|\d{2}:\d{2}:\d{2})")]
    private static partial Regex NewEntryPattern();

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
        string result = LogSnippetPattern().Replace(line, m => m.Groups[1].Value + RedactedMarker);
        result = EngineDumpPattern().Replace(result, m => m.Groups[1].Value + RedactedMarker);
        return result;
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
            return node.ToJsonString(IndentedJson) + "\n";
        }
        catch (JsonException)
        {
            return RedactLogContent(json);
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
                    foreach (string name in new[] { "settings.json", "benchmark.json", "usage-stats.json", "usage.json" })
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
                        try
                        {
                            var logFiles = Directory.EnumerateFiles(logsDir, "*.log")
                                .Concat(Directory.EnumerateFiles(logsDir, "*.log.1"))
                                .OrderBy(p => p, StringComparer.Ordinal);
                            foreach (string logFile in logFiles)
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
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            WriteTextEntry(zip, "logs.error.txt", $"could not enumerate logs: {ex.Message}\n", entries);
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

    private static bool StartsNewEntry(string line) => NewEntryPattern().IsMatch(line);

    private static string ReadTailText(string path, int maxBytes)
    {
        if (maxBytes <= 0) return "";
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        long len = fs.Length;
        bool truncated = len > maxBytes;
        if (truncated) fs.Seek(len - maxBytes, SeekOrigin.Begin);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string content = sr.ReadToEnd();
        if (!truncated) return content;

        // Drop partial line from mid-line seek and any orphan continuation lines
        // before the first timestamped log entry so truncated multi-line utterances
        // cannot leak past RedactLogContent. If no timestamped entry appears in
        // the tail at all (or there is no newline), drop the unanchored tail.
        int firstNl = content.IndexOf('\n');
        if (firstNl < 0 || firstNl + 1 >= content.Length)
        {
            content = "";
        }
        else
        {
            content = content[(firstNl + 1)..];
            int pos = 0;
            bool foundEntry = false;
            while (pos < content.Length)
            {
                int nl = content.IndexOf('\n', pos);
                string line = nl >= 0 ? content[pos..nl] : content[pos..];
                if (StartsNewEntry(line))
                {
                    if (pos > 0) content = content[pos..];
                    foundEntry = true;
                    break;
                }
                if (nl < 0) break;
                pos = nl + 1;
            }
            if (!foundEntry) content = "";
        }
        return $"[truncated to last {maxBytes:N0} bytes]\n" + content;
    }

    private static void WriteTextEntry(ZipArchive zip, string name, string content, List<string> entries)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
        writer.Write(content);
        entries.Add(name);
    }
}
