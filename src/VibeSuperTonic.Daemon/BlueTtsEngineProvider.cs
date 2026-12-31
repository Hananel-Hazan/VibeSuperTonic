using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// <see cref="IEngineProvider"/> adapter for BlueTTS V3 (44.1 kHz, multilingual
/// EN/HE/ES/IT/DE/RU + inline HE/EN code-switching + Stage 4B local cloned voices).
///
/// <para>Maps all built-in and local cloned BlueTTS voices onto one shared resident
/// slot per precision (<c>"bluetts:int8"</c> default or optional <c>"bluetts:fp32"</c>),
/// and wires the lazy-loaded <see cref="IBlueTtsHebrewPhonemizer"/> (<c>RenikudPlus</c>)
/// into <see cref="EngineRegistry"/>'s external-resource LRU and idle-unload hooks.</para>
/// </summary>
public sealed class BlueTtsEngineProvider : IEngineProvider
{
    public const string RenikudExternalName = "bluetts-renikud";

    private readonly BlueTtsVoiceStore _store;
    private readonly Func<string, ISynthesizer> _buildBlueTts;
    private readonly Func<string, string, int, int, ISynthesizer>? _buildBlueTtsForBenchmark;
    private readonly IBlueTtsHebrewPhonemizer? _renikud;
    private readonly Action? _onStoreInvalidated;
    private readonly Func<string?, ExecutionDecision>? _resolveExecution;
    private readonly Func<int>? _resolveInterOp;

    public BlueTtsEngineProvider(
        BlueTtsVoiceStore store,
        Func<string, ISynthesizer> buildBlueTts,
        IBlueTtsHebrewPhonemizer? renikud = null,
        Action? onStoreInvalidated = null,
        Func<string?, ExecutionDecision>? resolveExecution = null,
        Func<int>? resolveInterOp = null,
        Func<string, string, int, int, ISynthesizer>? buildBlueTtsForBenchmark = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _buildBlueTts = buildBlueTts ?? throw new ArgumentNullException(nameof(buildBlueTts));
        _buildBlueTtsForBenchmark = buildBlueTtsForBenchmark;
        _renikud = renikud;
        _onStoreInvalidated = onStoreInvalidated;
        _resolveExecution = resolveExecution;
        _resolveInterOp = resolveInterOp;
    }

    public BlueTtsVoiceStore Store => _store;
    public VoiceEngine Engine => VoiceEngine.BlueTts;
    public string Key => EngineCapabilities.BlueTts.Key;
    public bool SupportsStreaming => false;

    public bool OwnsVoice(VoiceId voice) =>
        voice.Engine is VoiceEngine.BlueTts or VoiceEngine.Unspecified
        && _store.HasVoice(voice.Bare);

    public string SlotKey(VoiceId voice, string? precision)
    {
        string resolved = _store.ResolveEffectivePrecision(precision)
            ?? BlueTtsAssets.NormalizePrecision(precision);
        return $"{Key}:{resolved}";
    }

    public int EstimatedRamMb(VoiceId voice, string? precision)
    {
        string resolved = _store.ResolveEffectivePrecision(precision)
            ?? BlueTtsAssets.NormalizePrecision(precision);
        return string.Equals(resolved, BlueTtsAssets.PrecisionFp32, StringComparison.OrdinalIgnoreCase)
            ? BlueTtsAssets.DefaultEstimatedRamMbFp32
            : BlueTtsAssets.DefaultEstimatedRamMbInt8;
    }

    public int KnownSampleRate(VoiceId voice) => BlueTtsAssets.SampleRate;

    public bool IsExternalResident() => _renikud?.IsLoaded ?? false;

    public int ExternalEstimatedRamMb => BlueTtsAssets.RenikudEstimatedRamMb;

    public int ExternalResidentRamMb => _renikud?.ResidentRamMb ?? 0;

    public string ExternalResidentName => RenikudExternalName;

    public bool TryUnloadExternal() => _renikud?.TryUnloadWhenIdle(null) ?? false;

    public bool TryUnloadExternal(Func<bool>? canUnload) =>
        _renikud?.TryUnloadWhenIdle(canUnload) ?? false;

    // Protect RenikudPlus from LRU/idle eviction whenever a BlueTTS voice is actively
    // pinned and the Hebrew pack is loaded or installed (EN-only users reserve 0 MB).
    public bool UsesExternalResource(VoiceId voice) =>
        _renikud is not null && (_renikud.IsLoaded || _store.HasHebrewPack);

    public ISynthesizer Create(VoiceId voice, string? precision)
    {
        if (!_store.HasVoice(voice.Bare))
            throw new InvalidOperationException($"BlueTTS voice '{voice.Bare}' is not installed.");

        string? resolved = _store.ResolveEffectivePrecision(precision);
        if (resolved is null)
            throw new InvalidOperationException(
                $"BlueTTS model assets are incomplete or missing under '{_store.Root}'.");

        return _buildBlueTts(resolved);
    }

    public void InvalidateStore()
    {
        _store.Invalidate();
        _onStoreInvalidated?.Invoke();
    }

    public ExecutionDecision? ResolveExecution(string? precision)
    {
        string resolved = _store.ResolveEffectivePrecision(precision)
            ?? BlueTtsAssets.NormalizePrecision(precision);
        return _resolveExecution?.Invoke(resolved);
    }

    public int ResolveInterOpThreads() => _resolveInterOp?.Invoke() ?? 0;

    public bool SupportsBenchmark => _buildBlueTtsForBenchmark is not null;

    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider)
    {
        if (_buildBlueTtsForBenchmark is null)
            throw new NotSupportedException("BlueTTS benchmark backend is not configured.");
        if (!_store.HasVoice(voice.Bare))
            throw new InvalidOperationException($"BlueTTS voice '{voice.Bare}' is not installed.");
        string? resolved = _store.ResolveEffectivePrecision(precision);
        if (resolved is null)
            throw new InvalidOperationException(
                $"BlueTTS model assets are incomplete or missing under '{_store.Root}'.");
        int interOp = _resolveInterOp?.Invoke() is > 0 and var v ? v : 1;
        return _buildBlueTtsForBenchmark(resolved, provider, intraOpThreads, interOp);
    }
}
