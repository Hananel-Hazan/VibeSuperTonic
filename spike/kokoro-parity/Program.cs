// Stage 2 — Kokoro 82M Timestamped parity harness.
//
// Diffs our production KokoroEspeakPhonemizer, KokoroCjkDictPhonemizer,
// KokoroTextNormalizer, KokoroVocab, and KokoroSynthesizer against upstream
// Python Kokoro / misaki across 150 sentences spanning all 9 Kokoro language
// variants (en-us, en-gb, es, fr-fr, hi, it, pt-br, zh, ja), with 5 deliberate
// sabotages (--negative-control) that must all be caught before a pass.
//
// Usage:
//   VST_ESPEAK_LIB=build/espeak-out/espeak/libespeak-ng.so.1 \
//   VST_ESPEAK_DATA=build/espeak-out/espeak/espeak-ng-data \
//     dotnet run --project spike/kokoro-parity -- --negative-control \
//       [--lexicons <dir>] [--verify-synth <model.onnx> --voices <voicesDir>]
//
// Exit codes:
//   0 — 100% phoneme-ID parity (and all 5 sabotages caught under --negative-control,
//       plus live ONNX synthesis / dynamic duration / DSP drift checks if requested)
//   1 — one or more sentences diverged or live check failed
//   2 — required corpus or espeak payload missing
//   3 — a deliberate sabotage escaped detection

using System.Diagnostics;
using System.Text.Json;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Onnx.Ort;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Kokoro;
using VibeSuperTonic.Piper;

var projectDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
var corpusPath = Path.Combine(projectDir, "corpus.json");
if (!File.Exists(corpusPath))
{
    Console.Error.WriteLine($"corpus.json not found at {corpusPath}");
    return 2;
}

bool negControl = args.Contains("--negative-control");
bool verbose = args.Contains("-v") || args.Contains("--verbose");
string? lexiconsDir = ArgValue(args, "--lexicons");
string? verifySynthPath = ArgValue(args, "--verify-synth");
string? voicesDir = ArgValue(args, "--voices");

// Resolve espeak-ng payload (env vars or repo's build/espeak-out/espeak).
var repoRoot = Path.GetFullPath(Path.Combine(projectDir, "..", ".."));
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VST_ESPEAK_LIB")))
{
    string fallbackLib = Path.Combine(repoRoot, "build", "espeak-out", "espeak", "libespeak-ng.so.1");
    if (File.Exists(fallbackLib))
        Environment.SetEnvironmentVariable("VST_ESPEAK_LIB", fallbackLib);
}
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VST_ESPEAK_DATA")))
{
    string fallbackData = Path.Combine(repoRoot, "build", "espeak-out", "espeak", "espeak-ng-data");
    if (Directory.Exists(fallbackData))
        Environment.SetEnvironmentVariable("VST_ESPEAK_DATA", fallbackData);
}

var espeakRes = EspeakLibrary.Probe();
if (espeakRes.Path is null || EspeakLibrary.MissingTerminatorExport(espeakRes) is not null)
{
    Console.Error.WriteLine($"espeak-ng payload missing or incompatible: {espeakRes.Describe()}");
    return 2;
}

using var doc = JsonDocument.Parse(File.ReadAllText(corpusPath));
var root = doc.RootElement;

// Verify our compiled KokoroVocab matches upstream tokenizer.json vocab symbol-for-symbol!
var refVocab = new Dictionary<char, long>();
foreach (var prop in root.GetProperty("vocab").EnumerateObject())
{
    if (prop.Name.Length == 1)
        refVocab[prop.Name[0]] = prop.Value.GetInt64();
}
if (refVocab.Count != KokoroVocab.SymbolToId.Count
    || refVocab.Any(kv => !KokoroVocab.SymbolToId.TryGetValue(kv.Key, out long ours) || ours != kv.Value))
{
    Console.Error.WriteLine("FATAL: KokoroVocab.SymbolToId does not match upstream tokenizer.json!");
    return 1;
}

var entries = new List<CorpusEntry>();
foreach (var el in root.GetProperty("entries").EnumerateArray())
{
    entries.Add(new CorpusEntry(
        el.GetProperty("index").GetInt32(),
        el.GetProperty("lang").GetString()!,
        el.GetProperty("mode").GetString()!,
        el.GetProperty("category").GetString()!,
        el.GetProperty("text").GetString()!,
        el.GetProperty("phonemes").GetString()!,
        el.GetProperty("ids").EnumerateArray().Select(x => x.GetInt64()).ToArray()));
}

using var rawEspeak = new EspeakPhonemizer(espeakRes);
var kokoroEspeak = new KokoroEspeakPhonemizer(rawEspeak);
var kokoroCjk = new KokoroCjkDictPhonemizer(lexiconsDir);
bool hasCjkLexicons = kokoroCjk.IsLanguageReady("zh") && kokoroCjk.IsLanguageReady("ja");

// Evaluate only sentences whose required lexicon is present (always all 130 espeak sentences;
// all 150 sentences when --lexicons supplies zh_pinyin.txt + ja_kanji.json).
var activeEntries = entries
    .Where(e => e.Mode == "espeak" || hasCjkLexicons)
    .ToList();

// Cache raw phonemizations once so --negative-control executes in < 1 s.
var cleanPhonemes = new string[activeEntries.Count];
var cleanTokens = new IReadOnlyList<KokoroPhonemeToken>[activeEntries.Count];
for (int i = 0; i < activeEntries.Count; i++)
{
    var e = activeEntries[i];
    var res = e.Mode == "cjk-dict"
        ? kokoroCjk.Phonemize(e.Text, e.Lang)
        : kokoroEspeak.Phonemize(e.Text, e.Lang);
    cleanPhonemes[i] = res.Phonemes;
    cleanTokens[i] = res.Tokens;
}

// NEGATIVE CONTROL: 5 deliberate sabotages must ALL be caught before trusting a pass.
if (negControl)
{
    var sabotages = new[]
    {
        Sabotage.DropDiphthongMap,
        Sabotage.DropStress,
        Sabotage.DropPadTokens,
        Sabotage.DropPunctuation,
        Sabotage.CorruptCjkOrNasalSymbols,
    };

    bool allCaught = true;
    foreach (var sabotage in sabotages)
    {
        int bad = CountDivergences(activeEntries, rawEspeak, kokoroCjk, cleanPhonemes, sabotage);
        bool caught = bad > 0;
        allCaught &= caught;
        Console.WriteLine($"  {(caught ? "caught" : "MISSED")}  {sabotage,-26} {bad} sentence(s) diverge");
    }

    Console.WriteLine();
    Console.WriteLine(allCaught
        ? "The harness fails when it should. A pass below means something."
        : "A SABOTAGE WENT UNNOTICED — the corpus does not cover that behaviour.");
    Console.WriteLine();
    if (!allCaught) return 3;
}

int matched = 0;
int diverged = 0;
var diffByLang = new Dictionary<string, int>();
int shown = 0;

for (int i = 0; i < activeEntries.Count; i++)
{
    var e = activeEntries[i];
    string oursPhon = cleanPhonemes[i];
    long[] oursIds = KokoroVocab.WrapWithPad(KokoroVocab.PhonemesToIds(oursPhon));

    if (oursIds.AsSpan().SequenceEqual(e.Ids))
    {
        matched++;
        continue;
    }

    diverged++;
    diffByLang[e.Lang] = diffByLang.GetValueOrDefault(e.Lang) + 1;
    if (verbose || shown < 15)
    {
        shown++;
        Console.WriteLine($"[#{e.Index} {e.Lang}/{e.Category}] {e.Text}");
        Console.WriteLine($"  ours phon : {oursPhon}");
        Console.WriteLine($"  ref  phon : {e.Phonemes}");
        int at = FirstDiff(oursIds, e.Ids);
        Console.WriteLine($"  ids diff@{at}: ours {Window(oursIds, at)} vs ref {Window(e.Ids, at)}");
    }
}

Console.WriteLine($"mode       {(hasCjkLexicons ? "full (espeak + CJK lexicons)" : "espeak-only (pass --lexicons for ZH/JA)")}");
Console.WriteLine($"corpus     {activeEntries.Count}/{entries.Count} sentences evaluated");
Console.WriteLine($"phonemeIds {matched}/{activeEntries.Count} identical ({diverged} diverged)");
if (diffByLang.Count > 0)
    Console.WriteLine($"           by lang: {string.Join(", ", diffByLang.Select(kv => $"{kv.Key}={kv.Value}"))}");
Console.WriteLine();
Console.WriteLine(diverged == 0
    ? $"PARITY — {matched}/{activeEntries.Count} Kokoro sentences match upstream misaki, id for id."
    : $"NOT PARITY — {diverged} of {activeEntries.Count} sentences differ.");

if (diverged != 0)
    return 1;

// Optional live ONNX synthesis, dynamic duration exactness, >510 sub-chunking, and DSP drift verification.
if (!string.IsNullOrWhiteSpace(verifySynthPath))
{
    if (string.IsNullOrWhiteSpace(voicesDir) || !Directory.Exists(voicesDir))
    {
        Console.Error.WriteLine("When using --verify-synth, also pass --voices <dir containing af_heart.bin>.");
        return 2;
    }

    Console.WriteLine();
    Console.WriteLine("=== Live Kokoro ONNX Synthesis, Dynamic Durations & DSP Drift Verification ===");
    var composite = new KokoroCompositePhonemizer(
        new KokoroDictPhonemizer(lexiconsDir, kokoroEspeak),
        kokoroCjk,
        kokoroEspeak);

    using var synth = new KokoroSynthesizer(
        verifySynthPath,
        voicesDir,
        composite,
        provider: ExecutionProviders.Cpu,
        intraOpThreads: 4,
        enableOptCache: false);

    string testText = "Hello world! Every single word highlights cleanly with dynamic Kokoro durations.";
    var sw = Stopwatch.StartNew();
    var res = synth.SynthesizeDetailed(testText, new KokoroOptions("af_heart", "en-us", Speed: 1.0f, SilenceSeconds: 0.25f));
    sw.Stop();

    double sec = res.Pcm.Length / (double)res.SampleRate;
    double rms = res.Pcm.Length > 0 ? Math.Sqrt(res.Pcm.Sum(s => (double)s * s) / res.Pcm.Length) : 0;
    Console.WriteLine($"Live synth ({synth.Precision}): {res.Pcm.Length} samples ({sec:F2}s @ {res.SampleRate} Hz, RMS={rms:F1}, wall={sw.Elapsed.TotalMilliseconds:F0} ms, RTF={sw.Elapsed.TotalSeconds / Math.Max(0.001, sec):F3}, timings={res.WordTimings?.Count ?? 0})");

    if (res.SampleRate != 24000 || res.Pcm.Length < 12000 || rms < 100 || res.WordTimings is null || res.WordTimings.Count < 8)
    {
        Console.Error.WriteLine("FAIL: live Kokoro synthesis produced degenerate audio or missing WordTimings!");
        return 1;
    }

    // Verify monotonicity and exact UTF-16 spans of live WordTimings
    int prevFrame = 0;
    foreach (var wt in res.WordTimings)
    {
        if (wt.StartFrame < prevFrame || wt.EndFrame < wt.StartFrame || wt.EndFrame > res.Pcm.Length
            || wt.CharOffset < 0 || wt.CharOffset + wt.CharLength > testText.Length)
        {
            Console.Error.WriteLine($"FAIL: invalid live WordTiming {wt} (pcm={res.Pcm.Length})");
            return 1;
        }
        prevFrame = wt.StartFrame;
    }

    // Verify post-DSP WordTiming drift <= 1 ms under TrimLeadingSilence + Pitch(+3) + Stretch(1.4) + Resample(24k->44.1k)!
    var processed = ChunkPostProcessor.Process(
        res.Pcm,
        sourceRate: 24000,
        targetRate: 44100,
        stretchFactor: 1.4,
        pitchSemitones: 3.0,
        gain: 1.0f,
        keepLeadMs: 15,
        keepTrailMs: 30,
        wordTimings: res.WordTimings);

    var planned = new List<BoundaryEvent>();
    BoundaryPlanner.PlanChunk(
        planned, testText, TextOffsetMap.Identity(testText.Length),
        sourceBase: 0, chunkFrames: processed.Pcm.Length, streamStartFrame: 0,
        wordTimings: processed.WordTimings);

    var wordEvents = planned.Where(e => e.Kind == BoundaryKind.Word).ToList();
    if (processed.WordTimings is null || wordEvents.Count != processed.WordTimings.Count)
    {
        Console.Error.WriteLine($"FAIL: word event count mismatch ({wordEvents.Count} vs {processed.WordTimings?.Count ?? 0})");
        return 1;
    }

    double maxDriftMs = 0;
    for (int i = 0; i < wordEvents.Count; i++)
    {
        double driftMs = Math.Abs(wordEvents[i].Frame - processed.WordTimings[i].StartFrame) * 1000.0 / 44100.0;
        if (driftMs > maxDriftMs) maxDriftMs = driftMs;
    }
    Console.WriteLine($"DSP drift check (TrimLead + Pitch +3st + Stretch 1.4x + 24k->44.1k): {wordEvents.Count} words, maxDrift={maxDriftMs:F4} ms (budget <= 1.0 ms)");
    if (maxDriftMs > 1.0)
    {
        Console.Error.WriteLine($"FAIL: DSP WordTiming drift {maxDriftMs:F3} ms exceeded 1.0 ms!");
        return 1;
    }

    // Verify >510-token sub-chunking + SilenceSeconds live!
    string longText = string.Join(" ", Enumerable.Repeat(
        "The quick brown fox jumps gracefully over the lazy sleeping dog near the quiet river.", 12));
    var longRes = synth.SynthesizeDetailed(longText, new KokoroOptions("af_heart", "en-us", Speed: 1.0f, SilenceSeconds: 0.3f));
    Console.WriteLine($"Long >510-token synth: {longText.Length} chars -> {longRes.Pcm.Length} samples ({longRes.Pcm.Length / 24000.0:F2}s), {longRes.WordTimings?.Count ?? 0} timings");
    if (longRes.Pcm.Length < 48000 || longRes.WordTimings is null || longRes.WordTimings.Count < 100)
    {
        Console.Error.WriteLine("FAIL: long >510-token Kokoro synthesis failed!");
        return 1;
    }
}

return 0;

static int CountDivergences(
    List<CorpusEntry> entries,
    EspeakPhonemizer rawEspeak,
    KokoroCjkDictPhonemizer cjk,
    string[] cleanPhonemes,
    Sabotage sabotage)
{
    int bad = 0;
    for (int i = 0; i < entries.Count; i++)
    {
        var e = entries[i];
        string phon;
        if (sabotage is Sabotage.DropDiphthongMap or Sabotage.DropStress)
        {
            if (e.Mode == "espeak")
            {
                string ev = KokoroVocab.EspeakVoiceFor(e.Lang)!;
                var segs = KokoroTextNormalizer.SplitSegments(e.Text);
                var parts = new List<string>();
                foreach (var seg in segs)
                {
                    string slice = e.Text.Substring(seg.Start, seg.Length);
                    if (seg.IsPunctuation)
                    {
                        string p = KokoroTextNormalizer.MapPunctuation(slice);
                        if (p.Length > 0) parts.Add(p);
                    }
                    else
                    {
                        var sents = rawEspeak.Phonemize(ev, slice);
                        string raw = string.Join(" ", sents.Select(s => string.Concat(s)));
                        string conv = KokoroTextNormalizer.ConvertEspeakIpa(
                            raw, e.Lang,
                            preserveStress: sabotage != Sabotage.DropStress,
                            applyDiphthongMap: sabotage != Sabotage.DropDiphthongMap);
                        if (conv.Length > 0) parts.Add(conv);
                    }
                }
                phon = string.Join(" ", parts);
            }
            else
            {
                phon = cleanPhonemes[i];
            }
        }
        else if (sabotage == Sabotage.DropPunctuation)
        {
            phon = new string(cleanPhonemes[i].Where(c => c is not ('.' or ',' or '!' or '?' or ':' or ';' or '—' or '…' or '(' or ')')).ToArray());
        }
        else if (sabotage == Sabotage.CorruptCjkOrNasalSymbols)
        {
            // Strip CJK tone arrows, Japanese sokuon/long-vowel, and French/Portuguese nasal combining tildes.
            phon = new string(cleanPhonemes[i].Where(c => c is not ('↓' or '→' or '↗' or '↘' or 'ʔ' or 'ː' or '\u0303')).ToArray());
        }
        else
        {
            phon = cleanPhonemes[i];
        }

        long[] ids = sabotage == Sabotage.DropPadTokens
            ? KokoroVocab.PhonemesToIds(phon)
            : KokoroVocab.WrapWithPad(KokoroVocab.PhonemesToIds(phon));

        if (!ids.AsSpan().SequenceEqual(e.Ids))
            bad++;
    }
    return bad;
}

static string? ArgValue(string[] args, string flag)
{
    for (int i = 0; i < args.Length - 1; i++)
        if (args[i] == flag) return args[i + 1];
    return null;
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

internal sealed record CorpusEntry(int Index, string Lang, string Mode, string Category, string Text, string Phonemes, long[] Ids);

internal enum Sabotage
{
    DropDiphthongMap,
    DropStress,
    DropPadTokens,
    DropPunctuation,
    CorruptCjkOrNasalSymbols,
}
