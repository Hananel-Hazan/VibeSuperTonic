using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VibeSuperTonic.Launcher.Host;

internal sealed record PersistentRenderRequest
{
    [JsonPropertyName("cmd")]
    public string Cmd { get; init; } = "";

    [JsonPropertyName("voice")]
    public string? Voice { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    [JsonPropertyName("textPath")]
    public string? TextPath { get; init; }

    [JsonPropertyName("outPath")]
    public string? OutPath { get; init; }

    [JsonPropertyName("format")]
    public string? Format { get; init; }

    [JsonPropertyName("bitrate")]
    public int? Bitrate { get; init; }

    [JsonPropertyName("controlPath")]
    public string? ControlPath { get; init; }

    [JsonPropertyName("telemetryDir")]
    public string? TelemetryDir { get; init; }

    [JsonPropertyName("runs")]
    public int? Runs { get; init; }

    [JsonPropertyName("warmups")]
    public int? Warmups { get; init; }

    [JsonPropertyName("unpaced")]
    public bool? Unpaced { get; init; }

    [JsonPropertyName("noProfile")]
    public bool? NoProfile { get; init; }

    [JsonPropertyName("overrideSettings")]
    public JsonElement? OverrideSettings { get; init; }
}

internal sealed record PersistentRenderResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("cmd")]
    public string Cmd { get; init; } = "";

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("lines")]
    public IReadOnlyList<string> Lines { get; init; } = Array.Empty<string>();
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PersistentRenderRequest))]
[JsonSerializable(typeof(PersistentRenderResponse))]
internal partial class PersistentRenderJsonContext : JsonSerializerContext { }

internal sealed class PersistentRenderHostTransportException(string message, int? exitCode = null)
    : Exception(message)
{
    public int? ExitCode { get; } = exitCode;
}

internal sealed class PersistentRenderHostSession : IDisposable
{
    private readonly Process _proc;
    private readonly object _errGate = new();
    private readonly StringBuilder _stderr = new();
    private readonly HashSet<string> _notesSeen = new(StringComparer.Ordinal);
    private volatile IProgress<string>? _activeLog;
    private bool _disposed;

    private PersistentRenderHostSession(Process proc, IProgress<string>? initialLog)
    {
        _proc = proc;
        _activeLog = initialLog;
        _proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_errGate)
            {
                RenderHostProcess.DispatchErrorLine(e.Data, _stderr, _notesSeen, _activeLog);
            }
        };
        _proc.BeginErrorReadLine();
    }

    public bool IsAlive => !_disposed && !_proc.HasExited;

    public static PersistentRenderHostSession Start(IProgress<string>? log)
    {
        RenderHostProcess.EnsureAvailable();
        var psi = new ProcessStartInfo
        {
            FileName = RenderHostProcess.ExePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("--persistent");

        var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            return new PersistentRenderHostSession(proc, log);
        }
        catch
        {
            proc.Dispose();
            throw;
        }
    }

    public void Execute(
        PersistentRenderRequest request,
        IProgress<string>? log,
        CancellationToken ct,
        IProgress<int>? progress = null,
        Action<string>? onLine = null)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(PersistentRenderHostSession));

        if (_proc.HasExited)
            throw new PersistentRenderHostTransportException(BuildExitDetail("before request"), _proc.ExitCode);

        _activeLog = log;
        lock (_errGate)
        {
            _stderr.Clear();
        }

        string lineOut = RenderHostProcess.FormatPersistentRequestLine(request);
        try
        {
            _proc.StandardInput.WriteLine(lineOut);
            _proc.StandardInput.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            int? code = TryGetExitCode();
            throw new PersistentRenderHostTransportException(
                $"{BuildExitDetail("writing request")} ({ex.Message})", code);
        }

        var readTask = Task.Run(() => _proc.StandardOutput.ReadLine());
        while (!readTask.Wait(150))
        {
            if (!ct.IsCancellationRequested) continue;
            log?.Report("Cancel requested — terminating persistent render helper.");
            try { _proc.Kill(entireProcessTree: true); } catch { }
            throw new OperationCanceledException(ct);
        }

        string? responseLine = readTask.GetAwaiter().GetResult();
        if (responseLine is null)
        {
            _proc.WaitForExit(1000);
            throw new PersistentRenderHostTransportException(
                BuildExitDetail("without a response"), TryGetExitCode());
        }

        var response = RenderHostProcess.ParsePersistentResponseLine(responseLine);
        if (response.Lines is { Count: > 0 })
        {
            foreach (string rawLine in response.Lines)
                RenderHostProcess.DispatchOutputLine(rawLine, progress, onLine, log);
        }

        if (!response.Ok)
            throw new InvalidOperationException(response.Error ?? "Persistent render helper failed.");
    }

    private int? TryGetExitCode()
    {
        try { return _proc.HasExited ? _proc.ExitCode : null; }
        catch { return null; }
    }

    private string BuildExitDetail(string when)
    {
        string detail;
        lock (_errGate) detail = _stderr.ToString().Trim();
        int? exitCode = TryGetExitCode();
        string codeText = exitCode is int c ? $" (exit {c})" : "";
        return $"Persistent render helper exited {when}{codeText}{(detail.Length > 0 ? ": " + detail : ".")}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_proc.HasExited)
            {
                try
                {
                    _proc.StandardInput.WriteLine(
                        RenderHostProcess.FormatPersistentRequestLine(new PersistentRenderRequest { Cmd = "quit" }));
                    _proc.StandardInput.Flush();
                    _proc.StandardInput.Close();
                }
                catch { }

                if (!_proc.WaitForExit(1500))
                {
                    try { _proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        catch { }
        finally
        {
            _proc.Dispose();
        }
    }
}

/// <summary>
/// The Control Panel's only sanctioned way to make the neural engine speak.
///
/// VibeSuperTonic.exe is published self-contained single-file, and activating
/// the framework-dependent COM engine inside that host access-violates inside
/// ONNX Runtime — 0xc0000005 with the managed stack ending in
/// <c>InferenceSession.RunImpl</c>. It is not a settings problem and it does not
/// depend on CPU vs DirectML. Ordinary SAPI hosts (Balabolka, NVDA, Lingoes) are
/// framework-dependent processes and synthesize fine, so every path in here that
/// needs audio delegates to <c>render\VibeSuperTonic.RenderHost.exe</c>, which
/// deliberately mirrors that host shape.
///
/// The Export tab has done this since 0.2.x. Tune's "Test voice" and the
/// Benchmark tab did not, and both took the whole Control Panel down the moment
/// the engine reached inference — with the extra sting that the crash skipped
/// their settings-restore <c>finally</c>, leaving the user's global quality
/// pinned to whatever the dead run had applied. If you add a fourth caller,
/// route it through here rather than calling
/// <c>Activator.CreateInstance("SAPI.SpVoice")</c> in-process.
/// </summary>
internal static partial class RenderHostProcess
{
    public static string ExePath =>
        Path.Combine(AppContext.BaseDirectory, "render", "VibeSuperTonic.RenderHost.exe");

    public static void EnsureAvailable()
    {
        if (!File.Exists(ExePath))
            throw new FileNotFoundException(
                $"Render helper not found at {ExePath}. Re-extract the release ZIP — the 'render' folder ships next to VibeSuperTonic.exe.");
    }

    internal static PersistentRenderHostSession StartPersistent(IProgress<string>? log) =>
        PersistentRenderHostSession.Start(log);

    internal static string FormatPersistentRequestLine(PersistentRenderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.Serialize(request, PersistentRenderJsonContext.Default.PersistentRenderRequest);
    }

    internal static PersistentRenderResponse ParsePersistentResponseLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            throw new InvalidDataException("Empty persistent render helper response.");
        var parsed = JsonSerializer.Deserialize(line, PersistentRenderJsonContext.Default.PersistentRenderResponse);
        return parsed ?? throw new InvalidDataException("Persistent render helper returned null JSON response.");
    }

    /// <summary>
    /// Text goes to the helper via a UTF-8 temp file: chapters and whole books
    /// blow past command-line length limits, and the round trip through a
    /// console argument mangles Unicode and newlines.
    /// </summary>
    public static string WriteTextFile(string text)
    {
        string path = Path.Combine(Path.GetTempPath(), $"vst_rendertext_{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    /// <summary>Speaks to the default audio device (Tune tab's "Test voice").</summary>
    public static void Speak(string voiceId, string text, IProgress<string>? log, CancellationToken ct)
        => RunWithText(new[] { "--mode", "speak", "--voice", voiceId }, text, log, ct);

    /// <summary>
    /// Runs the helper with <paramref name="text"/> written to a temp file that is
    /// deleted afterwards. <paramref name="args"/> must NOT contain <c>--text</c>.
    /// </summary>
    public static void RunWithText(
        IReadOnlyList<string> args,
        string text,
        IProgress<string>? log,
        CancellationToken ct,
        IProgress<int>? progress = null,
        Action<string>? onLine = null)
        => RunWithText(args, text, log, ct, progress, onLine, envOverrides: null);

    internal static void RunWithText(
        IReadOnlyList<string> args,
        string text,
        IProgress<string>? log,
        CancellationToken ct,
        IProgress<int>? progress,
        Action<string>? onLine,
        IReadOnlyDictionary<string, string?>? envOverrides)
    {
        string textFile = WriteTextFile(text);
        try
        {
            var full = new List<string>(args) { "--text", textFile };
            Run(full, log, ct, progress, onLine, envOverrides);
        }
        finally { try { File.Delete(textFile); } catch { } }
    }

    /// <summary>
    /// Spawns the helper, streams its stdout into <paramref name="log"/> (parsing
    /// "PROGRESS n" lines into <paramref name="progress"/> and handing every line
    /// to <paramref name="onLine"/>), honors <paramref name="ct"/> by killing the
    /// child, and throws on a non-zero exit with stderr as the detail.
    /// </summary>
    public static void Run(
        IReadOnlyList<string> args,
        IProgress<string>? log,
        CancellationToken ct,
        IProgress<int>? progress = null,
        Action<string>? onLine = null)
        => Run(args, log, ct, progress, onLine, envOverrides: null);

    internal static void Run(
        IReadOnlyList<string> args,
        IProgress<string>? log,
        CancellationToken ct,
        IProgress<int>? progress,
        Action<string>? onLine,
        IReadOnlyDictionary<string, string?>? envOverrides)
    {
        EnsureAvailable();

        var psi = new ProcessStartInfo
        {
            FileName = ExePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            // Without these the child's UTF-8 output is decoded with the console
            // code page, which silently eats every non-ASCII character — "…" and
            // "→" vanished from the helper's own progress lines, so the log pane
            // read "opening file stream  C:\…" as if a path were missing.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (envOverrides is not null)
        {
            foreach (var kv in envOverrides)
            {
                if (kv.Value is null) psi.Environment.Remove(kv.Key);
                else psi.Environment[kv.Key] = kv.Value;
            }
        }

        using var proc = new Process { StartInfo = psi };
        var stderr = new StringBuilder();
        var notesSeen = new HashSet<string>(StringComparer.Ordinal);

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            DispatchOutputLine(e.Data, progress, onLine, log);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            DispatchErrorLine(e.Data, stderr, notesSeen, log);
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        while (!proc.WaitForExit(150))
        {
            if (!ct.IsCancellationRequested) continue;
            log?.Report("Cancel requested — terminating render helper.");
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new OperationCanceledException(ct);
        }
        proc.WaitForExit(); // flush async readers

        if (proc.ExitCode != 0)
        {
            string detail = stderr.ToString().Trim();
            throw new InvalidOperationException(
                $"Render helper failed (exit {proc.ExitCode}){(detail.Length > 0 ? ": " + detail : ".")}");
        }
    }

    internal static void DispatchOutputLine(
        string rawLine,
        IProgress<int>? progress,
        Action<string>? onLine,
        IProgress<string>? log)
    {
        string line = Clean(rawLine);
        if (line.Length == 0) return;
        if (line.StartsWith("PROGRESS ", StringComparison.Ordinal)
            && int.TryParse(line.AsSpan(9), out int pct))
        {
            progress?.Report(pct);
            return;
        }
        onLine?.Invoke(line);
        log?.Report(line);
    }

    internal static void DispatchErrorLine(
        string rawLine,
        StringBuilder stderr,
        HashSet<string> notesSeen,
        IProgress<string>? log)
    {
        string line = Clean(rawLine);
        if (line.Length == 0) return;

        // ONNX Runtime writes its startup diagnostics to stderr, and most are
        // warnings about operator placement that fire on every session build —
        // eight lines per run, unchanged, harmless. Prefixing those with
        // "render error" is how a benchmark that completed perfectly came to
        // look like a failure. Severity comes from ORT's own tag; only E is an
        // error, and only real errors are kept for the exit-code message so a
        // genuine failure isn't buried under boilerplate.
        var severity = OrtDiagnostic().Match(line);
        if (severity.Success && severity.Groups[1].Value != "E")
        {
            string note = Undated(line);
            if (notesSeen.Add(note)) log?.Report("engine note: " + note);
            return;
        }

        stderr.AppendLine(line);
        log?.Report("render error: " + line);
    }

    /// <summary>
    /// ONNX Runtime colours its console output. The escape sequences survive the
    /// pipe and render as literal "[0;93m" rubbish in a WinForms text box.
    ///
    /// Anchored on the ESC byte rather than on "[": a bare-bracket pattern also
    /// matches the "[W" opening ORT's severity tag, which would strip the very
    /// marker <see cref="OrtDiagnostic"/> reads to tell a warning from an error.
    /// </summary>
    [GeneratedRegex("\u001b\\[[0-9;?]*[A-Za-z]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscape();

    /// <summary>Matches ORT's own severity tag, e.g. "[W:onnxruntime:, session_state.cc:1280 …]".</summary>
    [GeneratedRegex(@"\[([WEIV]):onnxruntime", RegexOptions.CultureInvariant)]
    private static partial Regex OrtDiagnostic();

    private static string Clean(string line) => AnsiEscape().Replace(line, string.Empty).TrimEnd();

    /// <summary>
    /// Drops the leading timestamp so repeats of the same ORT warning collapse to
    /// one line instead of eight.
    /// </summary>
    private static string Undated(string line)
    {
        int bracket = line.IndexOf('[');
        return bracket > 0 ? line[bracket..] : line;
    }
}
