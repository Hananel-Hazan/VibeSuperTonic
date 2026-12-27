using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Compatibility subclass of <see cref="EngineRegistry"/> preserving the
/// original two-engine constructor and single-Piper-slot eviction semantics
/// relied upon by existing tests.
///
/// <para>New production wiring uses <see cref="EngineRegistry"/> directly with
/// RAM-budgeted LRU eviction and pluggable <see cref="IEngineProvider"/>s.</para>
/// </summary>
public sealed class EngineRoutingSynthesizer : EngineRegistry
{
    public EngineRoutingSynthesizer(
        ISynthesizer supertonic,
        PiperVoiceStore store,
        Func<string, ISynthesizer> buildPiper,
        Func<SpeechStateProbe> sessionIdle,
        Action<string> log)
        : base(
            supertonic,
            store,
            buildPiper,
            sessionIdle,
            log,
            evictPreviousPiperOnSelect: true,
            startIdleTimer: false)
    {
    }
}
