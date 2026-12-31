using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon.Tests;

internal static class TestRegistryFactory
{
    internal static EngineRegistry Create(
        ISynthesizer supertonic,
        PiperVoiceStore piperStore,
        Func<string, ISynthesizer> buildPiper,
        Func<SpeechStateProbe> sessionIdle,
        Action<string> log,
        Func<int>? maxResidentModelMb = null,
        Func<int>? idleUnloadSeconds = null,
        Func<string, string?>? precisionForVoice = null,
        Func<long>? nowMs = null,
        bool evictPreviousSlotOnSelect = false,
        bool startIdleTimer = true,
        Func<VoiceEngine, string?, IReadOnlyList<PreloadWarmupStep>>? resolveWarmupSteps = null,
        string? supertonicModelsRoot = null,
        params IEngineProvider[] extraProviders)
    {
        var (reg, _) = CreateWithPiper(
            supertonic, piperStore, buildPiper, sessionIdle, log,
            maxResidentModelMb, idleUnloadSeconds, precisionForVoice, nowMs,
            evictPreviousSlotOnSelect, startIdleTimer, resolveWarmupSteps,
            supertonicModelsRoot, extraProviders);
        return reg;
    }

    internal static (EngineRegistry Registry, PiperEngineProvider Piper) CreateWithPiper(
        ISynthesizer supertonic,
        PiperVoiceStore piperStore,
        Func<string, ISynthesizer> buildPiper,
        Func<SpeechStateProbe> sessionIdle,
        Action<string> log,
        Func<int>? maxResidentModelMb = null,
        Func<int>? idleUnloadSeconds = null,
        Func<string, string?>? precisionForVoice = null,
        Func<long>? nowMs = null,
        bool evictPreviousSlotOnSelect = false,
        bool startIdleTimer = true,
        Func<VoiceEngine, string?, IReadOnlyList<PreloadWarmupStep>>? resolveWarmupSteps = null,
        string? supertonicModelsRoot = null,
        params IEngineProvider[] extraProviders)
    {
        var sup = new SupertonicEngineProvider(supertonic, modelsRoot: supertonicModelsRoot);
        var piper = new PiperEngineProvider(piperStore, buildPiper, log);
        var list = new List<IEngineProvider>(2 + extraProviders.Length) { sup, piper };
        list.AddRange(extraProviders);
        var reg = new EngineRegistry(
            sessionIdle,
            log,
            maxResidentModelMb,
            idleUnloadSeconds,
            precisionForVoice,
            nowMs,
            evictPreviousSlotOnSelect,
            startIdleTimer,
            resolveWarmupSteps,
            list.ToArray());
        return (reg, piper);
    }
}
