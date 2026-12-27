// Stage 1 — Phonikud parity harness. Diffs our pure-C# PhonikudPhonemizer +
// PhonikudG2p + PiperPhonemes.ToIds against upstream Python phonikud +
// phonikud-onnx across 200 unpointed Hebrew sentences, with 5 deliberate
// sabotages (--negative-control) that must all be caught before believing a pass.
//
// Full ONNX mode (verifies WordPieceTokenizer + ONNX diacritizer + G2P + IDs):
//   VST_PHONIKUD_MODEL=.../phonikud-1.0.int8.onnx \
//   VST_PHONIKUD_TOKENIZER=.../tokenizer.json \
//     dotnet run --project spike/phonikud-parity -- --negative-control
//
// Offline G2P mode (verifies G2P + IDs + 5 sabotages with zero .onnx weights):
//   dotnet run --project spike/phonikud-parity -- --g2p-only --negative-control
//
// Optional live end-to-end Piper synthesis + calibration check:
//   ... --verify-synth .../he_IL-shaul-phonikud.onnx
//
// Exit codes:
//   0 — 100% phoneme-ID parity (and all sabotages caught if --negative-control)
//   1 — one or more sentences diverged (or live synth/calibration failed)
//   2 — required model/tokenizer paths missing
//   3 — a deliberate sabotage escaped detection

using System.Diagnostics;
using System.Text.Json;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Onnx.Ort;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Piper;

var projectDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
var corpusPath = Path.Combine(projectDir, "corpus.json");
if (!File.Exists(corpusPath))
{
    Console.Error.WriteLine($"corpus.json not found at {corpusPath}");
    return 2;
}

bool g2pOnly = args.Contains("--g2p-only");
bool negControl = args.Contains("--negative-control");
bool verbose = args.Contains("-v") || args.Contains("--verbose");

string? verifySynthPath = null;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--verify-synth")
        verifySynthPath = args[i + 1];
}

string? modelPath = Environment.GetEnvironmentVariable("VST_PHONIKUD_MODEL");
string? tokenizerPath = Environment.GetEnvironmentVariable("VST_PHONIKUD_TOKENIZER");

if (!g2pOnly && (string.IsNullOrWhiteSpace(modelPath) || string.IsNullOrWhiteSpace(tokenizerPath)))
{
    Console.Error.WriteLine("""
        Set VST_PHONIKUD_MODEL and VST_PHONIKUD_TOKENIZER (or pass --g2p-only for offline G2P verification).
        """);
    return 2;
}

using var doc = JsonDocument.Parse(File.ReadAllText(corpusPath));
var root = doc.RootElement;

var idMap = new Dictionary<string, int[]>(StringComparer.Ordinal);
foreach (var entry in root.GetProperty("id_map").EnumerateObject())
    idMap[entry.Name] = entry.Value.EnumerateArray().Select(x => x.GetInt32()).ToArray();

var entries = new List<CorpusEntry>();
foreach (var el in root.GetProperty("entries").EnumerateArray())
{
    entries.Add(new CorpusEntry(
        el.GetProperty("index").GetInt32(),
        el.GetProperty("category").GetString()!,
        el.GetProperty("text").GetString()!,
        el.GetProperty("vocalized").GetString()!,
        el.GetProperty("phonemes").GetString()!,
        el.GetProperty("ids").EnumerateArray().Select(x => x.GetInt64()).ToArray()));
}

using PhonikudPhonemizer? phonikud = g2pOnly
    ? null
    : new PhonikudPhonemizer(modelPath!, tokenizerPath!, ExecutionProviders.Cpu, intraOpThreads: 4, enableOptCache: false);

// Cache live ONNX vocalizations once so --negative-control doesn't re-run 200 BERT inferences 6 times.
string[]? liveVocalized = null;
if (phonikud is not null)
{
    var sw = Stopwatch.StartNew();
    liveVocalized = new string[entries.Count];
    for (int i = 0; i < entries.Count; i++)
        liveVocalized[i] = phonikud.AddDiacritics(entries[i].Text);
    sw.Stop();
    Console.WriteLine($"ONNX diacritized {entries.Count} sentences in {sw.Elapsed.TotalSeconds:F2}s ({sw.Elapsed.TotalMilliseconds / entries.Count:F1} ms/sentence)");
}

// NEGATIVE CONTROL: 5 deliberate sabotages must ALL cause measurable divergences.
if (negControl)
{
    var sabotages = new[]
    {
        Sabotage.DropStress,
        Sabotage.DisableExpander,
        Sabotage.DisableModernSchema,
        Sabotage.DropPunctuation,
        Sabotage.SkipPadInterleave,
    };

    bool allCaught = true;
    foreach (var sabotage in sabotages)
    {
        int bad = CountDivergences(entries, liveVocalized, idMap, sabotage);
        bool caught = bad > 0;
        allCaught &= caught;
        Console.WriteLine($"  {(caught ? "caught" : "MISSED")}  {sabotage,-22} {bad} sentence(s) diverge");
    }

    if (phonikud is not null)
    {
        int badSkipOnnx = CountDivergences(entries, liveVocalized, idMap, Sabotage.SkipDiacritizer);
        bool caught = badSkipOnnx > 0;
        allCaught &= caught;
        Console.WriteLine($"  {(caught ? "caught" : "MISSED")}  {Sabotage.SkipDiacritizer,-22} {badSkipOnnx} sentence(s) diverge");
    }

    Console.WriteLine();
    Console.WriteLine(allCaught
        ? "The harness fails when it should. A pass below means something."
        : "A SABOTAGE WENT UNNOTICED — the corpus does not cover that behaviour.");
    Console.WriteLine();
    if (!allCaught) return 3;
}

int matchedIds = 0;
int divergedIds = 0;
int matchedVocalized = 0;
int divergedVocalized = 0;
var divergenceByCat = new Dictionary<string, int>();
int shown = 0;

for (int i = 0; i < entries.Count; i++)
{
    var e = entries[i];
    string vocalized = liveVocalized is not null ? liveVocalized[i] : e.Vocalized;

    if (liveVocalized is not null)
    {
        if (string.Equals(vocalized, e.Vocalized, StringComparison.Ordinal))
            matchedVocalized++;
        else
            divergedVocalized++;
    }

    string oursPhonemes = PhonikudG2p.Phonemize(vocalized);
    long[] oursIds = ToIds(oursPhonemes, idMap, Sabotage.None);

    if (oursIds.AsSpan().SequenceEqual(e.Ids))
    {
        matchedIds++;
        continue;
    }

    divergedIds++;
    divergenceByCat[e.Category] = divergenceByCat.GetValueOrDefault(e.Category) + 1;

    if (verbose || shown < 15)
    {
        shown++;
        Console.WriteLine($"[#{e.Index} {e.Category}] {e.Text}");
        if (liveVocalized is not null && vocalized != e.Vocalized)
        {
            Console.WriteLine($"  ours diac  : {vocalized}");
            Console.WriteLine($"  ref  diac  : {e.Vocalized}");
        }
        Console.WriteLine($"  ours phon  : {oursPhonemes}");
        Console.WriteLine($"  ref  phon  : {e.Phonemes}");
        int at = FirstDiff(oursIds, e.Ids);
        Console.WriteLine($"  ids diff@{at}: ours {Window(oursIds, at)} vs ref {Window(e.Ids, at)}");
        Console.WriteLine();
    }
}

Console.WriteLine($"mode       {(g2pOnly ? "g2p-only (offline)" : "full ONNX + G2P + Piper IDs")}");
Console.WriteLine($"corpus     {entries.Count} sentences");
if (liveVocalized is not null)
    Console.WriteLine($"vocalized  {matchedVocalized}/{entries.Count} identical ({divergedVocalized} diverged)");
Console.WriteLine($"phonemeIds {matchedIds}/{entries.Count} identical ({divergedIds} diverged)");
if (divergenceByCat.Count > 0)
    Console.WriteLine($"           by category: {string.Join(", ", divergenceByCat.Select(kv => $"{kv.Key}={kv.Value}"))}");
Console.WriteLine();
Console.WriteLine(divergedIds == 0
    ? $"PARITY — {matchedIds}/{entries.Count} Hebrew sentences match upstream Python phonikud, id for id."
    : $"NOT PARITY — {divergedIds} of {entries.Count} sentences differ.");

if (divergedIds != 0)
    return 1;

// Optional live synthesis + Hebrew calibration + unload/reload verification
if (!string.IsNullOrWhiteSpace(verifySynthPath) && phonikud is not null)
{
    Console.WriteLine();
    Console.WriteLine("=== Live End-to-End Synthesis & Hebrew Calibration Verification ===");
    using var piper = new PiperSynthesizer(verifySynthPath, phonikud, ExecutionProviders.Cpu, intraOpThreads: 4);
    var cfg = piper.Voice;
    Console.WriteLine($"Voice config: phoneme_type={cfg.PhonemeType}, isPhonikud={cfg.IsPhonikud}, sampleRate={cfg.SampleRate}, lang={cfg.LanguageCode}");

    string sampleHebrew = VoiceSampleText.ForLanguage(cfg.LanguageCode ?? "he", tuneTest: false);
    var swSynth = Stopwatch.StartNew();
    short[] pcm = piper.Synthesize(sampleHebrew, cfg.DefaultOptions("he_IL-shaul-phonikud"));
    swSynth.Stop();
    double audioSec = pcm.Length / (double)piper.SampleRate;
    double rms = pcm.Length > 0 ? Math.Sqrt(pcm.Sum(s => (double)s * s) / pcm.Length) : 0;
    Console.WriteLine($"Sample synthesis: '{sampleHebrew}' -> {pcm.Length} samples ({audioSec:F2}s @ {piper.SampleRate} Hz, RMS={rms:F1}, wall={swSynth.Elapsed.TotalMilliseconds:F0} ms, RTF={swSynth.Elapsed.TotalSeconds / Math.Max(0.001, audioSec):F3})");
    if (pcm.Length < piper.SampleRate / 2 || rms < 100)
    {
        Console.Error.WriteLine("FAIL: synthesized Hebrew audio is too short or silent!");
        return 1;
    }

    // Real Hebrew calibration with PiperCalibrator.ProbeTextFor(cfg)
    string probe = PiperCalibrator.ProbeTextFor(cfg, "he_IL-shaul-phonikud");
    Console.WriteLine($"Calibrating with Hebrew probe ({probe.Length} chars)...");
    var swCal = Stopwatch.StartNew();
    var curve = PiperCalibrator.Measure(
        scale =>
        {
            var opts = new PiperOptions("he_IL-shaul-phonikud", scale, cfg.NoiseScale, cfg.NoiseW, SilenceSeconds: 0f);
            short[] p = piper.Synthesize(probe, opts);
            return p.Length / (double)piper.SampleRate;
        },
        DateTimeOffset.UtcNow,
        cfg.LengthScale,
        ladder: [1.5f, 1.2f, 1.0f, 0.8f, 0.6f, 0.4f, 0.2f],
        probeText: probe);
    swCal.Stop();
    Console.WriteLine($"Hebrew calibration: {curve.Points.Count} strictly monotonic points, min={curve.MinRate:F2}x, max={curve.MaxRate:F2}x in {swCal.Elapsed.TotalSeconds:F2}s");
    if (curve.Points.Count < 4 || curve.MaxRate < 1.3)
    {
        Console.Error.WriteLine("FAIL: Hebrew calibration curve is degenerate!");
        return 1;
    }

    // Verify TryUnloadWhenIdle() + lazy reload
    bool unloaded = phonikud.TryUnloadWhenIdle();
    bool loadedAfterUnload = phonikud.IsLoaded;
    string reloaded = phonikud.AddDiacritics("שלום עולם!");
    bool loadedAfterReload = phonikud.IsLoaded;
    Console.WriteLine($"Idle unload & reload: unloaded={unloaded}, loadedAfterUnload={loadedAfterUnload}, loadedAfterReload={loadedAfterReload}, diac='{reloaded}'");
    if (!unloaded || loadedAfterUnload || !loadedAfterReload || string.IsNullOrWhiteSpace(reloaded))
    {
        Console.Error.WriteLine("FAIL: PhonikudPhonemizer idle unload / lazy reload check failed!");
        return 1;
    }
}

return 0;

static int CountDivergences(
    List<CorpusEntry> entries,
    string[]? liveVocalized,
    IReadOnlyDictionary<string, int[]> idMap,
    Sabotage sabotage)
{
    int bad = 0;
    for (int i = 0; i < entries.Count; i++)
    {
        var e = entries[i];
        string input = sabotage == Sabotage.SkipDiacritizer
            ? e.Text
            : (liveVocalized is not null ? liveVocalized[i] : e.Vocalized);

        string phon = PhonikudG2p.Phonemize(
            input,
            preservePunctuation: sabotage != Sabotage.DropPunctuation,
            preserveStress: sabotage != Sabotage.DropStress,
            useExpander: sabotage != Sabotage.DisableExpander,
            usePostNormalize: true,
            predictStress: true,
            modernSchema: sabotage != Sabotage.DisableModernSchema);

        long[] ids = ToIds(phon, idMap, sabotage);
        if (!ids.AsSpan().SequenceEqual(e.Ids))
            bad++;
    }
    return bad;
}

static long[] ToIds(string phonemes, IReadOnlyDictionary<string, int[]> idMap, Sabotage sabotage)
{
    var symbols = new string[phonemes.Length];
    for (int i = 0; i < phonemes.Length; i++)
        symbols[i] = phonemes[i].ToString();

    if (sabotage != Sabotage.SkipPadInterleave)
        return PiperPhonemes.ToIds(symbols, idMap);

    // Deliberate sabotage: omit PAD interleave between phonemes.
    var ids = new List<long>();
    ids.AddRange(idMap[PiperPhonemes.Bos].Select(x => (long)x));
    foreach (string s in symbols)
        if (idMap.TryGetValue(s, out var m))
            ids.AddRange(m.Select(x => (long)x));
    ids.AddRange(idMap[PiperPhonemes.Eos].Select(x => (long)x));
    return ids.ToArray();
}

static int FirstDiff(long[] a, long[] b)
{
    int n = Math.Min(a.Length, b.Length);
    for (int i = 0; i < n; i++)
        if (a[i] != b[i]) return i;
    return n;
}

static string Window(long[] ids, int at) =>
    "[" + string.Join(",", ids.Skip(Math.Max(0, at - 2)).Take(6)) + "]";

internal sealed record CorpusEntry(int Index, string Category, string Text, string Vocalized, string Phonemes, long[] Ids);

internal enum Sabotage
{
    None,
    DropStress,
    DisableExpander,
    DisableModernSchema,
    DropPunctuation,
    SkipPadInterleave,
    SkipDiacritizer,
}
