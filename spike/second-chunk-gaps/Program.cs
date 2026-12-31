// Item 84: does capping the second chunk, relative to the lead, remove the gaps?
// usage: Gaps <modelsRoot> <voice> <steps> <corpus> <out.csv> [paragraphLimit]
// For each paragraph and each variant, renders the chunks in order exactly as the
// session would (Supertonic on CPU, the shipped defaults: 200/100, lead 64, model
// speed 1.05, no stretch) and records each chunk's render time and audio length.
// Gaps are computed afterwards by gaps.py from the session's depth-1 queue.
using System.Diagnostics;
using System.Globalization;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Onnx.Shared.Supertonic;

var (root, voice) = (args[0], args[1]);
int steps = int.Parse(args[2]);
var paras = File.ReadAllLines(args[3]).Where(l => l.Trim().Length > 0).ToArray();
if (args.Length > 5 && args[4] != "listen") paras = paras.Take(int.Parse(args[5])).ToArray();
const int Max = 200, Min = 100, Lead = 64;
string[] caps = ["today", "punct3"];

using var synth = new SupertonicSynthesizer(root, ExecutionProviders.Cpu, 4, 1);
var opts = new SupertonicOptions(voice, "en", steps, 1.05f, 0.3f);
int sr = synth.SampleRate;
for (int w = 0; w < 3; w++) synth.Synthesize("Warming up the model before anything is timed.", opts);

if (args[4] == "listen")
{
    // Same paragraph twice, today's chunks and clause3's, joined with the
    // daemon's 200 ms between chunks, for every paragraph clause3 changes.
    string dir = args[5]; Directory.CreateDirectory(dir);
    using var index = new StreamWriter(Path.Combine(dir, "index.txt"));
    short[] gap = new short[sr / 5];
    int n = 0;
    for (int p = 0; p < paras.Length; p++)
    {
        var today = Variant(paras[p], "today"); var cut = Variant(paras[p], "punct3");
        if (today.SequenceEqual(cut)) continue;
        n++;
        // a: today. b: punct3, the cut's edge silences trimmed to 150 ms each.
        // c: as b, and every sentence boundary trimmed to 250 ms a side, no 200 ms.
        foreach (var (name, chunks) in new[] { ("a-today", today), ("b-punct3", cut), ("c-punct3-tight", cut) })
        {
            var pcms = chunks.Select(c => synth.Synthesize(c, opts)).ToList();
            var all = new List<short>();
            for (int i = 0; i < pcms.Count; i++)
            {
                short[] x = pcms[i];
                bool cutBefore = name != "a-today" && i == 2, cutAfter = name != "a-today" && i == 1;
                bool tight = name == "c-punct3-tight";
                int keepLead = cutBefore ? sr * 15 / 100 : tight && i > 0 ? sr / 4 : int.MaxValue;
                int keepTrail = cutAfter ? sr * 15 / 100 : tight && i < pcms.Count - 1 ? sr / 4 : int.MaxValue;
                x = Trim(x, keepLead, keepTrail);
                if (i > 0 && !cutBefore && !tight) all.AddRange(gap);
                all.AddRange(x);
            }
            WriteWav(Path.Combine(dir, $"{n:D2}-{name}.wav"), all.ToArray(), sr);
            index.WriteLine($"{n:D2}-{name}: {string.Join("  ||  ", chunks)}");
        }
        index.WriteLine();
        Console.Error.WriteLine($"paragraph {p + 1}: pair {n}");
    }
    return;
}

using var csv = new StreamWriter(args[4]);
csv.WriteLine("para,cap,chunk,chars,render_ms,play_ms,lead_sil_ms,trail_sil_ms");
for (int p = 0; p < paras.Length; p++)
foreach (string cap in caps)
{
    var chunks = Variant(paras[p], cap);
    for (int i = 0; i < chunks.Count; i++)
    {
        var sw = Stopwatch.StartNew();
        short[] pcm = synth.Synthesize(chunks[i], opts);
        double ms = sw.Elapsed.TotalMilliseconds;
        csv.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{p},{cap},{i},{chunks[i].Length},{ms:F1},{pcm.Length * 1000.0 / sr:F1},{EdgeMs(pcm, sr, true):F0},{EdgeMs(pcm, sr, false):F0}"));
    }
    csv.Flush();
    Console.Error.WriteLine($"para {p + 1}/{paras.Length} cap {cap}: {chunks.Count} chunks, lengths {string.Join(" ", chunks.Select(c => c.Length))}");
}

// today:   the shipped chunker.
// sentN:   the lead kept, the rest chunked again with its first chunk capped at
//          N x the lead's length at sentence boundaries (the lead's own rule; a
//          single long sentence comes back whole).
// clauseN: the lead kept, and a second chunk longer than N x the lead (at least
//          80, the chunker's floor for a maximum) cut at its best soft boundary
//          (punctuation, else a space) by the chunker's long-sentence splitter;
//          everything after it chunked as usual.
static List<string> Variant(string text, string cap)
{
    if (cap == "punct3") return Punct(text, 3);
    var b = SentenceChunker.Chunk(text, Max, Min, Lead).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
    if (cap == "today" || b.Count < 2) return b;
    int n = cap[^1] - '0';
    int limit = (int)Math.Round(n * (double)b[0].Length);
    if (cap.StartsWith("sent"))
        return [b[0], .. SentenceChunker.Chunk(string.Join(" ", b.Skip(1)), Max, Min, limit)
            .Where(c => !string.IsNullOrWhiteSpace(c))];
    limit = Math.Max(limit, SentenceChunker.MinAllowedMaxChars);
    if (b[1].Length <= limit) return b;
    var pieces = SentenceChunker.Chunk(b[1], limit, 0, 0);
    string tail = string.Join(" ", pieces.Skip(1).Concat(b.Skip(2)));
    return [b[0], pieces[0], .. SentenceChunker.Chunk(tail, Max, Min, 0).Where(c => !string.IsNullOrWhiteSpace(c))];
}

static void WriteWav(string path, short[] pcm, int sr)
{
    using var bw = new BinaryWriter(File.Create(path));
    int bytes = pcm.Length * 2;
    bw.Write("RIFF"u8); bw.Write(36 + bytes); bw.Write("WAVE"u8);
    bw.Write("fmt "u8); bw.Write(16); bw.Write((short)1); bw.Write((short)1);
    bw.Write(sr); bw.Write(sr * 2); bw.Write((short)2); bw.Write((short)16);
    bw.Write("data"u8); bw.Write(bytes);
    foreach (var x in pcm) bw.Write(x);
}

// punctN: the lead kept; a second chunk longer than N x the lead (at least 80)
// is cut after the last comma, semicolon, colon or dash that leaves a first
// piece between the lead's length and the limit. No such mark: left whole.
static List<string> Punct(string text, int n)
{
    var b = SentenceChunker.Chunk(text, Max, Min, Lead).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
    if (b.Count < 2) return b;
    int limit = Math.Max((int)Math.Round(n * (double)b[0].Length), SentenceChunker.MinAllowedMaxChars);
    string second = b[1];
    if (second.Length <= limit) return b;
    int lo = Math.Max(b[0].Length, 20), cutAt = -1;
    for (int i = Math.Min(limit, second.Length - 2); i >= lo; i--)
    {
        char ch = second[i];
        bool mark = ch is ',' or ';' or ':' or '\u2014' or '\u2013';
        if (!mark && ch == '"' && i > 0 && second[i - 1] == ',') mark = true;   // ...", which
        if (mark && i + 1 < second.Length && char.IsWhiteSpace(second[i + 1])) { cutAt = i + 1; break; }
        if ((ch == '\u2014' || ch == '\u2013') && i > 0 && char.IsWhiteSpace(second[i - 1])) { cutAt = i + 1; break; }
    }
    if (cutAt < 0) return b;
    string first = second[..cutAt].Trim(), rest = second[cutAt..].Trim();
    var tail = SentenceChunker.Chunk(string.Join(" ", new[] { rest }.Concat(b.Skip(2))), Max, Min, 0)
        .Where(c => !string.IsNullOrWhiteSpace(c));
    return [b[0], first, .. tail];
}

// Leading and trailing silence (10 ms frames under -40 dBFS) cut down to at most
// keepLead / keepTrail samples; int.MaxValue leaves that side alone.
static short[] Trim(short[] x, int keepLead, int keepTrail)
{
    const int F = 441;
    bool Quiet(int f) { double e = 0; for (int i = f * F; i < Math.Min(x.Length, (f + 1) * F); i++) e += (double)x[i] * x[i]; return Math.Sqrt(e / F) / 32768 < 0.01; }
    int frames = x.Length / F, lo = 0, hi = frames;
    while (lo < frames && Quiet(lo)) lo++;
    while (hi > lo && Quiet(hi - 1)) hi--;
    int start = keepLead == int.MaxValue ? 0 : Math.Max(0, lo * F - keepLead);
    int end = keepTrail == int.MaxValue ? x.Length : Math.Min(x.Length, hi * F + keepTrail);
    return x[start..end];
}

static double EdgeMs(short[] x, int sr, bool leading)
{
    var t = Trim(x, leading ? 0 : int.MaxValue, leading ? int.MaxValue : 0);
    return (x.Length - t.Length) * 1000.0 / sr;
}
