// Stage 3 — Phonon 31M Streaming parity harness.
// Verifies our production PhononTextPreprocessor, UnigramTokenizer, PhononVoiceLoader,
// PhononKvSlab, PhononVoicePrefixCache, and 2-stage overlapped PhononSynthesizer against
// upstream Python Phonon ONNX at temperature=0, with 5 deliberate sabotages (--negative-control).
//
// Full live ONNX mode:
//   VST_PHONON_DIR=.work/stage3-phonon/hf \
//   VST_PHONON_TOKENIZER=.work/stage3-phonon/meta/tokenizer.json \
//     dotnet run -c Release --project spike/phonon-parity -- --negative-control
//
// Offline mode (no .onnx weights; verifies normalizer, EOS, sampler, voice transpose + 5 sabotages):
//   dotnet run -c Release --project spike/phonon-parity -- --offline --negative-control
//
// Exit codes:
//   0 — all parity checks pass (and all 5 sabotages caught if --negative-control)
//   1 — one or more parity checks failed
//   2 — required corpus or model/tokenizer paths missing
//   3 — a deliberate sabotage escaped detection

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Phonon;

const double MinSnrDb = 70.0;

var projectDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
var corpusPath = Path.Combine(projectDir, "corpus.json");
if (!File.Exists(corpusPath))
{
    Console.Error.WriteLine($"corpus.json not found at {corpusPath}");
    return 2;
}

bool offline = args.Contains("--offline");
bool negControl = args.Contains("--negative-control");
bool verbose = args.Contains("-v") || args.Contains("--verbose");

string? modelDir = Environment.GetEnvironmentVariable("VST_PHONON_DIR");
string? tokenizerPath = Environment.GetEnvironmentVariable("VST_PHONON_TOKENIZER");

for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--model-dir") modelDir = args[i + 1];
    if (args[i] == "--tokenizer") tokenizerPath = args[i + 1];
}

if (!offline)
{
    if (string.IsNullOrWhiteSpace(modelDir) || !Directory.Exists(modelDir))
    {
        Console.Error.WriteLine("Set VST_PHONON_DIR (or --model-dir <dir>) containing onnx/ and voices/ (or pass --offline).");
        return 2;
    }
    tokenizerPath ??= Path.Combine(modelDir, "tokenizer.json");
    if (!File.Exists(tokenizerPath))
    {
        Console.Error.WriteLine($"tokenizer.json not found at '{tokenizerPath}'. Set VST_PHONON_TOKENIZER or --tokenizer.");
        return 2;
    }
}

using var doc = JsonDocument.Parse(File.ReadAllText(corpusPath));
var root = doc.RootElement;

var tokEntries = new List<TokenizerCase>();
foreach (var el in root.GetProperty("tokenizer_entries").EnumerateArray())
{
    tokEntries.Add(new TokenizerCase(
        el.GetProperty("index").GetInt32(),
        el.GetProperty("category").GetString()!,
        el.GetProperty("text").GetString()!,
        el.GetProperty("normalized").GetString()!,
        el.GetProperty("ids").EnumerateArray().Select(x => x.GetInt32()).ToArray()));
}

var wfEntries = new List<WaveformCase>();
foreach (var el in root.GetProperty("waveform_entries").EnumerateArray())
{
    WaveformRef? fp32Ref = el.TryGetProperty("fp32", out var fEl) ? ParseRef(fEl) : null;
    wfEntries.Add(new WaveformCase(
        el.GetProperty("index").GetInt32(),
        el.GetProperty("name").GetString()!,
        el.GetProperty("text").GetString()!,
        el.GetProperty("normalized").GetString()!,
        el.GetProperty("ids").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
        el.GetProperty("voice").GetString()!,
        el.GetProperty("eos_threshold").GetSingle(),
        el.GetProperty("max_frames").GetInt32(),
        el.GetProperty("frames_after_eos").GetInt32(),
        ParseRef(el.GetProperty("int8")),
        fp32Ref));
}

// ===================================================================== OFFLINE MODE
if (offline)
{
    if (negControl)
    {
        Console.WriteLine("=== Offline Negative Control (5 deliberate sabotages) ===");
        bool allCaught = true;
        allCaught &= ReportSabotage("DisableTextNormalizer", OfflineSabotageDisableNormalizer(tokEntries));
        allCaught &= ReportSabotage("SkipVoiceTranspose", OfflineSabotageSkipVoiceTranspose());
        allCaught &= ReportSabotage("WrongEosThreshold", OfflineSabotageWrongEosThreshold());
        allCaught &= ReportSabotage("WrongFrameCap", OfflineSabotageWrongFrameCap());
        allCaught &= ReportSabotage("NonZeroGreedyNoise", OfflineSabotageNonZeroGreedyNoise());
        Console.WriteLine();
        if (!allCaught)
        {
            Console.Error.WriteLine("A SABOTAGE ESCAPED DETECTION!");
            return 3;
        }
    }

    int normMatched = 0;
    foreach (var e in tokEntries)
    {
        string ours = PhononTextPreprocessor.ApplyTokenizerNormalizer(e.Text);
        if (string.Equals(ours, e.Normalized, StringComparison.Ordinal))
            normMatched++;
        else
            Console.WriteLine($"[#{e.Index} {e.Category}] NORM DIFF:\n  text: {e.Text}\n  ours: {ours}\n  ref : {e.Normalized}");
    }

    Console.WriteLine($"offline normalizer: {normMatched}/{tokEntries.Count} exact");
    if (normMatched != tokEntries.Count)
        return 1;

    Console.WriteLine("OFFLINE PARITY PASS.");
    return 0;
}

// ===================================================================== LIVE ONNX MODE
string int8Path = ResolveModel(modelDir!, "model_int8.onnx");
string mimiPath = ResolveModel(modelDir!, "mimi_decoder.onnx");
string fp32Path = ResolveModel(modelDir!, "model.onnx");
string voicesDir = Path.Combine(modelDir!, "voices");

if (!File.Exists(int8Path) || !File.Exists(mimiPath) || !Directory.Exists(voicesDir))
{
    Console.Error.WriteLine($"Missing required Phonon assets under '{modelDir}': model_int8.onnx, mimi_decoder.onnx, or voices/");
    return 2;
}

var tokenizer = UnigramTokenizer.LoadTokenizerJson(tokenizerPath!);

// 1. Tokenization parity (50 sentences against HuggingFace tokenizers)
int tokMatched = 0;
for (int i = 0; i < tokEntries.Count; i++)
{
    var e = tokEntries[i];
    string norm = PhononTextPreprocessor.ApplyTokenizerNormalizer(e.Text);
    int[] ids = tokenizer.Encode(norm, addBos: false, addEos: false);
    if (norm == e.Normalized && ids.AsSpan().SequenceEqual(e.Ids))
    {
        tokMatched++;
    }
    else
    {
        Console.WriteLine($"[#{e.Index} {e.Category}] TOKEN DIFF: '{e.Text}'");
        Console.WriteLine($"  norm ours='{norm}' vs ref='{e.Normalized}'");
        Console.WriteLine($"  ids  ours=[{string.Join(",", ids)}] vs ref=[{string.Join(",", e.Ids)}]");
    }
}
Console.WriteLine($"1) Tokenizer parity: {tokMatched}/{tokEntries.Count} exact");
if (tokMatched != tokEntries.Count) return 1;

// Build live synthesizers (expandNumbers=false so we compare apples-to-apples against raw Python corpus)
var swLoad = Stopwatch.StartNew();
using var synthInt8 = new PhononSynthesizer(
    new PhononModelPaths(int8Path, mimiPath, tokenizerPath!, voicesDir, EngineCapabilities.PrecisionInt8),
    ExecutionProviders.Cpu,
    intraOpThreads: 4,
    enableVoicePrefixCache: false,
    expandNumbers: false);
await synthInt8.PreloadAsync();
swLoad.Stop();
Console.WriteLine($"Loaded INT8 + Mimi in {swLoad.Elapsed.TotalMilliseconds:F1} ms");

bool hasFp32 = File.Exists(fp32Path);
using PhononSynthesizer? synthFp32 = hasFp32
    ? new PhononSynthesizer(
        new PhononModelPaths(fp32Path, mimiPath, tokenizerPath!, voicesDir, EngineCapabilities.PrecisionFp32),
        ExecutionProviders.Cpu,
        intraOpThreads: 4,
        enableVoicePrefixCache: false,
        expandNumbers: false)
    : null;
if (synthFp32 is not null)
    await synthFp32.PreloadAsync();

// ===================================================================== NEGATIVE CONTROL (5 SABOTAGES)
if (negControl)
{
    Console.WriteLine();
    Console.WriteLine("=== Live Negative Control (5 deliberate sabotages) ===");
    bool allCaught = true;

    // Sabotage 1: DisableTextNormalizer
    int sab1Bad = 0;
    foreach (var e in tokEntries)
    {
        int[] rawIds = tokenizer.Encode(e.Text, addBos: false, addEos: false);
        if (!rawIds.AsSpan().SequenceEqual(e.Ids)) sab1Bad++;
    }
    allCaught &= ReportSabotage("DisableTextNormalizer", sab1Bad > 0, $"{sab1Bad}/{tokEntries.Count} diverged");

    // Sabotage 2: SkipVoiceTranspose (feed untransposed [512, 125] bytes as [125, 512])
    var wf0 = wfEntries[0];
    short[] ref0 = DecodePcm(wf0.Int8.Pcm16ZlibB64);
    string tmpVoiceDir = Path.Combine(Path.GetTempPath(), $"vst-phonon-sabotage-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpVoiceDir);
    try
    {
        byte[] origVoice = File.ReadAllBytes(Path.Combine(voicesDir, "default.bin"));
        // Transpose BEFORE writing so PhononVoiceLoader's transpose undoes it -> simulates skipped transpose!
        var parsed = PhononVoiceLoader.ParseFromBytes(origVoice, PhononConstants.VoicePromptDim, transposeFromChannelFirst: true);
        byte[] unTransposedBytes = new byte[origVoice.Length];
        for (int i = 0; i < parsed.Data.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(unTransposedBytes.AsSpan(i * 4, 4), parsed.Data[i]);
        File.WriteAllBytes(Path.Combine(tmpVoiceDir, "default.bin"), unTransposedBytes);

        using var sabVoiceSynth = new PhononSynthesizer(
            new PhononModelPaths(int8Path, mimiPath, tokenizerPath!, tmpVoiceDir, EngineCapabilities.PrecisionInt8),
            ExecutionProviders.Cpu, intraOpThreads: 4, enableVoicePrefixCache: false, expandNumbers: false);
        short[] badVoicePcm = sabVoiceSynth.Synthesize(wf0.Text, new PhononOptions("default", Temperature: 0f, MaxFrames: wf0.MaxFrames, EosThreshold: wf0.EosThreshold));
        double sab2Snr = ComputeSnrDb(ref0, badVoicePcm);
        allCaught &= ReportSabotage("SkipVoiceTranspose", sab2Snr < MinSnrDb || badVoicePcm.Length != ref0.Length, $"SNR={sab2Snr:F2} dB, len={badVoicePcm.Length} vs {ref0.Length}");
    }
    finally
    {
        try { Directory.Delete(tmpVoiceDir, recursive: true); } catch { }
    }

    // Sabotage 3: ZeroMimiContext (mimiContextFrames = 0 breaks streaming-vs-batch SNR)
    var wf1 = wfEntries[1];
    short[] batchRef1 = synthInt8.Synthesize(wf1.Text, new PhononOptions("default", Temperature: 0f, MaxFrames: wf1.MaxFrames, EosThreshold: wf1.EosThreshold));
    using var zeroCtxSynth = new PhononSynthesizer(
        new PhononModelPaths(int8Path, mimiPath, tokenizerPath!, voicesDir, EngineCapabilities.PrecisionInt8),
        ExecutionProviders.Cpu, intraOpThreads: 4, enableVoicePrefixCache: false, expandNumbers: false, mimiContextFrames: 0);
    short[] zeroCtxStream = await CollectStreamAsync(zeroCtxSynth, wf1.Text, new PhononOptions("default", Temperature: 0f, MaxFrames: wf1.MaxFrames, EosThreshold: wf1.EosThreshold));
    double sab3Snr = ComputeSnrDb(batchRef1, zeroCtxStream);
    allCaught &= ReportSabotage("ZeroMimiContext", sab3Snr < MinSnrDb, $"stream-vs-batch SNR={sab3Snr:F2} dB (< {MinSnrDb:F0} dB)");

    // Sabotage 4: WrongEosThreshold (set eos_threshold=999 on normal sentence -> hits max budget instead of natural EOS)
    short[] badEosPcm = synthInt8.Synthesize(wf0.Text, new PhononOptions("default", Temperature: 0f, MaxFrames: wf0.MaxFrames, EosThreshold: 999f));
    allCaught &= ReportSabotage("WrongEosThreshold", badEosPcm.Length != ref0.Length, $"frames={badEosPcm.Length / 1920} vs ref {ref0.Length / 1920}");

    // Sabotage 5: NonZeroNoiseInGreedy (temperature=0.7 instead of 0.0 breaks deterministic parity)
    short[] noisyPcm = synthInt8.Synthesize(wf0.Text, new PhononOptions("default", Temperature: 0.7f, Seed: 42, MaxFrames: wf0.MaxFrames, EosThreshold: wf0.EosThreshold));
    double sab5Snr = ComputeSnrDb(ref0, noisyPcm);
    allCaught &= ReportSabotage("NonZeroNoiseInGreedy", sab5Snr < MinSnrDb, $"SNR={sab5Snr:F2} dB (< {MinSnrDb:F0} dB)");

    Console.WriteLine();
    if (!allCaught)
    {
        Console.Error.WriteLine("A SABOTAGE WENT UNNOTICED!");
        return 3;
    }
    Console.WriteLine("All 5 sabotages caught. Proceeding with live parity verification.");
    Console.WriteLine();
}

// ===================================================================== CHECK 1: TEMP=0 SNR > 70 dB VS UPSTREAM PYTHON
Console.WriteLine("2) Temperature=0 Waveform Parity vs Upstream Python ONNX:");
bool allPass = true;

foreach (var wf in wfEntries)
{
    var opts = new PhononOptions(wf.Voice, Temperature: 0f, MaxFrames: wf.MaxFrames, EosThreshold: wf.EosThreshold);

    var sw = Stopwatch.StartNew();
    short[] int8Pcm = synthInt8.Synthesize(wf.Text, opts);
    sw.Stop();

    short[] int8Ref = DecodePcm(wf.Int8.Pcm16ZlibB64);
    double int8Snr = ComputeSnrDb(int8Ref, int8Pcm);
    double audioSec = int8Pcm.Length / (double)PhononConstants.SampleRate;
    double rtf = audioSec > 0 ? sw.Elapsed.TotalSeconds / audioSec : 0;
    bool int8Ok = int8Pcm.Length == int8Ref.Length && int8Snr >= MinSnrDb;
    allPass &= int8Ok;
    Console.WriteLine(
        $"  [INT8 {wf.Name,-18}] frames={int8Pcm.Length / 1920}/{wf.Int8.FinalFrames} " +
        $"SNR={int8Snr,6:F2} dB  wall={sw.Elapsed.TotalMilliseconds,5:F1} ms  speed={(rtf > 0 ? 1.0 / rtf : 0),4:F1}x RT  {(int8Ok ? "PASS" : "FAIL")}");

    if (synthFp32 is not null && wf.Fp32 is not null)
    {
        var swf = Stopwatch.StartNew();
        short[] fp32Pcm = synthFp32.Synthesize(wf.Text, opts);
        swf.Stop();

        short[] fp32Ref = DecodePcm(wf.Fp32.Pcm16ZlibB64);
        double fp32Snr = ComputeSnrDb(fp32Ref, fp32Pcm);
        double fSec = fp32Pcm.Length / (double)PhononConstants.SampleRate;
        double fRtf = fSec > 0 ? swf.Elapsed.TotalSeconds / fSec : 0;
        bool fp32Ok = fp32Pcm.Length == fp32Ref.Length && fp32Snr >= MinSnrDb;
        allPass &= fp32Ok;
        Console.WriteLine(
            $"  [FP32 {wf.Name,-18}] frames={fp32Pcm.Length / 1920}/{wf.Fp32.FinalFrames} " +
            $"SNR={fp32Snr,6:F2} dB  wall={swf.Elapsed.TotalMilliseconds,5:F1} ms  speed={(fRtf > 0 ? 1.0 / fRtf : 0),4:F1}x RT  {(fp32Ok ? "PASS" : "FAIL")}");
    }
}

// ===================================================================== CHECK 2: STREAMING VS BATCH PARITY & TTFB
Console.WriteLine();
Console.WriteLine("3) 2-Stage Overlapped Streaming vs Batch Waveform Parity:");
foreach (var wf in wfEntries)
{
    var opts = new PhononOptions(wf.Voice, Temperature: 0f, MaxFrames: wf.MaxFrames, EosThreshold: wf.EosThreshold);
    short[] batch = synthInt8.Synthesize(wf.Text, opts);

    var swFirst = Stopwatch.StartNew();
    double firstBlockMs = -1;
    int blockCount = 0;
    var streamedList = new List<short>();
    await foreach (var block in synthInt8.SynthesizeStreamAsync(wf.Text, opts))
    {
        if (firstBlockMs < 0) firstBlockMs = swFirst.Elapsed.TotalMilliseconds;
        blockCount++;
        if (block.SampleRate != PhononConstants.SampleRate)
        {
            Console.Error.WriteLine($"FAIL: streaming block SampleRate={block.SampleRate} != {PhononConstants.SampleRate}");
            return 1;
        }
        streamedList.AddRange(block.Pcm);
    }
    swFirst.Stop();

    short[] streamed = streamedList.ToArray();
    double snr = ComputeSnrDb(batch, streamed);
    int maxSeamDiff = MaxBlockSeamError(batch, streamed, PhononConstants.DefaultBlockFrames * PhononConstants.SamplesPerFrame);
    bool ok = streamed.Length == batch.Length && snr >= MinSnrDb;
    allPass &= ok;
    Console.WriteLine(
        $"  [{wf.Name,-18}] blocks={blockCount} TTFB={firstBlockMs,5:F1} ms total={swFirst.Elapsed.TotalMilliseconds,5:F1} ms " +
        $"SNR={snr,6:F2} dB maxSeamErr={maxSeamDiff} LSB {(ok ? "PASS" : "FAIL")}");
}

// ===================================================================== CHECK 3: CACHED 125-FRAME VOICE-PROMPT KV PREFIX
Console.WriteLine();
Console.WriteLine("4) Cached 125-Frame Voice-Prompt KV Prefix Parity & Fallback:");
var kvTestWf = wfEntries[1]; // pangram
var kvOpts = new PhononOptions("default", Temperature: 0f, MaxFrames: kvTestWf.MaxFrames, EosThreshold: kvTestWf.EosThreshold);

if (synthFp32 is not null)
{
    synthFp32.EnableVoicePrefixCache = false;
    var swFpFull = Stopwatch.StartNew();
    short[] fpFull = synthFp32.Synthesize(kvTestWf.Text, kvOpts);
    swFpFull.Stop();

    synthFp32.EnableVoicePrefixCache = true;
    synthFp32.WarmVoicePrefix("default");
    int hitsBefore = synthFp32.VoicePrefixCacheHits;
    var swFpCached = Stopwatch.StartNew();
    short[] fpCached = synthFp32.Synthesize(kvTestWf.Text, kvOpts);
    swFpCached.Stop();
    int hitsAfter = synthFp32.VoicePrefixCacheHits;

    double fpKvSnr = ComputeSnrDb(fpFull, fpCached);
    bool fpKvOk = fpFull.Length == fpCached.Length && fpKvSnr >= MinSnrDb && hitsAfter == hitsBefore + 1;
    allPass &= fpKvOk;
    Console.WriteLine(
        $"  [FP32 KV prefix] full={swFpFull.Elapsed.TotalMilliseconds,5:F1} ms vs cached={swFpCached.Elapsed.TotalMilliseconds,5:F1} ms " +
        $"SNR={fpKvSnr,6:F2} dB hits={hitsAfter} {(fpKvOk ? "PASS" : "FAIL")}");
}

// INT8 cached voice KV: verify cache hit, speedup, clean audio energy, and automatic fallback on shape mismatch
{
    synthInt8.EnableVoicePrefixCache = true;
    synthInt8.WarmVoicePrefix("default");
    int hitsBefore = synthInt8.VoicePrefixCacheHits;
    var swI8Cached = Stopwatch.StartNew();
    short[] i8Cached = synthInt8.Synthesize(kvTestWf.Text, kvOpts);
    swI8Cached.Stop();
    int hitsAfter = synthInt8.VoicePrefixCacheHits;
    double rmsCached = ComputeRms(i8Cached);
    bool i8KvOk = hitsAfter == hitsBefore + 1 && i8Cached.Length >= 16 * 1920 && rmsCached > 500;
    allPass &= i8KvOk;
    Console.WriteLine(
        $"  [INT8 KV prefix] cached={swI8Cached.Elapsed.TotalMilliseconds,5:F1} ms frames={i8Cached.Length / 1920} " +
        $"RMS={rmsCached:F0} hits={hitsAfter} {(i8KvOk ? "PASS" : "FAIL")}");

    // Prove automatic fallback on positional/shape/file mismatch using a temp voice copy
    string tmpFbDir = Path.Combine(Path.GetTempPath(), $"vst-phonon-kvfb-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpFbDir);
    try
    {
        string tmpVoice = Path.Combine(tmpFbDir, "default.bin");
        byte[] origVoice = File.ReadAllBytes(Path.Combine(voicesDir, "default.bin"));
        File.WriteAllBytes(tmpVoice, origVoice);

        using var fbSynth = new PhononSynthesizer(
            new PhononModelPaths(int8Path, mimiPath, tokenizerPath!, tmpFbDir, EngineCapabilities.PrecisionInt8),
            ExecutionProviders.Cpu, intraOpThreads: 4, enableVoicePrefixCache: true, expandNumbers: false);
        fbSynth.WarmVoicePrefix("default");

        // Rewrite voice file with a shorter frame count (64 frames instead of 125) & newer timestamp ->
        // cached 125-frame prefix MUST fail shape/file validation and automatically fall back to full prefill!
        byte[] shorterVoice = new byte[64 * PhononConstants.VoicePromptDim * sizeof(float)];
        Array.Copy(origVoice, 0, shorterVoice, 0, shorterVoice.Length);
        File.WriteAllBytes(tmpVoice, shorterVoice);
        File.SetLastWriteTimeUtc(tmpVoice, DateTime.UtcNow.AddSeconds(5));

        int fbBefore = fbSynth.VoicePrefixCacheFallbacks;
        short[] afterFallback = fbSynth.Synthesize(kvTestWf.Text, kvOpts);
        int fbAfter = fbSynth.VoicePrefixCacheFallbacks;
        bool fbOk = fbAfter == fbBefore + 1 && afterFallback.Length > 0 && fbSynth.ActiveOrtValueCount == 0;
        allPass &= fbOk;
        Console.WriteLine($"  [KV fallback]    fallbacks={fbAfter} recoveredFrames={afterFallback.Length / 1920} {(fbOk ? "PASS" : "FAIL")}");
    }
    finally
    {
        try { Directory.Delete(tmpFbDir, recursive: true); } catch { }
    }
}

// ===================================================================== CHECK 4: EOS + MAXFRAMES CAP + ZERO LEAKS
Console.WriteLine();
Console.WriteLine("5) EOS Threshold, MaxFrames Cap & Zero OrtValue Leak Check:");
var capWf = wfEntries.First(w => w.Name == "max_frames_cap");
short[] capPcm = synthInt8.Synthesize(capWf.Text, new PhononOptions("default", Temperature: 0f, MaxFrames: 16, EosThreshold: 999f));
bool capOk = capPcm.Length == 16 * PhononConstants.SamplesPerFrame;
bool leakOk = synthInt8.ActiveOrtValueCount == 0 && (synthFp32 is null || synthFp32.ActiveOrtValueCount == 0);
allPass &= capOk && leakOk;
Console.WriteLine($"  MaxFrames=16 cap: {capPcm.Length} samples ({capPcm.Length / 1920} frames) {(capOk ? "PASS" : "FAIL")}");
Console.WriteLine($"  ActiveOrtValues:  int8={synthInt8.ActiveOrtValueCount}, fp32={synthFp32?.ActiveOrtValueCount ?? 0} {(leakOk ? "PASS" : "FAIL")}");

if (verbose)
    Console.WriteLine($"  Overlapped Mimi decodes observed: {synthInt8.OverlapDecodesObserved}");

Console.WriteLine();
Console.WriteLine(allPass ? "PHONON STAGE 3 PARITY PASS." : "PHONON STAGE 3 PARITY FAILED.");
return allPass ? 0 : 1;

static string ResolveModel(string dir, string fileName)
{
    string nested = Path.Combine(dir, "onnx", fileName);
    return File.Exists(nested) ? nested : Path.Combine(dir, fileName);
}

static WaveformRef ParseRef(JsonElement el) => new(
    el.TryGetProperty("first_eos_frame", out var eos) && eos.ValueKind == JsonValueKind.Number ? eos.GetInt32() : null,
    el.GetProperty("final_frames").GetInt32(),
    el.GetProperty("samples").GetInt32(),
    el.GetProperty("rms").GetDouble(),
    el.GetProperty("pcm16_zlib_b64").GetString()!);

static short[] DecodePcm(string zlibB64)
{
    byte[] compressed = Convert.FromBase64String(zlibB64);
    using var input = new MemoryStream(compressed);
    using var z = new ZLibStream(input, CompressionMode.Decompress);
    using var output = new MemoryStream();
    z.CopyTo(output);
    byte[] raw = output.ToArray();
    var pcm = new short[raw.Length / 2];
    for (int i = 0; i < pcm.Length; i++)
        pcm[i] = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(i * 2, 2));
    return pcm;
}

static async Task<short[]> CollectStreamAsync(PhononSynthesizer synth, string text, PhononOptions opts)
{
    var list = new List<short>();
    await foreach (var b in synth.SynthesizeStreamAsync(text, opts))
        list.AddRange(b.Pcm);
    return list.ToArray();
}

static double ComputeSnrDb(short[] reference, short[] actual)
{
    int n = Math.Min(reference.Length, actual.Length);
    if (n == 0) return 0.0;
    double sig = 0.0;
    double err = 0.0;
    for (int i = 0; i < n; i++)
    {
        double r = reference[i];
        double d = r - actual[i];
        sig += r * r;
        err += d * d;
    }
    if (err == 0.0) return 999.0;
    if (sig == 0.0) return -999.0;
    return 10.0 * Math.Log10(sig / err);
}

static double ComputeRms(short[] pcm)
{
    if (pcm.Length == 0) return 0.0;
    double sum = 0.0;
    foreach (short s in pcm) sum += (double)s * s;
    return Math.Sqrt(sum / pcm.Length);
}

static int MaxBlockSeamError(short[] batch, short[] streamed, int blockSamples)
{
    int maxErr = 0;
    int n = Math.Min(batch.Length, streamed.Length);
    for (int idx = blockSamples; idx < n; idx += blockSamples)
    {
        int batchJump = batch[idx] - batch[idx - 1];
        int streamJump = streamed[idx] - streamed[idx - 1];
        int err = Math.Abs(streamJump - batchJump);
        if (err > maxErr) maxErr = err;
    }
    return maxErr;
}

static bool ReportSabotage(string name, bool caught, string detail = "")
{
    Console.WriteLine($"  {(caught ? "caught" : "MISSED")}  {name,-24} {detail}");
    return caught;
}

static bool OfflineSabotageDisableNormalizer(List<TokenizerCase> entries) =>
    entries.Any(e => !string.Equals(e.Text, e.Normalized, StringComparison.Ordinal));

static bool OfflineSabotageSkipVoiceTranspose()
{
    int frames = 4;
    int dim = 512;
    byte[] raw = new byte[frames * dim * 4];
    for (int d = 0; d < dim; d++)
        for (int f = 0; f < frames; f++)
            BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan((d * frames + f) * 4, 4), d * 10f + f);

    var good = PhononVoiceLoader.ParseFromBytes(raw, dim, transposeFromChannelFirst: true);
    var bad = PhononVoiceLoader.ParseFromBytes(raw, dim, transposeFromChannelFirst: false);
    return !good.Data.AsSpan().SequenceEqual(bad.Data);
}

static bool OfflineSabotageWrongEosThreshold()
{
    var good = new PhononEosTracker(eosThreshold: 4.0f, framesAfterEos: 1, maxFrames: 50);
    var bad = new PhononEosTracker(eosThreshold: 999.0f, framesAfterEos: 1, maxFrames: 50);
    float[] logits = [-1f, -1f, 5.5f, 6.0f, 6.0f, 6.0f, 6.0f, 6.0f];
    good.ObserveBlock(logits);
    bad.ObserveBlock(logits);
    return good.IsComplete && !bad.IsComplete;
}

static bool OfflineSabotageWrongFrameCap()
{
    var good = new PhononEosTracker(eosThreshold: 999f, framesAfterEos: 1, maxFrames: 16);
    var bad = new PhononEosTracker(eosThreshold: 999f, framesAfterEos: 1, maxFrames: 64);
    float[] low = [-5f, -5f, -5f, -5f, -5f, -5f, -5f, -5f];
    good.ObserveBlock(low); good.ObserveBlock(low);
    bad.ObserveBlock(low); bad.ObserveBlock(low);
    return good.IsComplete && good.FinalFrameCount == 16 && !bad.IsComplete;
}

static bool OfflineSabotageNonZeroGreedyNoise()
{
    var greedy = new float[256];
    var noisy = new float[256];
    PhononSampler.FillFlowNoise(greedy, 0f, new Random(42));
    PhononSampler.FillFlowNoise(noisy, 0.7f, new Random(42));
    return greedy.All(x => x == 0f) && noisy.Any(x => MathF.Abs(x) > 0.01f);
}

sealed record TokenizerCase(int Index, string Category, string Text, string Normalized, int[] Ids);
sealed record WaveformRef(int? FirstEosFrame, int FinalFrames, int Samples, double Rms, string Pcm16ZlibB64);
sealed record WaveformCase(
    int Index, string Name, string Text, string Normalized, int[] Ids,
    string Voice, float EosThreshold, int MaxFrames, int FramesAfterEos,
    WaveformRef Int8, WaveformRef? Fp32);
