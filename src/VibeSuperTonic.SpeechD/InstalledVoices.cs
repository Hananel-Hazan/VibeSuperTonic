using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.SpeechD;

/// <summary>
/// What is installed, read from the models directory via Core's
/// <see cref="StampCachedVoiceStore"/> so cache invalidation, partial-install
/// gating, and order-independent stamping share one implementation.
/// </summary>
internal sealed class InstalledVoices
{
    private static readonly string[] AllSupertonicLanguageCodes =
        SupertonicLanguages.All.Select(l => l.Code).ToArray();

    private readonly string _modelsRoot;
    private readonly StampCachedVoiceStore _supertonic;
    private readonly StampCachedVoiceStore _piper;
    private readonly StampCachedVoiceStore _kokoro;
    private readonly StampCachedVoiceStore _phonon;
    private readonly StampCachedVoiceStore _blueTts;

    private readonly object _gate = new();
    private (long St, long Pi, long Ko, long Ph, long Bt)? _cachedGenerations;
    private IReadOnlyList<SpeechdVoice>? _cached;

    internal int RebuildCount { get; private set; }

    internal InstalledVoices(string modelsRoot)
    {
        _modelsRoot = modelsRoot;
        _supertonic = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Supertonic);
        _piper = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Piper);
        _kokoro = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Kokoro);
        _phonon = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Phonon);
        _blueTts = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.BlueTts);
    }

    internal IReadOnlyList<SpeechdVoice> Read()
    {
        try
        {
            var st = _supertonic.Snapshot();
            var pi = _piper.Snapshot();
            var ko = _kokoro.Snapshot();
            var ph = _phonon.Snapshot();
            var bt = _blueTts.Snapshot();
            var key = (st.Generation, pi.Generation, ko.Generation, ph.Generation, bt.Generation);

            lock (_gate)
            {
                if (_cached is not null && _cachedGenerations == key)
                    return _cached;

                RebuildCount++;
                bool blueTtsHebrew = IsBlueTtsHebrewEnabled();
                var built = VoiceList.Build(
                    st.HasModel ? st.InstalledVoices : Array.Empty<string>(),
                    pi.InstalledVoices,
                    AllSupertonicLanguageCodes,
                    ko.HasModel ? ko.InstalledVoices : Array.Empty<string>(),
                    ph.HasModel ? ph.InstalledVoices : Array.Empty<string>(),
                    bt.HasModel ? bt.InstalledVoices : Array.Empty<string>(),
                    blueTtsHebrew);

                _cachedGenerations = key;
                _cached = built;
                return built;
            }
        }
        catch
        {
            return Array.Empty<SpeechdVoice>();
        }
    }

    private bool IsBlueTtsHebrewEnabled()
    {
        if (BlueTtsAssets.HasHebrewPack(_modelsRoot))
            return true;

        try
        {
            string dir = BlueTtsAssets.DirectoryFor(_modelsRoot);
            foreach (string marker in EngineCapabilities.BlueTts.LegacySyntheticMarkers)
            {
                if (File.Exists(Path.Combine(dir, marker)))
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
