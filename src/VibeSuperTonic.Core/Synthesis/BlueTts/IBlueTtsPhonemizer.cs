namespace VibeSuperTonic.Core.Synthesis.BlueTts;

/// <summary>
/// Non-Hebrew G2P frontend for BlueTTS V3 (<c>en</c>, <c>es</c>, <c>es-419</c>,
/// <c>it</c>, <c>de</c>, <c>ru</c>), backed in production by the Apache-2.0
/// <see cref="Polyg2pLibrary"/> Rust C-ABI library.
/// </summary>
public interface IBlueTtsNonHebrewPhonemizer : IDisposable
{
    /// <summary>Convert plain text in <paramref name="lang"/> to IPA.</summary>
    string Phonemize(string text, string lang);
}

/// <summary>
/// Lazy-loaded, idle-unloadable Hebrew G2P frontend for BlueTTS V3, backed in
/// production by <c>RenikudPlusPhonemizer</c> (<c>notmax123/RenikudPlus</c>,
/// Apache-2.0).
/// </summary>
public interface IBlueTtsHebrewPhonemizer : IDisposable
{
    /// <summary>True when the ONNX Hebrew frontend is currently resident in memory.</summary>
    bool IsLoaded { get; }

    /// <summary>Estimated resident RAM in MiB (0 when unloaded).</summary>
    int ResidentRamMb { get; }

    /// <summary>Convert Hebrew text to IPA (lazy-loading ONNX weights on first call).</summary>
    string Phonemize(string text, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unload the resident ONNX session when idle, re-checking <paramref name="canUnload"/>
    /// atomically under the phonemizer's state lock.
    /// </summary>
    bool TryUnloadWhenIdle(Func<bool>? canUnload = null);
}
