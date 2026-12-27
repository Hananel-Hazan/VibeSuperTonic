using System.Text.Json;
using System.Text.Json.Serialization;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;

namespace VibeSuperTonic.Core.Models;

/// <summary>
/// Single owner for Kokoro 82M on-disk paths under <c>models/kokoro/</c>:
/// <code>
///   models/kokoro/model.onnx             (FP32, 311 MB — 64-bit default)
///   models/kokoro/model_quantized.onnx   (INT8,  88 MB — 32-bit x86 / low-RAM)
///   models/kokoro/voices/&lt;voiceId&gt;.bin   (~0.5 MB per voice)
///   models/kokoro/lexicons/&lt;file&gt;        (optional EN gold dicts + required ZH/JA lexicons)
/// </code>
/// Matches Stage 0B expectations in <c>HostConfig</c>, <c>ModelSet</c>, and <c>SpeechD</c>.
/// </summary>
public static class KokoroAssets
{
    public const string StoreFolderName = "kokoro";
    public const string VoicesFolderName = "voices";
    public const string LexiconsFolderName = "lexicons";

    public const string Fp32ModelFileName = "model.onnx";
    public const string Int8ModelFileName = "model_quantized.onnx";

    public static string DirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, StoreFolderName);

    public static string VoicesDirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, StoreFolderName, VoicesFolderName);

    public static string LexiconsDirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, StoreFolderName, LexiconsFolderName);

    /// <summary>Canonical ONNX filename for <paramref name="precision"/> (<c>fp32</c> or <c>int8</c>).</summary>
    public static string ModelFileNameFor(string? precision)
    {
        string resolved = EngineCapabilities.Kokoro.ResolvePrecision(precision);
        return string.Equals(resolved, EngineCapabilities.PrecisionInt8, StringComparison.OrdinalIgnoreCase)
            ? Int8ModelFileName
            : Fp32ModelFileName;
    }

    public static string ModelPathFor(string modelsRoot, string? precision = null) =>
        Path.Combine(DirectoryFor(modelsRoot), ModelFileNameFor(precision));

    /// <summary>Resolve a safe <c>models/kokoro/voices/&lt;voiceId&gt;.bin</c> path, or null on unsafe id.</summary>
    public static string? VoicePathFor(string modelsRoot, string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot) || !StorePath.IsSafeVoiceId(voiceId))
            return null;
        return StorePath.Under(VoicesDirectoryFor(modelsRoot), voiceId!.Trim() + ".bin");
    }

    /// <summary>True when either the requested precision (or any Kokoro ONNX model if null) exists on disk.</summary>
    public static bool HasModelOnDisk(string modelsRoot, string? precision = null)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot)) return false;
        if (!string.IsNullOrWhiteSpace(precision)
            && !string.Equals(precision.Trim(), EngineCapabilities.PrecisionAuto, StringComparison.OrdinalIgnoreCase))
        {
            return File.Exists(ModelPathFor(modelsRoot, precision));
        }

        string dir = DirectoryFor(modelsRoot);
        return File.Exists(Path.Combine(dir, Fp32ModelFileName))
               || File.Exists(Path.Combine(dir, Int8ModelFileName));
    }

    /// <summary>
    /// Resolve the best available installed Kokoro ONNX model for <paramref name="precision"/>:
    /// prefers the resolved precision's exact file, falling back to the alternate precision if installed.
    /// </summary>
    public static (string Path, string Precision)? ResolveInstalledModel(string modelsRoot, string? precision = null)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot)) return null;
        string want = EngineCapabilities.Kokoro.ResolvePrecision(precision);
        string primaryPath = ModelPathFor(modelsRoot, want);
        if (File.Exists(primaryPath))
            return (primaryPath, want);

        string alt = string.Equals(want, EngineCapabilities.PrecisionInt8, StringComparison.OrdinalIgnoreCase)
            ? EngineCapabilities.PrecisionFp32
            : EngineCapabilities.PrecisionInt8;
        string altPath = ModelPathFor(modelsRoot, alt);
        if (File.Exists(altPath))
            return (altPath, alt);

        return null;
    }
}

public sealed class KokoroCatalogSource
{
    [JsonPropertyName("repo")]           public string Repo { get; set; } = "";
    [JsonPropertyName("revision")]       public string Revision { get; set; } = "";
    [JsonPropertyName("mirrorRepo")]     public string MirrorRepo { get; set; } = "";
    [JsonPropertyName("mirrorRevision")] public string MirrorRevision { get; set; } = "";
    [JsonPropertyName("generated")]      public string Generated { get; set; } = "";
    [JsonPropertyName("licence")]        public string Licence { get; set; } = "";
}

public sealed class KokoroCatalogModel
{
    [JsonPropertyName("id")]             public string Id { get; set; } = "";
    [JsonPropertyName("name")]           public string Name { get; set; } = "";
    [JsonPropertyName("fileName")]       public string FileName { get; set; } = "";
    [JsonPropertyName("url")]            public string Url { get; set; } = "";
    [JsonPropertyName("mirrors")]        public List<string> Mirrors { get; set; } = new();
    [JsonPropertyName("sha256")]         public string Sha256 { get; set; } = "";
    [JsonPropertyName("bytes")]          public long Bytes { get; set; }
    [JsonPropertyName("estimatedRamMb")] public int EstimatedRamMb { get; set; }
    [JsonPropertyName("licence")]        public PiperLicence Licence { get; set; } = new("", "", "");
}

public sealed class KokoroCatalogLexicon
{
    [JsonPropertyName("id")]       public string Id { get; set; } = "";
    [JsonPropertyName("name")]     public string Name { get; set; } = "";
    [JsonPropertyName("language")] public string Language { get; set; } = "";
    [JsonPropertyName("required")] public bool Required { get; set; }
    [JsonPropertyName("licence")]  public PiperLicence Licence { get; set; } = new("", "", "");
    [JsonPropertyName("files")]    public List<PiperCatalogFile> Files { get; set; } = new();

    [JsonIgnore]
    public long Bytes => Files.Sum(f => f.Bytes);
}

public sealed record KokoroCatalogLanguage(
    [property: JsonPropertyName("code")]    string Code,
    [property: JsonPropertyName("kokoro")]  string Kokoro,
    [property: JsonPropertyName("english")] string English,
    [property: JsonPropertyName("native")]  string Native,
    [property: JsonPropertyName("country")] string Country)
{
    public string Display()
    {
        if (string.IsNullOrWhiteSpace(Country)) return English;
        string country = string.Equals(Country, "Great Britain", StringComparison.OrdinalIgnoreCase)
            ? "United Kingdom"
            : Country;
        return $"{English} ({country})";
    }
}

public sealed class KokoroCatalogVoice
{
    public const string EspeakPhonemizer = "espeak";
    public const string CjkDictPhonemizer = "cjk-dict";

    [JsonPropertyName("id")]          public string Id { get; set; } = "";
    [JsonPropertyName("name")]        public string Name { get; set; } = "";
    [JsonPropertyName("gender")]      public string Gender { get; set; } = "";
    [JsonPropertyName("language")]    public KokoroCatalogLanguage Language { get; set; } = new("", "", "", "", "");
    [JsonPropertyName("phonemizer")]  public string Phonemizer { get; set; } = EspeakPhonemizer;
    [JsonPropertyName("espeakVoice")] public string EspeakVoice { get; set; } = "";
    [JsonPropertyName("lexicon")]     public string Lexicon { get; set; } = "";
    [JsonPropertyName("grade")]       public string Grade { get; set; } = "";
    [JsonPropertyName("sampleRate")]  public int SampleRate { get; set; } = KokoroVocab.SampleRate;
    [JsonPropertyName("licence")]     public PiperLicence Licence { get; set; } = new("", "", "");
    [JsonPropertyName("file")]        public PiperCatalogFile File { get; set; } = new();

    [JsonIgnore]
    public bool IsCjk =>
        string.Equals(Phonemizer, CjkDictPhonemizer, StringComparison.OrdinalIgnoreCase)
        || KokoroVocab.IsCjkLanguage(Language.Kokoro);

    public VoiceId Qualified() => VoiceId.ForKokoro(Id);
}

/// <summary>
/// Curated, SHA-256-pinned Kokoro 82M (timestamped) voice, model, and lexicon catalog
/// (<c>kokoro-voices.json</c>). Bridges directly to Core's <see cref="ModelDownloader"/>.
/// </summary>
public sealed class KokoroCatalog
{
    public const string FileName = "kokoro-voices.json";

    [JsonPropertyName("version")]  public string Version { get; set; } = "1";
    [JsonPropertyName("source")]   public KokoroCatalogSource? Source { get; set; }
    [JsonPropertyName("models")]   public Dictionary<string, KokoroCatalogModel> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("lexicons")] public Dictionary<string, KokoroCatalogLexicon> Lexicons { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("voices")]   public List<KokoroCatalogVoice> Voices { get; set; } = new();

    public static KokoroCatalog? TryLoad(string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir)) return null;
        string path = Path.Combine(baseDir, FileName);
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = File.OpenRead(path);
            var loaded = JsonSerializer.Deserialize(fs, KokoroCatalogJsonContext.Default.KokoroCatalog);
            return loaded is null ? null : Sanitised(loaded);
        }
        catch { return null; }
    }

    public static KokoroCatalog? TryParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var loaded = JsonSerializer.Deserialize(json, KokoroCatalogJsonContext.Default.KokoroCatalog);
            return loaded is null ? null : Sanitised(loaded);
        }
        catch { return null; }
    }

    public KokoroCatalogVoice? Find(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : Voices.FirstOrDefault(v => string.Equals(v.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    public KokoroCatalogModel? ModelFor(string? precision = null)
    {
        string key = EngineCapabilities.Kokoro.ResolvePrecision(precision);
        if (Models.TryGetValue(key, out var m)) return m;
        return Models.Values.FirstOrDefault();
    }

    public IReadOnlyList<KokoroCatalogLanguage> Languages() =>
        Voices
            .GroupBy(v => v.Language.Kokoro, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().Language)
            .OrderBy(l => l.English, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Country, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// Total download bytes for <paramref name="voice"/> at <paramref name="precision"/>,
    /// subtracting any shared model or lexicon files already present on disk with matching length.
    /// </summary>
    public long EstimatedDownloadBytes(
        KokoroCatalogVoice voice,
        string? precision = null,
        string? modelsRoot = null,
        bool includeOptionalLexicon = false)
    {
        ArgumentNullException.ThrowIfNull(voice);
        var manifest = ManifestFor(voice, precision, includeOptionalLexicon);
        long total = 0;
        foreach (var entry in manifest.Files)
        {
            if (!string.IsNullOrWhiteSpace(modelsRoot)
                && StorePath.Under(modelsRoot, entry.Path) is { } existing
                && File.Exists(existing)
                && (entry.Bytes <= 0 || new FileInfo(existing).Length == entry.Bytes))
            {
                continue;
            }
            total += entry.Bytes;
        }
        return total;
    }

    /// <summary>
    /// Build a <see cref="Manifest"/> rooted at <c>models/</c> for downloading
    /// <paramref name="voice"/>.
    ///
    /// <para>Ordering is load-bearing: shared ONNX weights first, then any required
    /// (or requested optional) lexicon files, and the voice <c>.bin</c> LAST — so
    /// an interrupted install never leaves a visible voice missing its model or lexicon.</para>
    /// </summary>
    public Manifest ManifestFor(
        KokoroCatalogVoice voice,
        string? precision = null,
        bool includeOptionalLexicon = false)
    {
        ArgumentNullException.ThrowIfNull(voice);
        if (!StorePath.IsSafeVoiceId(voice.Id))
            throw new ArgumentException($"'{voice.Id}' is not a safe Kokoro voice id.", nameof(voice));
        if (voice.File is null || !StorePath.IsSafeFileName(voice.File.Name))
            throw new ArgumentException($"'{voice.File?.Name}' is not a safe Kokoro voice filename.", nameof(voice));

        string resolvedPrecision = EngineCapabilities.Kokoro.ResolvePrecision(precision);
        if (!Models.TryGetValue(resolvedPrecision, out var model))
            throw new InvalidOperationException(
                $"Kokoro catalog does not define model precision '{resolvedPrecision}'.");
        if (!StorePath.IsSafeFileName(model.FileName))
            throw new ArgumentException($"'{model.FileName}' is not a safe model filename.");

        var files = new List<ManifestEntry>
        {
            new()
            {
                Path = $"{KokoroAssets.StoreFolderName}/{model.FileName}",
                Url = model.Url,
                Mirrors = new List<string>(model.Mirrors),
                Sha256 = model.Sha256,
                Bytes = model.Bytes,
            },
        };

        if (!string.IsNullOrWhiteSpace(voice.Lexicon))
        {
            if (!Lexicons.TryGetValue(voice.Lexicon, out var lex))
                throw new InvalidOperationException(
                    $"Kokoro voice '{voice.Id}' references unknown lexicon '{voice.Lexicon}'.");

            if (lex.Required || voice.IsCjk || includeOptionalLexicon)
            {
                foreach (var lf in lex.Files)
                {
                    if (!StorePath.IsSafeFileName(lf.Name))
                        throw new ArgumentException($"'{lf.Name}' is not a safe lexicon filename.");

                    files.Add(new ManifestEntry
                    {
                        Path = $"{KokoroAssets.StoreFolderName}/{KokoroAssets.LexiconsFolderName}/{lf.Name}",
                        Url = lf.Url,
                        Mirrors = new List<string>(lf.Mirrors),
                        Sha256 = lf.Sha256,
                        Bytes = lf.Bytes,
                    });
                }
            }
        }

        // Voice .bin LAST so IsInstalled only flips true once model + lexicons are verified.
        files.Add(new ManifestEntry
        {
            Path = $"{KokoroAssets.StoreFolderName}/{KokoroAssets.VoicesFolderName}/{voice.File.Name}",
            Url = voice.File.Url,
            Mirrors = new List<string>(voice.File.Mirrors),
            Sha256 = voice.File.Sha256,
            Bytes = voice.File.Bytes,
        });

        return new Manifest { Version = "1", Files = files };
    }

    private static bool IsHttpOrHttpsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    private static KokoroCatalog Sanitised(KokoroCatalog c)
    {
        var cleanModels = new Dictionary<string, KokoroCatalogModel>(StringComparer.OrdinalIgnoreCase);
        if (c.Models is not null)
        {
            foreach (var (key, m) in c.Models)
            {
                if (m is null || string.IsNullOrWhiteSpace(key)) continue;
                if (!StorePath.IsSafeFileName(m.FileName) || !IsHttpOrHttpsUrl(m.Url)) continue;
                m.Mirrors = m.Mirrors?.Where(IsHttpOrHttpsUrl).ToList() ?? [];
                if (string.IsNullOrWhiteSpace(m.Id)) m.Id = key;
                cleanModels[key] = m;
            }
        }
        c.Models = cleanModels;

        var cleanLexicons = new Dictionary<string, KokoroCatalogLexicon>(StringComparer.OrdinalIgnoreCase);
        if (c.Lexicons is not null)
        {
            foreach (var (key, lex) in c.Lexicons)
            {
                if (lex is null || string.IsNullOrWhiteSpace(key)) continue;
                if (lex.Files is not { Count: > 0 }) continue;
                if (!lex.Files.All(f => f is not null && StorePath.IsSafeFileName(f.Name) && IsHttpOrHttpsUrl(f.Url)))
                    continue;
                foreach (var f in lex.Files)
                    f.Mirrors = f.Mirrors?.Where(IsHttpOrHttpsUrl).ToList() ?? [];
                if (string.IsNullOrWhiteSpace(lex.Id)) lex.Id = key;
                cleanLexicons[key] = lex;
            }
        }
        c.Lexicons = cleanLexicons;

        c.Voices = (c.Voices ?? [])
            .Where(v =>
            {
                if (v is null || !StorePath.IsSafeVoiceId(v.Id)) return false;
                if (v.File is null || !StorePath.IsSafeFileName(v.File.Name) || !IsHttpOrHttpsUrl(v.File.Url)) return false;
                if (!string.Equals(v.File.Name, v.Id.Trim() + ".bin", StringComparison.OrdinalIgnoreCase)) return false;
                if (!string.IsNullOrWhiteSpace(v.Lexicon) && !cleanLexicons.ContainsKey(v.Lexicon)) return false;

                // Enforce CJK non-espeak invariant even against tampered/hand-edited catalogs.
                bool isCjk = KokoroVocab.IsCjkLanguage(v.Language?.Kokoro);
                if (isCjk && (!string.IsNullOrWhiteSpace(v.EspeakVoice)
                              || string.Equals(v.Phonemizer, KokoroCatalogVoice.EspeakPhonemizer, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
                return true;
            })
            .ToList();

        foreach (var v in c.Voices)
            v.File.Mirrors = v.File.Mirrors?.Where(IsHttpOrHttpsUrl).ToList() ?? [];

        return c;
    }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(KokoroCatalog))]
internal partial class KokoroCatalogJsonContext : JsonSerializerContext { }
