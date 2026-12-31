using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace VibeSuperTonic.Core.Models;

/// <summary>Minimal voice identity contract shared by all downloadable engine catalogs.</summary>
public interface ICatalogVoice
{
    string Id { get; }
}

/// <summary>One downloadable, SHA-256-pinned file in an engine catalog.</summary>
public class CatalogFile
{
    [JsonPropertyName("name")]    public string Name { get; set; } = "";
    [JsonPropertyName("url")]     public string Url { get; set; } = "";
    [JsonPropertyName("mirrors")] public List<string> Mirrors { get; set; } = new();
    [JsonPropertyName("sha256")]  public string Sha256 { get; set; } = "";
    [JsonPropertyName("bytes")]   public long Bytes { get; set; }
}

/// <summary>Voice or shared-pack licence metadata presented to the user before download.</summary>
public record CatalogLicence
{
    [JsonPropertyName("name")]  public string Name { get; init; } = "";
    [JsonPropertyName("class")] public string Class { get; init; } = "";
    [JsonPropertyName("url")]   public string Url { get; init; } = "";

    public CatalogLicence() { }

    public CatalogLicence(string name, string @class, string url)
    {
        Name = name;
        Class = @class;
        Url = url;
    }

    /// <summary>True when the terms restrict commercial use (<c>class == "nc"</c>).</summary>
    [JsonIgnore]
    public bool IsNonCommercial =>
        string.Equals(Class, "nc", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when reuse requires crediting the dataset/author.</summary>
    [JsonIgnore]
    public bool RequiresAttribution =>
        string.Equals(Class, "by", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Class, "by-sa", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Class, "apache", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Class, "nc", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Common upstream provenance fields across engine catalogs.</summary>
public class CatalogSource
{
    [JsonPropertyName("repo")]      public string Repo { get; set; } = "";
    [JsonPropertyName("revision")]  public string Revision { get; set; } = "";
    [JsonPropertyName("generated")] public string Generated { get; set; } = "";
}

/// <summary>
/// Shared NativeAOT-safe deserialization, lookup, URL-sanitization, and byte-estimation
/// primitives for all curated voice catalogs (<c>*-voices.json</c>).
/// </summary>
public abstract class CatalogBase<TVoice> where TVoice : class, ICatalogVoice
{
    [JsonPropertyName("version")] public string Version { get; set; } = "1";
    [JsonPropertyName("voices")]  public List<TVoice> Voices { get; set; } = new();

    /// <summary>Find a voice entry by id (case-insensitive), or <c>null</c>.</summary>
    public virtual TVoice? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string needle = id.Trim();
        return Voices.FirstOrDefault(v => string.Equals(v.Id, needle, StringComparison.OrdinalIgnoreCase));
    }

    protected static TCatalog? TryLoadCore<TCatalog>(
        string baseDir,
        string fileName,
        JsonTypeInfo<TCatalog> jsonTypeInfo,
        Func<TCatalog, TCatalog> sanitize)
        where TCatalog : CatalogBase<TVoice>
    {
        if (string.IsNullOrWhiteSpace(baseDir)) return null;
        string path = Path.Combine(baseDir, fileName);
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = File.OpenRead(path);
            var loaded = JsonSerializer.Deserialize(fs, jsonTypeInfo);
            return loaded is null ? null : sanitize(loaded);
        }
        catch { return null; }
    }

    protected static TCatalog? TryParseCore<TCatalog>(
        string json,
        JsonTypeInfo<TCatalog> jsonTypeInfo,
        Func<TCatalog, TCatalog> sanitize)
        where TCatalog : CatalogBase<TVoice>
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var loaded = JsonSerializer.Deserialize(json, jsonTypeInfo);
            return loaded is null ? null : sanitize(loaded);
        }
        catch { return null; }
    }

    public static bool IsHttpOrHttpsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    public static List<string> SanitizeMirrors(IEnumerable<string>? mirrors) =>
        mirrors?.Where(IsHttpOrHttpsUrl).ToList() ?? [];

    public static long SumMissingBytes(IEnumerable<ManifestEntry> entries, string? modelsRoot)
    {
        long total = 0;
        foreach (var entry in entries)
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

    public static long SumMissingFileBytes(
        string folder,
        IEnumerable<CatalogFile> files,
        string? modelsRoot)
    {
        long total = 0;
        foreach (var f in files)
        {
            if (!string.IsNullOrWhiteSpace(modelsRoot)
                && StorePath.Under(modelsRoot, $"{folder}/{f.Name}") is { } existing
                && File.Exists(existing)
                && (f.Bytes <= 0 || new FileInfo(existing).Length == f.Bytes))
            {
                continue;
            }
            total += f.Bytes;
        }
        return total;
    }
}
