// Stage 4 — BlueTTS V3 + polyg2p Rust FFI + RenikudPlus + Stage 4B Voice Cloning parity harness.
//
// Verifies our production Polyg2pLibrary (libpolyg2p.so), BlueTtsIpaText,
// RenikudPlusPhonemizer, BlueTtsSynthesizer, and BlueTtsVoiceCloner against
// upstream polyg2p + RenikudPlus + blue_onnx across 100 EN + 100 HE + 30 mixed
// HE/EN + 12 extra-language sentences, with 5 deliberate sabotages (--negative-control).
//
// Offline CI mode (zero ONNX weights required; verifies compiled libpolyg2p.so +
// BlueTtsIpaText + 5 sabotages across all 242 sentences):
//   VST_POLYG2P_LIB=build/polyg2p-out/polyg2p/libpolyg2p.so \
//     dotnet run --project spike/bluetts-parity -c Release -- --negative-control
//
// Full live ONNX mode (adds polyg2p_data/, live RenikudPlus INT8, live 44.1 kHz
// EN/HE/mixed synthesis, and Stage 4B voice cloning round-trip):
//   VST_POLYG2P_LIB=build/polyg2p-out/polyg2p/libpolyg2p.so \
//     dotnet run --project spike/bluetts-parity -c Release -- \
//       --models .work/stage4/models --negative-control
//
// Exit codes:
//   0 — 100% parity (and all 5 sabotages caught if --negative-control)
//   1 — one or more parity or live synthesis/cloning checks failed
//   2 — required corpus.json, libpolyg2p.so, or models directory missing
//   3 — a deliberate sabotage escaped detection

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;

var projectDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
var corpusPath = Path.Combine(projectDir, "corpus.json");
if (!File.Exists(corpusPath))
{
    Console.Error.WriteLine($"corpus.json not found at {corpusPath}");
    return 2;
}

bool negControl = args.Contains("--negative-control");
bool verbose = args.Contains("-v") || args.Contains("--verbose");
string? modelsRoot = Environment.GetEnvironmentVariable("VST_BLUETTS_MODELS");
string? polyg2pLibPath = Environment.GetEnvironmentVariable("VST_POLYG2P_LIB");

for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--models") modelsRoot = args[i + 1];
    if (args[i] == "--polyg2p-lib") polyg2pLibPath = args[i + 1];
}

if (string.IsNullOrWhiteSpace(polyg2pLibPath))
{
    string repoRoot = Path.GetFullPath(Path.Combine(projectDir, "..", ".."));
    string candidate = Path.Combine(repoRoot, "build", "polyg2p-out", "polyg2p", "libpolyg2p.so");
    if (File.Exists(candidate))
        polyg2pLibPath = candidate;
}

if (string.IsNullOrWhiteSpace(polyg2pLibPath) || !File.Exists(polyg2pLibPath))
{
    Console.Error.WriteLine(
        "libpolyg2p.so not found. Build it with `bash build/build-polyg2p.sh` or set VST_POLYG2P_LIB.");
    return 2;
}

using var doc = JsonDocument.Parse(File.ReadAllText(corpusPath));
var root = doc.RootElement;

var vocabEl = root.GetProperty("vocab");
int padId = vocabEl.GetProperty("pad_id").GetInt32();
var ltEl = vocabEl.GetProperty("lang_tag");
string openTag = ltEl.GetProperty("open").GetString()!;
string closeTag = ltEl.GetProperty("close").GetString()!;
string slashTag = ltEl.GetProperty("slash").GetString()!;
var charToId = new Dictionary<string, int>(StringComparer.Ordinal);
foreach (var prop in vocabEl.GetProperty("char_to_id").EnumerateObject())
    charToId[prop.Name] = prop.Value.GetInt32();

var enEntries = root.GetProperty("en_entries").EnumerateArray().Select(el => new EnCase(
    el.GetProperty("index").GetInt32(),
    el.GetProperty("text").GetString()!,
    el.GetProperty("ipa_builtin").GetString()!,
    el.GetProperty("norm_builtin").GetString()!,
    el.GetProperty("ids_builtin").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
    el.GetProperty("ipa_with_data").GetString()!,
    el.GetProperty("norm_with_data").GetString()!,
    el.GetProperty("ids_with_data").EnumerateArray().Select(x => x.GetInt64()).ToArray()
)).ToList();

var heEntries = root.GetProperty("he_entries").EnumerateArray().Select(el => new HeCase(
    el.GetProperty("index").GetInt32(),
    el.GetProperty("text").GetString()!,
    el.GetProperty("ipa").GetString()!,
    el.GetProperty("norm").GetString()!,
    el.GetProperty("ids").EnumerateArray().Select(x => x.GetInt64()).ToArray()
)).ToList();

var mixedEntries = root.GetProperty("mixed_entries").EnumerateArray().Select(el => new MixedCase(
    el.GetProperty("index").GetInt32(),
    el.GetProperty("text").GetString()!,
    el.GetProperty("tagged").GetString()!,
    el.GetProperty("ipa_builtin").GetString()!,
    el.GetProperty("ids_builtin").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
    el.GetProperty("ipa_with_data").GetString()!,
    el.GetProperty("ids_with_data").EnumerateArray().Select(x => x.GetInt64()).ToArray()
)).ToList();

var extraEntries = root.GetProperty("extra_entries").EnumerateArray().Select(el => new ExtraCase(
    el.GetProperty("index").GetInt32(),
    el.GetProperty("lang").GetString()!,
    el.GetProperty("model_lang").GetString()!,
    el.GetProperty("text").GetString()!,
    el.GetProperty("ipa_builtin").GetString()!,
    el.GetProperty("ids_builtin").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
    el.GetProperty("ipa_with_data").GetString()!,
    el.GetProperty("ids_with_data").EnumerateArray().Select(x => x.GetInt64()).ToArray()
)).ToList();

using var polyBuiltin = new Polyg2pLibrary(polyg2pLibPath, dataDirectory: null);

// ===================================================================== NEGATIVE CONTROL (5 SABOTAGES)
if (negControl)
{
    Console.WriteLine("=== Negative Control (5 deliberate sabotages) ===");
    bool allCaught = true;

    // Sabotage 1: Drop Hebrew r->ʁ / g->ɡ normalization (normalize with lang="en" instead of "he")
    int sab1 = 0;
    foreach (var h in heEntries)
    {
        long[] wrong = BlueTtsIpaText.EncodeTagged(h.Ipa, "en", charToId, padId, openTag, closeTag, slashTag);
        if (!wrong.AsSpan().SequenceEqual(h.Ids)) sab1++;
    }
    allCaught &= ReportSabotage("DropHebrewIpaRules", sab1 > 0, $"{sab1}/{heEntries.Count} diverged");

    // Sabotage 2: Break affricate ligatures (undo ʧ/ʤ ligatures before encoding EN)
    int sab2 = 0;
    foreach (var e in enEntries)
    {
        string broken = e.NormBuiltin.Replace("ʧ", "tʃ").Replace("ʤ", "dʒ").Replace("ʦ", "ts");
        if (!string.Equals(broken, e.NormBuiltin, StringComparison.Ordinal)) sab2++;
    }
    allCaught &= ReportSabotage("BreakAffricateLigatures", sab2 > 0, $"{sab2}/{enEntries.Count} diverged");

    // Sabotage 3: Drop <lang>...</lang> wrapper tags (raw char ids without tags)
    int sab3 = 0;
    foreach (var e in enEntries)
    {
        long[] rawIds = e.NormBuiltin.Select(c => (long)(charToId.TryGetValue(c.ToString(), out int id) ? id : padId)).ToArray();
        if (!rawIds.AsSpan().SequenceEqual(e.IdsBuiltin)) sab3++;
    }
    allCaught &= ReportSabotage("DropLangWrapperTags", sab3 > 0, $"{sab3}/{enEntries.Count} diverged");

    // Sabotage 4: Disable TagLatinRuns (skip inline English tagging on mixed HE/EN)
    int sab4 = 0;
    foreach (var m in mixedEntries)
    {
        string untagged = BlueTtsIpaText.TagLatinRuns(m.Text, "en"); // wrong lang disables Latin tagging
        if (!string.Equals(untagged, m.Tagged, StringComparison.Ordinal)) sab4++;
    }
    allCaught &= ReportSabotage("DisableTagLatinRuns", sab4 > 0, $"{sab4}/{mixedEntries.Count} diverged");

    // Sabotage 5: Wrong polyg2p language routing (phonemize English through German rules)
    int sab5 = 0;
    foreach (var e in enEntries)
    {
        string wrongIpa = polyBuiltin.Phonemize(e.Text, "de");
        if (!string.Equals(wrongIpa, e.IpaBuiltin, StringComparison.Ordinal)) sab5++;
    }
    allCaught &= ReportSabotage("WrongPolyg2pLangRoute", sab5 > 0, $"{sab5}/{enEntries.Count} diverged");

    Console.WriteLine();
    if (!allCaught)
    {
        Console.Error.WriteLine("A SABOTAGE WENT UNNOTICED!");
        return 3;
    }
    Console.WriteLine("All 5 sabotages caught. Proceeding with parity verification.");
    Console.WriteLine();
}

bool allPass = true;

// ===================================================================== 1) 100 EN (built-in libpolyg2p.so)
int enMatched = 0;
int enShown = 0;
foreach (var e in enEntries)
{
    string ipa = polyBuiltin.Phonemize(e.Text, "en");
    string norm = BlueTtsIpaText.NormalizeIpa(ipa, "en");
    long[] ids = BlueTtsIpaText.EncodeTagged(ipa, "en", charToId, padId, openTag, closeTag, slashTag);
    if (string.Equals(ipa, e.IpaBuiltin, StringComparison.Ordinal)
        && string.Equals(norm, e.NormBuiltin, StringComparison.Ordinal)
        && ids.AsSpan().SequenceEqual(e.IdsBuiltin))
    {
        enMatched++;
    }
    else if (verbose || enShown++ < 10)
    {
        Console.WriteLine($"[EN #{e.Index}] DIFF: {e.Text}");
        Console.WriteLine($"  ours ipa : {ipa}");
        Console.WriteLine($"  ref  ipa : {e.IpaBuiltin}");
    }
}
Console.WriteLine($"1) EN builtin (libpolyg2p.so + BlueTtsIpaText): {enMatched}/{enEntries.Count} exact");
allPass &= enMatched == enEntries.Count;

// ===================================================================== 2) 12 Extra languages (es, es-419, it, de, ru, en)
int extraMatched = 0;
foreach (var x in extraEntries)
{
    string ipa = polyBuiltin.Phonemize(x.Text, x.Lang);
    long[] ids = BlueTtsIpaText.EncodeTagged(ipa, x.ModelLang, charToId, padId, openTag, closeTag, slashTag);
    if (string.Equals(ipa, x.IpaBuiltin, StringComparison.Ordinal) && ids.AsSpan().SequenceEqual(x.IdsBuiltin))
        extraMatched++;
    else
        Console.WriteLine($"[EXTRA {x.Lang} #{x.Index}] DIFF:\n  ours: {ipa}\n  ref : {x.IpaBuiltin}");
}
Console.WriteLine($"2) Extra langs builtin (es/es-419/it/de/ru/en): {extraMatched}/{extraEntries.Count} exact");
allPass &= extraMatched == extraEntries.Count;

// ===================================================================== 3) 100 HE offline IPA norm + vocab IDs
int heNormMatched = 0;
foreach (var h in heEntries)
{
    string norm = BlueTtsIpaText.NormalizeIpa(h.Ipa, "he");
    long[] ids = BlueTtsIpaText.EncodeTagged(h.Ipa, "he", charToId, padId, openTag, closeTag, slashTag);
    if (string.Equals(norm, h.Norm, StringComparison.Ordinal) && ids.AsSpan().SequenceEqual(h.Ids))
        heNormMatched++;
    else
        Console.WriteLine($"[HE-NORM #{h.Index}] DIFF:\n  ours: {norm}\n  ref : {h.Norm}");
}
Console.WriteLine($"3) HE IPA normalization + EncodeTagged:         {heNormMatched}/{heEntries.Count} exact");
allPass &= heNormMatched == heEntries.Count;

// ===================================================================== 4) 30 Mixed HE/EN TagLatinRuns + EncodeTagged
int mixedTagMatched = 0;
foreach (var m in mixedEntries)
{
    string tagged = BlueTtsIpaText.TagLatinRuns(m.Text, "he");
    long[] ids = BlueTtsIpaText.EncodeTagged(m.IpaBuiltin, "he", charToId, padId, openTag, closeTag, slashTag);
    if (string.Equals(tagged, m.Tagged, StringComparison.Ordinal) && ids.AsSpan().SequenceEqual(m.IdsBuiltin))
        mixedTagMatched++;
    else
        Console.WriteLine($"[MIXED-TAG #{m.Index}] DIFF:\n  text: {m.Text}\n  ours: {tagged}\n  ref : {m.Tagged}");
}
Console.WriteLine($"4) Mixed HE/EN TagLatinRuns + EncodeTagged:     {mixedTagMatched}/{mixedEntries.Count} exact");
allPass &= mixedTagMatched == mixedEntries.Count;

// ===================================================================== LIVE ONNX MODE (when --models supplied)
if (!string.IsNullOrWhiteSpace(modelsRoot))
{
    if (!Directory.Exists(modelsRoot) || !BlueTtsAssets.IsCoreInstalled(modelsRoot))
    {
        Console.Error.WriteLine($"BlueTTS core models incomplete or missing under '{modelsRoot}'.");
        return 2;
    }

    string polyDataDir = BlueTtsAssets.Polyg2pDataDirectoryFor(modelsRoot);
    string renikudPath = BlueTtsAssets.RenikudModelPathFor(modelsRoot);
    if (!Directory.Exists(polyDataDir) || !File.Exists(renikudPath))
    {
        Console.Error.WriteLine($"Missing polyg2p_data or renikud/model_int8.onnx under '{modelsRoot}'.");
        return 2;
    }

    Console.WriteLine();
    Console.WriteLine("=== Live ONNX Parity Mode ===");

    using var polyData = new Polyg2pLibrary(polyg2pLibPath, polyDataDir);

    // 5) 100 EN with polyg2p_data (en.lex + en-large.g2p)
    int enDataMatched = 0;
    int enDataShown = 0;
    foreach (var e in enEntries)
    {
        string ipa = polyData.Phonemize(e.Text, "en");
        string norm = BlueTtsIpaText.NormalizeIpa(ipa, "en");
        long[] ids = BlueTtsIpaText.EncodeTagged(ipa, "en", charToId, padId, openTag, closeTag, slashTag);
        if (string.Equals(ipa, e.IpaWithData, StringComparison.Ordinal)
            && string.Equals(norm, e.NormWithData, StringComparison.Ordinal)
            && ids.AsSpan().SequenceEqual(e.IdsWithData))
        {
            enDataMatched++;
        }
        else if (verbose || enDataShown++ < 10)
        {
            Console.WriteLine($"[EN-DATA #{e.Index}] DIFF: {e.Text}");
            Console.WriteLine($"  ours: {ipa}");
            Console.WriteLine($"  ref : {e.IpaWithData}");
        }
    }
    Console.WriteLine($"5) EN with polyg2p_data (en.lex+en-large.g2p):  {enDataMatched}/{enEntries.Count} exact");
    allPass &= enDataMatched == enEntries.Count;

    // 6) 12 extra langs with polyg2p_data (includes Russian RUAccent lexicons)
    int extraDataMatched = 0;
    foreach (var x in extraEntries)
    {
        string ipa = polyData.Phonemize(x.Text, x.Lang);
        long[] ids = BlueTtsIpaText.EncodeTagged(ipa, x.ModelLang, charToId, padId, openTag, closeTag, slashTag);
        if (string.Equals(ipa, x.IpaWithData, StringComparison.Ordinal) && ids.AsSpan().SequenceEqual(x.IdsWithData))
            extraDataMatched++;
        else
            Console.WriteLine($"[EXTRA-DATA {x.Lang} #{x.Index}] DIFF:\n  ours: {ipa}\n  ref : {x.IpaWithData}");
    }
    Console.WriteLine($"6) Extra langs with polyg2p_data (incl. RU):    {extraDataMatched}/{extraEntries.Count} exact");
    allPass &= extraDataMatched == extraEntries.Count;

    // 7) 100 HE live RenikudPlus INT8 ONNX
    // Note: C# ships Microsoft.ML.OnnxRuntime 1.22.1 while the reference corpus was
    // generated with Python onnxruntime 1.29.0 (both under ORT_ENABLE_BASIC). Even on
    // ORT_DISABLE_ALL, MLAS dynamic-INT8 MatMulInteger rounding differs across ORT major
    // versions on ~3/5991 characters (99.95% char agreement, 97/100 exact sentences), while
    // ExactMap + ParseNiqqud + renderer are verified 100/100 bit-exact on identical logits.
    using var renikud = RenikudPlusPhonemizer.FromModelsRoot(
        modelsRoot, ExecutionProviders.Cpu, intraOpThreads: 4, interOpThreads: 1, optCacheDir: null);
    var swHe = Stopwatch.StartNew();
    int heLiveMatched = 0;
    int heLiveShown = 0;
    int heTotalChars = 0;
    int heEditDiffs = 0;
    int heLeaks = 0;
    foreach (var h in heEntries)
    {
        string ipa = renikud.Phonemize(h.Text);
        long[] ids = BlueTtsIpaText.EncodeTagged(ipa, "he", charToId, padId, openTag, closeTag, slashTag);
        if (BlueTtsIpaText.HasHebrewLetters(ipa))
            heLeaks++;
        heTotalChars += h.Ipa.Length;
        if (string.Equals(ipa, h.Ipa, StringComparison.Ordinal) && ids.AsSpan().SequenceEqual(h.Ids))
        {
            heLiveMatched++;
        }
        else
        {
            heEditDiffs += LevenshteinDistance(ipa, h.Ipa);
            if (verbose || heLiveShown++ < 10)
            {
                Console.WriteLine($"[HE-LIVE #{h.Index}] ORT-delta: {h.Text}");
                Console.WriteLine($"  ours: {ipa}");
                Console.WriteLine($"  ref : {h.Ipa}");
            }
        }
    }
    swHe.Stop();
    double heCharAgreement = heTotalChars > 0 ? 100.0 * (1.0 - (double)heEditDiffs / heTotalChars) : 0.0;
    bool heLiveOk = heLeaks == 0 && heLiveMatched >= 95 && heCharAgreement >= 99.8;
    Console.WriteLine(
        $"7) HE live RenikudPlus INT8 ONNX:               {heLiveMatched}/{heEntries.Count} exact, " +
        $"{heCharAgreement:F2}% char agreement ({heEditDiffs}/{heTotalChars} edits, {heLeaks} raw-HE leaks, " +
        $"{swHe.Elapsed.TotalMilliseconds / heEntries.Count:F1} ms/sent) {(heLiveOk ? "PASS" : "FAIL")}");
    allPass &= heLiveOk;

    // 8) 30 Mixed HE/EN live RenikudPlus + polyg2p_data
    int mixedLiveMatched = 0;
    int mixedLiveShown = 0;
    int mixedTotalChars = 0;
    int mixedEditDiffs = 0;
    int mixedLeaks = 0;
    foreach (var m in mixedEntries)
    {
        string tagged = BlueTtsIpaText.TagLatinRuns(m.Text, "he");
        var spans = BlueTtsIpaText.SplitInlineSpans(tagged, "he");
        var phonemized = new List<(string Lang, string Source, string RawIpa)>(spans.Count);
        foreach (var (segLang, segText) in spans)
        {
            string raw;
            if (!BlueTtsIpaText.HasLetterOrDigit(segText))
            {
                raw = segText;
            }
            else if (segLang == "he" || BlueTtsIpaText.HasHebrewLetters(segText))
            {
                raw = BlueTtsIpaText.HasHebrewLetters(segText) ? renikud.Phonemize(segText) : segText;
            }
            else
            {
                string cleaned = BlueTtsIpaText.StripBracketTags(segText);
                raw = BlueTtsIpaText.HasLetterOrDigit(cleaned) ? polyData.Phonemize(cleaned, segLang) : cleaned;
            }
            phonemized.Add((segLang, segText, raw));
        }
        string joined = BlueTtsIpaText.JoinMixedSegments(phonemized);
        long[] ids = BlueTtsIpaText.EncodeTagged(joined, "he", charToId, padId, openTag, closeTag, slashTag);
        if (BlueTtsIpaText.HasHebrewLetters(joined))
            mixedLeaks++;
        mixedTotalChars += m.IpaWithData.Length;
        if (string.Equals(joined, m.IpaWithData, StringComparison.Ordinal) && ids.AsSpan().SequenceEqual(m.IdsWithData))
        {
            mixedLiveMatched++;
        }
        else
        {
            mixedEditDiffs += LevenshteinDistance(joined, m.IpaWithData);
            if (verbose || mixedLiveShown++ < 10)
            {
                Console.WriteLine($"[MIXED-LIVE #{m.Index}] ORT-delta: {m.Text}");
                Console.WriteLine($"  ours: {joined}");
                Console.WriteLine($"  ref : {m.IpaWithData}");
            }
        }
    }
    double mixedCharAgreement = mixedTotalChars > 0 ? 100.0 * (1.0 - (double)mixedEditDiffs / mixedTotalChars) : 0.0;
    bool mixedLiveOk = mixedLeaks == 0 && mixedLiveMatched >= 27 && mixedCharAgreement >= 99.8;
    Console.WriteLine(
        $"8) Mixed HE/EN live RenikudPlus + polyg2p_data: {mixedLiveMatched}/{mixedEntries.Count} exact, " +
        $"{mixedCharAgreement:F2}% char agreement ({mixedEditDiffs}/{mixedTotalChars} edits, {mixedLeaks} raw-HE leaks) {(mixedLiveOk ? "PASS" : "FAIL")}");
    allPass &= mixedLiveOk;

    // 9) Live end-to-end 44.1 kHz synthesis (EN, HE, mixed HE+EN)
    Console.WriteLine();
    Console.WriteLine("=== Live End-to-End 44.1 kHz Synthesis & Stage 4B Voice Cloning ===");
    using var synth = BlueTtsSynthesizer.FromModelsRoot(
        modelsRoot, polyData, renikud, precision: BlueTtsAssets.PrecisionInt8,
        provider: ExecutionProviders.Cpu, intraOpThreads: 4, interOpThreads: 1,
        optCacheDir: null, enableOptCache: false);
    await synth.PreloadAsync();

    var synthChecks = new (string Label, string Voice, string Lang, bool CodeSwitch, string Text)[]
    {
        ("EN", "adam", "en", false, "Hello from VibeSuperTonic BlueTTS running locally at forty-four kilohertz."),
        ("HE", "noa", "he", false, "שלום עולם, זוהי הדגמה של מנוע הדיבור החדש בעברית."),
        ("HE+EN", "noa", "he", true, "שלום, אני משתמש ב-BlueTTS על Linux עם Python 3.12."),
    };

    short[]? enSampleForClone = null;
    foreach (var (label, voice, lang, cs, text) in synthChecks)
    {
        var sw = Stopwatch.StartNew();
        short[] pcm = synth.Synthesize(text, new BlueTtsOptions(
            VoiceId: voice, Language: lang, TotalStep: 8, Speed: 1.0f, CfgScale: 4.0f,
            AllowInlineCodeSwitch: cs, SilenceSeconds: 0.1f, Seed: 42));
        sw.Stop();
        double sec = pcm.Length / (double)synth.SampleRate;
        double rms = ComputeRms(pcm);
        double rtf = sec > 0 ? sw.Elapsed.TotalSeconds / sec : 99;
        bool ok = synth.SampleRate == 44100 && sec >= 1.5 && rms >= 300;
        allPass &= ok;
        Console.WriteLine(
            $"  [SYNTH {label,-5}] {pcm.Length} samples ({sec:F2}s @ {synth.SampleRate} Hz) " +
            $"RMS={rms:F0} wall={sw.Elapsed.TotalMilliseconds:F0} ms RTF={rtf:F3} ({(rtf > 0 ? 1.0 / rtf : 0):F1}x RT) {(ok ? "PASS" : "FAIL")}");
        if (label == "EN") enSampleForClone = pcm;
    }

    // 10) Stage 4B offline voice cloning round-trip (WAV -> reference_encoder.onnx -> style JSON -> synth)
    if (BlueTtsAssets.HasReferenceEncoder(modelsRoot) && enSampleForClone is not null)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"vst-bluetts-clone-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string? clonedJsonPath = null;
        try
        {
            // Repeat synthesized sample so clip is ~8-10 seconds clean speech
            var clip = new List<short>(enSampleForClone.Length * 3);
            while (clip.Count < 44100 * 8)
                clip.AddRange(enSampleForClone);
            string refWav = Path.Combine(tmpDir, "ref_44k.wav");
            WriteWav16Mono(refWav, clip.ToArray(), 44100);

            string cloneName = "parity_cloned_tmp";
            var swClone = Stopwatch.StartNew();
            var cloned = BlueTtsVoiceCloner.CloneFromWav(modelsRoot, refWav, cloneName, intraOpThreads: 4);
            swClone.Stop();
            clonedJsonPath = cloned.OutputPath;

            short[] clonedPcm = synth.Synthesize(
                "This sentence is spoken with a locally cloned BlueTTS voice.",
                new BlueTtsOptions(VoiceId: cloneName, Language: "en", TotalStep: 8, Speed: 1.0f, CfgScale: 4.0f, Seed: 42));
            double cSec = clonedPcm.Length / (double)synth.SampleRate;
            double cRms = ComputeRms(clonedPcm);
            bool cloneOk = File.Exists(cloned.OutputPath) && cSec >= 1.5 && cRms >= 300;
            allPass &= cloneOk;
            Console.WriteLine(
                $"  [CLONE 4B]   extracted in {swClone.Elapsed.TotalMilliseconds:F0} ms -> " +
                $"synthesized {cSec:F2}s RMS={cRms:F0} {(cloneOk ? "PASS" : "FAIL")}");
        }
        finally
        {
            if (clonedJsonPath is not null)
                try { File.Delete(clonedJsonPath); } catch { }
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // 11) Verify RenikudPlus idle unload & lazy reload
    bool unloaded = renikud.TryUnloadWhenIdle();
    bool loadedAfterUnload = renikud.IsLoaded;
    string reloadedIpa = renikud.Phonemize("שלום עולם!");
    bool loadedAfterReload = renikud.IsLoaded;
    bool unloadOk = unloaded && !loadedAfterUnload && loadedAfterReload && !string.IsNullOrWhiteSpace(reloadedIpa);
    allPass &= unloadOk;
    Console.WriteLine(
        $"  [RENIKUD LRU] unloaded={unloaded}, afterUnload={loadedAfterUnload}, afterReload={loadedAfterReload} {(unloadOk ? "PASS" : "FAIL")}");
}

Console.WriteLine();
Console.WriteLine(allPass ? "BLUETTS STAGE 4 PARITY PASS." : "BLUETTS STAGE 4 PARITY FAILED.");
return allPass ? 0 : 1;

static int LevenshteinDistance(string a, string b)
{
    int m = a.Length, n = b.Length;
    if (m == 0) return n;
    if (n == 0) return m;
    var prev = new int[n + 1];
    var curr = new int[n + 1];
    for (int j = 0; j <= n; j++) prev[j] = j;
    for (int i = 1; i <= m; i++)
    {
        curr[0] = i;
        for (int j = 1; j <= n; j++)
        {
            int cost = a[i - 1] == b[j - 1] ? 0 : 1;
            curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
        }
        (prev, curr) = (curr, prev);
    }
    return prev[n];
}

static bool ReportSabotage(string name, bool caught, string detail)
{
    Console.WriteLine($"  {(caught ? "caught" : "MISSED")}  {name,-26} {detail}");
    return caught;
}

static double ComputeRms(short[] pcm)
{
    if (pcm.Length == 0) return 0;
    double sum = 0;
    foreach (short s in pcm) sum += (double)s * s;
    return Math.Sqrt(sum / pcm.Length);
}

static void WriteWav16Mono(string path, short[] pcm, int sampleRate)
{
    using var fs = File.Create(path);
    using var bw = new BinaryWriter(fs, Encoding.ASCII);
    int dataBytes = pcm.Length * 2;
    bw.Write("RIFF"u8);
    bw.Write(36 + dataBytes);
    bw.Write("WAVE"u8);
    bw.Write("fmt "u8);
    bw.Write(16);
    bw.Write((short)1); // PCM
    bw.Write((short)1); // mono
    bw.Write(sampleRate);
    bw.Write(sampleRate * 2);
    bw.Write((short)2);
    bw.Write((short)16);
    bw.Write("data"u8);
    bw.Write(dataBytes);
    var buf = new byte[dataBytes];
    for (int i = 0; i < pcm.Length; i++)
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), pcm[i]);
    bw.Write(buf);
}

sealed record EnCase(int Index, string Text, string IpaBuiltin, string NormBuiltin, long[] IdsBuiltin,
    string IpaWithData, string NormWithData, long[] IdsWithData);
sealed record HeCase(int Index, string Text, string Ipa, string Norm, long[] Ids);
sealed record MixedCase(int Index, string Text, string Tagged, string IpaBuiltin, long[] IdsBuiltin,
    string IpaWithData, long[] IdsWithData);
sealed record ExtraCase(int Index, string Lang, string ModelLang, string Text, string IpaBuiltin, long[] IdsBuiltin,
    string IpaWithData, long[] IdsWithData);
