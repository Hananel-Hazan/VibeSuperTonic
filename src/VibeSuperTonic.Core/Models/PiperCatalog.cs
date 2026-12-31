using System.Text.Json;
using System.Text.Json.Serialization;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;

namespace VibeSuperTonic.Core.Models;

/// <summary>
/// Shared on-disk filenames and folder for the Phonikud Hebrew ONNX diacritizer
/// (<c>models/phonikud/</c>). Single owner so installer, store, daemon, and
/// phonemizer never disagree on paths.
/// </summary>
public static class PhonikudAssets
{
    public const string DependencyId = "phonikud";
    public const string FolderName = "phonikud";
    public const string ModelFileName = "phonikud-1.0.int8.onnx";
    public const string TokenizerFileName = "tokenizer.json";
    public const int DefaultEstimatedRamMb = 640;

    public static string DirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName);

    public static string ModelPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, ModelFileName);

    public static string TokenizerPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, TokenizerFileName);

    public static bool IsInstalled(string modelsRoot) =>
        !string.IsNullOrWhiteSpace(modelsRoot)
        && File.Exists(ModelPathFor(modelsRoot))
        && File.Exists(TokenizerPathFor(modelsRoot));
}

/// <summary>
/// A shared model dependency referenced by one or more catalog voices (e.g.
/// <c>phonikud</c>'s shared <c>phonikud-1.0.int8.onnx</c> + <c>tokenizer.json</c>
/// downloaded once into <c>models/phonikud/</c>).
/// </summary>
public sealed class PiperSharedDependency
{
    [JsonPropertyName("id")]             public string Id { get; set; } = "";
    [JsonPropertyName("name")]           public string Name { get; set; } = "";
    [JsonPropertyName("folder")]         public string Folder { get; set; } = "";
    [JsonPropertyName("estimatedRamMb")] public int EstimatedRamMb { get; set; }
    [JsonPropertyName("licence")]        public PiperLicence Licence { get; set; } = new("", "", "");
    [JsonPropertyName("source")]         public PiperCatalogSource? Source { get; set; }
    [JsonPropertyName("files")]          public List<PiperCatalogFile> Files { get; set; } = new();

    [JsonIgnore]
    public long Bytes => Files.Sum(f => f.Bytes);
}

/// <summary>
/// One downloadable file of a voice. Deliberately the same five fields
/// <see cref="ManifestEntry"/> carries, because it becomes one.
/// </summary>
public sealed class PiperCatalogFile : CatalogFile
{
}

/// <summary>
/// A voice's licence, as its own <c>MODEL_CARD</c> stated it.
/// </summary>
public sealed record PiperLicence : CatalogLicence
{
    public PiperLicence() { }
    public PiperLicence(string name, string @class, string url) : base(name, @class, url) { }
}

/// <summary>The language a voice speaks. A Piper voice is exactly one.</summary>
public sealed record PiperCatalogLanguage(
    [property: JsonPropertyName("code")]    string Code,
    [property: JsonPropertyName("english")] string English,
    [property: JsonPropertyName("native")]  string Native,
    [property: JsonPropertyName("country")] string Country)
{
    /// <summary>"English (United States)" — what a language filter lists.</summary>
    public string Display()
    {
        if (string.IsNullOrWhiteSpace(Country)) return English;
        string country = string.Equals(Country, "Great Britain", StringComparison.OrdinalIgnoreCase)
            ? "United Kingdom"
            : Country;
        return $"{English} ({country})";
    }
}

/// <summary>One voice at one quality tier — the unit that is installed and removed.</summary>
public sealed class PiperCatalogVoice : ICatalogVoice
{
    [JsonPropertyName("id")]           public string Id { get; set; } = "";

    /// <summary>The voice's own name, shared across its tiers — "lessac", "thorsten".</summary>
    [JsonPropertyName("name")]         public string Name { get; set; } = "";

    [JsonPropertyName("language")]     public PiperCatalogLanguage Language { get; set; } = new("", "", "", "");

    /// <summary><c>high</c>, <c>medium</c>, <c>low</c>, <c>x_low</c>.</summary>
    [JsonPropertyName("quality")]      public string Quality { get; set; } = "";

    /// <summary>
    /// The voice's native rate, 16000 or 22050. A fact worth carrying in the
    /// catalog rather than reading from the config after download, because it is
    /// half of what makes a tier a choice — and because since P3 the sink follows
    /// the voice, so this is the rate the machine will actually play.
    /// </summary>
    [JsonPropertyName("sampleRate")]   public int SampleRate { get; set; }

    /// <summary>
    /// The espeak-ng voice this model was trained against — <c>en</c>, <c>nb</c>,
    /// <c>es-419</c>. Taken from the voice's own config by the generator, never
    /// derived from <see cref="Language"/>.
    ///
    /// <para><b>Three names, and they disagree.</b> The catalog's language code,
    /// the espeak voice and the dictionary file are related by nothing a rule can
    /// express: <c>no_NO</c> phonemises as <c>nb</c> and reads <c>no_dict</c>;
    /// <c>es_MX</c> is <c>es-419</c> and reads <c>es_dict</c>. A derived mapping
    /// would ask espeak for a voice that does not exist, or worse, for one that
    /// does and is wrong.</para>
    ///
    /// <para>What reads it: the Linux packer, which runs every one of these
    /// against the espeak data it is about to ship and refuses an archive where
    /// any of them phonemises to nothing. A missing dictionary is not an error in
    /// espeak-ng — it exits 0 and returns no phonemes.</para>
    /// </summary>
    [JsonPropertyName("espeakVoice")]  public string EspeakVoice { get; set; } = "";

    /// <summary>
    /// Phonemizer kind: <c>"espeak"</c> (default when omitted) or <c>"phonikud"</c>.
    /// Phonikud voices never invoke <c>espeak-ng</c>.
    /// </summary>
    [JsonPropertyName("phonemeType")]  public string PhonemeType { get; set; } = PiperVoiceConfig.EspeakPhonemeType;

    /// <summary>True when this catalog voice uses the Phonikud Hebrew phonemizer.</summary>
    [JsonIgnore]
    public bool IsPhonikud =>
        string.Equals(PhonemeType, PiperVoiceConfig.PhonikudPhonemeType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Optional ids of entries in <see cref="PiperCatalog.SharedDependencies"/> required by this voice.</summary>
    [JsonPropertyName("sharedDependencies")] public List<string> SharedDependencies { get; set; } = new();

    [JsonPropertyName("speakers")]     public int Speakers { get; set; } = 1;

    /// <summary>
    /// Speaker names ordered by id, so index N <b>is</b> <c>sid</c> N and a
    /// picker never carries the map around. Empty on a single-speaker voice,
    /// where the graph has no <c>sid</c> input at all.
    /// </summary>
    [JsonPropertyName("speakerNames")] public List<string> SpeakerNames { get; set; } = new();

    [JsonPropertyName("licence")]      public PiperLicence Licence { get; set; } = new("", "", "");

    /// <summary>The <c>.onnx</c> first, then its <c>.onnx.json</c>. The order is load-bearing — see <see cref="Files"/>.</summary>
    [JsonPropertyName("files")]        public List<PiperCatalogFile> Files { get; set; } = new();

    /// <summary>Total download, both files.</summary>
    [JsonIgnore]
    public long Bytes => Files.Sum(f => f.Bytes);

    /// <summary>Tier order for display and for "the highest available".</summary>
    [JsonIgnore]
    public int TierRank => Quality switch
    {
        "high" => 0,
        "medium" => 1,
        "low" => 2,
        "x_low" => 3,
        _ => 4,
    };

    /// <summary>"piper:en_US-ljspeech-high" — the qualified id for settings and the protocol.</summary>
    public VoiceId Qualified() => VoiceId.ForPiper(Id);

    /// <summary>"22 kHz · 114 MB" — the two numbers a tier choice is actually made on.</summary>
    public string SizeSummary() =>
        $"{SampleRate / 1000} kHz · {Bytes / (1024 * 1024)} MB";
}

/// <summary>
/// The curated, hash-pinned catalog of downloadable Piper voices —
/// <c>piper-voices.json</c>, generated by <c>build/gen-piper-catalog.py</c> and
/// shipped in the archive beside <c>models-manifest.json</c>.
///
/// <para><b>Not the live upstream index</b>, decided 2026-08-24. 142 voices is
/// not a dropdown, integrity would depend on an index we do not control, and a
/// curated list is the only version of this that can be reviewed — trap 7
/// requires reading each voice's <c>MODEL_CARD</c>, which is possible for
/// thirty-five and theatre for a thousand. 33 upstream voices state no usable
/// licence and are in no policy.</para>
///
/// <para><b>It ships no bytes and it is not a downloader.</b> Every voice arrives
/// through Core's own <see cref="ModelDownloader"/> — resume-free, mirrored,
/// hash-checked — which gets one caller more rather than a second
/// implementation. This type turns a catalog entry into the
/// <see cref="Manifest"/> that downloader already understands.</para>
/// </summary>
public sealed class PiperCatalog : CatalogBase<PiperCatalogVoice>
{
    public const string FileName = "piper-voices.json";

    [JsonPropertyName("source")]             public PiperCatalogSource? Source { get; set; }
    [JsonPropertyName("sharedDependencies")] public Dictionary<string, PiperSharedDependency> SharedDependencies { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static PiperCatalog? TryLoad(string baseDir) =>
        TryLoadCore(baseDir, FileName, PiperCatalogJsonContext.Default.PiperCatalog, Sanitised);

    /// <summary>Parse from a string. Same contract; used by tests and by the daemon's reply path.</summary>
    public static PiperCatalog? TryParse(string json) =>
        TryParseCore(json, PiperCatalogJsonContext.Default.PiperCatalog, Sanitised);

    private static PiperCatalog Sanitised(PiperCatalog c)
    {
        var cleanDeps = new Dictionary<string, PiperSharedDependency>(StringComparer.OrdinalIgnoreCase);
        if (c.SharedDependencies is not null)
        {
            foreach (var (key, dep) in c.SharedDependencies)
            {
                if (dep is null || string.IsNullOrWhiteSpace(key)) continue;
                if (!StorePath.IsSafeVoiceId(dep.Folder)) continue;
                if (dep.Files is null || dep.Files.Count == 0) continue;
                if (!dep.Files.All(f => f is not null && StorePath.IsSafeFileName(f.Name) && IsHttpOrHttpsUrl(f.Url)))
                    continue;
                foreach (var f in dep.Files)
                    f.Mirrors = SanitizeMirrors(f.Mirrors);
                if (string.IsNullOrWhiteSpace(dep.Id)) dep.Id = key;
                cleanDeps[key] = dep;
            }
        }
        c.SharedDependencies = cleanDeps;

        c.Voices = (c.Voices ?? [])
            .Where(v => v is not null
                        && StorePath.IsSafeVoiceId(v.Id)
                        && v.Files is { Count: > 0 }
                        && v.Files.All(f => f is not null && StorePath.IsSafeFileName(f.Name) && IsHttpOrHttpsUrl(f.Url))
                        && (v.SharedDependencies is null
                            || v.SharedDependencies.All(depId => !string.IsNullOrWhiteSpace(depId) && cleanDeps.ContainsKey(depId))))
            .ToList();
        foreach (var v in c.Voices)
        {
            foreach (var f in v.Files)
                f.Mirrors = SanitizeMirrors(f.Mirrors);
        }
        return c;
    }

    /// <summary>
    /// Every tier of one voice name in one language, best first. What the Voices
    /// tab lists under a single row: the default is the highest tier available,
    /// and the smaller ones stay one click away with their size and rate shown.
    /// </summary>
    public IReadOnlyList<PiperCatalogVoice> Tiers(PiperCatalogVoice voice) =>
        Voices
            .Where(v => v.Name == voice.Name && v.Language.Code == voice.Language.Code)
            .OrderBy(v => v.TierRank)
            .ToArray();

    /// <summary>
    /// The tier a person gets when they do not choose one — the highest
    /// available, per the decision of 2026-08-24. Resolves to <c>medium</c> for
    /// most languages, not because we chose it but because nothing better was
    /// trained.
    /// </summary>
    public PiperCatalogVoice? PreferredTier(string voiceName, string languageCode) =>
        Voices
            .Where(v => v.Name == voiceName && v.Language.Code == languageCode)
            .MinBy(v => v.TierRank);

    /// <summary>Distinct languages, ordered for a filter.</summary>
    public IReadOnlyList<PiperCatalogLanguage> Languages() =>
        Voices
            .GroupBy(v => v.Language.Code)
            .Select(g => g.First().Language)
            .OrderBy(l => l.English, StringComparer.CurrentCulture)
            .ToArray();

    /// <summary>
    /// Total bytes to download for <paramref name="voice"/>, including any
    /// required shared dependencies that are not already present under
    /// <paramref name="modelsRoot"/>.
    /// </summary>
    public long EstimatedDownloadBytes(PiperCatalogVoice voice, string? modelsRoot = null)
    {
        ArgumentNullException.ThrowIfNull(voice);
        long total = voice.Bytes;
        if (voice.SharedDependencies is not { Count: > 0 }) return total;

        foreach (string depId in voice.SharedDependencies)
        {
            if (!SharedDependencies.TryGetValue(depId, out var dep)) continue;
            total += SumMissingFileBytes(dep.Folder, dep.Files, modelsRoot);
        }
        return total;
    }

    /// <summary>
    /// Estimated resident RAM in MiB for <paramref name="voice"/>, including
    /// any shared phonemizer ONNX model (e.g. Phonikud INT8 ~640 MB + Piper ~200 MB).
    /// </summary>
    public int EstimatedRamMb(PiperCatalogVoice voice)
    {
        ArgumentNullException.ThrowIfNull(voice);
        int ram = EngineCapabilities.Piper.EstimatedRamMb();
        if (voice.SharedDependencies is { Count: > 0 })
        {
            foreach (string depId in voice.SharedDependencies)
            {
                if (SharedDependencies.TryGetValue(depId, out var dep) && dep.EstimatedRamMb > 0)
                    ram += dep.EstimatedRamMb;
            }
        }
        else if (voice.IsPhonikud)
        {
            ram += PhonikudAssets.DefaultEstimatedRamMb;
        }
        return ram;
    }

    public static Manifest ManifestFor(PiperCatalogVoice voice, string storeFolder) =>
        ManifestFor(voice, storeFolder, catalog: null);

    public static Manifest ManifestFor(PiperCatalogVoice voice, string storeFolder, PiperCatalog? catalog)
    {
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeFolder);
        if (!StorePath.IsSafeVoiceId(voice.Id))
            throw new ArgumentException($"'{voice.Id}' is not a safe voice id", nameof(voice));

        string id = voice.Id.Trim();
        foreach (var f in voice.Files)
        {
            if (!StorePath.IsSafeFileName(f.Name))
                throw new ArgumentException($"'{f.Name}' is not a safe catalog file name", nameof(voice));
        }

        var files = new List<ManifestEntry>();

        // Shared dependencies download BEFORE the voice's .onnx and .onnx.json so an
        // interrupted install never leaves an apparently-installed voice whose shared
        // phonemizer weights are missing.
        if (voice.SharedDependencies is { Count: > 0 })
        {
            foreach (string depId in voice.SharedDependencies)
            {
                if (catalog is null || !catalog.SharedDependencies.TryGetValue(depId, out var dep))
                    throw new InvalidOperationException(
                        $"Catalog voice '{voice.Id}' requires shared dependency '{depId}', which is missing from the catalog.");

                if (!StorePath.IsSafeVoiceId(dep.Folder))
                    throw new ArgumentException($"'{dep.Folder}' is not a safe shared dependency folder", nameof(catalog));

                foreach (var df in dep.Files)
                {
                    if (!StorePath.IsSafeFileName(df.Name))
                        throw new ArgumentException($"'{df.Name}' is not a safe shared dependency file name", nameof(catalog));

                    files.Add(new ManifestEntry
                    {
                        Path = $"{dep.Folder.Trim()}/{df.Name}",
                        Url = df.Url,
                        Mirrors = new List<string>(df.Mirrors),
                        Sha256 = df.Sha256,
                        Bytes = df.Bytes,
                    });
                }
            }
        }

        files.AddRange(voice.Files
            .OrderBy(f => f.Name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .Select(f => new ManifestEntry
            {
                // Forward slashes: Path.Combine on the far side handles both, and
                // a manifest path is a relative locator rather than a native path.
                Path = $"{storeFolder}/{id}/{f.Name}",
                Url = f.Url,
                Mirrors = new List<string>(f.Mirrors),
                Sha256 = f.Sha256,
                Bytes = f.Bytes,
            }));

        return new Manifest { Version = "1", Files = files };
    }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(PiperCatalog))]
internal partial class PiperCatalogJsonContext : JsonSerializerContext { }

/// <summary>Where the catalog came from, so a stale one is diagnosable.</summary>
public sealed class PiperCatalogSource : CatalogSource
{
    [JsonPropertyName("policy")]        public string Policy { get; set; } = "";
    [JsonPropertyName("policyClasses")] public List<string> PolicyClasses { get; set; } = new();
}
