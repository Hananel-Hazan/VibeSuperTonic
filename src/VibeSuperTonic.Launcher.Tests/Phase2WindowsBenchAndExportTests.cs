using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using System.Text.Json;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Export;
using VibeSuperTonic.Launcher.Host;
using VibeSuperTonic.Windows.Common;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

[Collection("LauncherLiveSettings")]
public sealed class Phase2WindowsBenchAndExportTests
{
    private static byte[] BuildSyntheticPcmWav(
        int sampleRate,
        ushort channels = 1,
        ushort bitsPerSample = 16,
        bool extensible = false,
        bool withLeadingJunkChunk = false)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write("RIFF"u8);
        bw.Write(0); // placeholder for RIFF size
        bw.Write("WAVE"u8);

        if (withLeadingJunkChunk)
        {
            bw.Write("JUNK"u8);
            bw.Write(4);
            bw.Write(new byte[] { 1, 2, 3, 4 });
        }

        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        int avgBytesPerSec = sampleRate * blockAlign;

        bw.Write("fmt "u8);
        bw.Write(extensible ? 40 : 16);
        bw.Write((ushort)(extensible ? 0xFFFE : 1));
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(avgBytesPerSec);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);

        if (extensible)
        {
            bw.Write((ushort)22); // cbSize
            bw.Write(bitsPerSample); // wValidBitsPerSample
            bw.Write((uint)(channels == 1 ? 4 : 3)); // dwChannelMask
            // KSDATAFORMAT_SUBTYPE_PCM = {00000001-0000-0010-8000-00AA00389B71}
            bw.Write((uint)1);
            bw.Write((ushort)0);
            bw.Write((ushort)0x0010);
            bw.Write(new byte[] { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });
        }

        bw.Write("data"u8);
        bw.Write(4);
        bw.Write(new byte[4]);

        bw.Flush();
        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), bytes.Length - 8);
        return bytes;
    }

    [Theory]
    [InlineData(16000, false)]
    [InlineData(22050, false)]
    [InlineData(24000, false)]
    [InlineData(44100, false)]
    [InlineData(16000, true)]
    [InlineData(22050, true)]
    [InlineData(24000, true)]
    [InlineData(44100, true)]
    public void MfAudioEncoder_ReadWavFormat_parses_native_PCM_and_extensible_headers(
        int sampleRate, bool extensible)
    {
        byte[] wav = BuildSyntheticPcmWav(sampleRate, channels: 1, bitsPerSample: 16, extensible: extensible, withLeadingJunkChunk: true);
        using var ms = new MemoryStream(wav);

        var fmt = MfAudioEncoder.ReadWavFormat(ms);

        Assert.Equal(sampleRate, fmt.SampleRate);
        Assert.Equal(1, fmt.Channels);
        Assert.Equal(16, fmt.BitsPerSample);
        Assert.Equal(2, fmt.BlockAlign);
        Assert.Equal(sampleRate * 2, fmt.AvgBytesPerSecond);
    }

    [Fact]
    public void MfAudioEncoder_ReadWavFormat_rejects_non_pcm_or_invalid_headers()
    {
        using var nonRiff = new MemoryStream(Encoding.ASCII.GetBytes("NOTAWAVESTREAM1234"));
        Assert.Throws<InvalidDataException>(() => MfAudioEncoder.ReadWavFormat(nonRiff));

        // IEEE float (formatTag = 3) must be rejected.
        byte[] floatWav = BuildSyntheticPcmWav(24000);
        BinaryPrimitives.WriteUInt16LittleEndian(floatWav.AsSpan(20, 2), 3);
        using var floatStream = new MemoryStream(floatWav);
        Assert.Throws<InvalidDataException>(() => MfAudioEncoder.ReadWavFormat(floatStream));
    }

    [Theory]
    [InlineData(16000)]
    [InlineData(22050)]
    [InlineData(24000)]
    [InlineData(44100)]
    public void MfAudioEncoder_SelectEncoderSampleRate_never_upsamples_supported_native_rates(int nativeRate)
    {
        int[] advertised = [16000, 22050, 24000, 44100, 48000];
        Assert.Equal(nativeRate, MfAudioEncoder.SelectEncoderSampleRate(nativeRate, advertised));
    }

    [Fact]
    public void MfAudioEncoder_SelectEncoderSampleRate_picks_closest_when_rate_is_unadvertised()
    {
        Assert.Equal(22050, MfAudioEncoder.SelectEncoderSampleRate(24000, [16000, 22050, 44100, 48000]));
        Assert.Equal(44100, MfAudioEncoder.SelectEncoderSampleRate(24000, [44100, 48000]));
        Assert.Throws<InvalidOperationException>(() => MfAudioEncoder.SelectEncoderSampleRate(24000, Array.Empty<int>()));
    }

    [Theory]
    [InlineData(16000, 18)]
    [InlineData(22050, 22)]
    [InlineData(44100, 34)]
    [InlineData(24000, null)]
    [InlineData(48000, null)]
    public void RenderHost_Program_SpeechAudioFormatTypeForRate_maps_SAPI_constants_and_uses_WaveFormatEx_for_24k(
        int sampleRate, int? expectedSaft)
    {
        Assembly asm = Assembly.Load("VibeSuperTonic.RenderHost");
        Type programType = asm.GetType("VibeSuperTonic.RenderHost.Program", throwOnError: true)!;
        MethodInfo? saftMethod = programType.GetMethod(
            "SpeechAudioFormatTypeForRate", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(saftMethod);

        int? actual = (int?)saftMethod!.Invoke(null, [sampleRate]);
        Assert.Equal(expectedSaft, actual);

        MethodInfo? wfxMethod = programType.GetMethod(
            "BuildPcmWaveFormat", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(wfxMethod);

        object wfx = wfxMethod!.Invoke(null, [sampleRate])!;
        Type wfxType = wfx.GetType();
        Assert.Equal((ushort)1, (ushort)wfxType.GetField("wFormatTag")!.GetValue(wfx)!);
        Assert.Equal((ushort)1, (ushort)wfxType.GetField("nChannels")!.GetValue(wfx)!);
        Assert.Equal((uint)sampleRate, (uint)wfxType.GetField("nSamplesPerSec")!.GetValue(wfx)!);
        Assert.Equal((ushort)16, (ushort)wfxType.GetField("wBitsPerSample")!.GetValue(wfx)!);
        Assert.Equal((ushort)2, (ushort)wfxType.GetField("nBlockAlign")!.GetValue(wfx)!);
        Assert.Equal((uint)(sampleRate * 2), (uint)wfxType.GetField("nAvgBytesPerSec")!.GetValue(wfx)!);
    }

    [Fact]
    public void RenderHostProcess_Persistent_NDJSON_roundtrip_preserves_fields_and_rejects_empty_lines()
    {
        var candidate = new EngineSettings { OnnxThreads = 4, UseDirectML = true, TotalStep = 8 };
        string jsonText = JsonSerializer.Serialize(candidate, EngineSettingsJsonContext.Default.EngineSettings);
        using var doc = JsonDocument.Parse(jsonText);

        var req = new PersistentRenderRequest
        {
            Cmd = "bench",
            Voice = "kokoro:af_alloy",
            Text = "Persistent host roundtrip test.",
            TelemetryDir = @"C:\Temp\sessions",
            Runs = 3,
            Warmups = 2,
            Unpaced = true,
            NoProfile = true,
            OverrideSettings = doc.RootElement.Clone(),
        };

        string line = RenderHostProcess.FormatPersistentRequestLine(req);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);

        var decodedReq = JsonSerializer.Deserialize(line, PersistentRenderJsonContext.Default.PersistentRenderRequest);
        Assert.NotNull(decodedReq);
        Assert.Equal("bench", decodedReq!.Cmd);
        Assert.Equal("kokoro:af_alloy", decodedReq.Voice);
        Assert.Equal(3, decodedReq.Runs);
        Assert.Equal(2, decodedReq.Warmups);
        Assert.True(decodedReq.Unpaced);
        Assert.True(decodedReq.NoProfile);
        Assert.NotNull(decodedReq.OverrideSettings);
        Assert.Equal(4, decodedReq.OverrideSettings!.Value.GetProperty("OnnxThreads").GetInt32());

        var respPayload = new PersistentRenderResponse
        {
            Ok = true,
            Cmd = "bench",
            Lines = ["BENCH engineRtf=0.24", "BENCH onnxThreads=4", "BENCH unpaced=1"],
        };
        string respJson = JsonSerializer.Serialize(respPayload, PersistentRenderJsonContext.Default.PersistentRenderResponse);
        var parsedResp = RenderHostProcess.ParsePersistentResponseLine(respJson);

        Assert.True(parsedResp.Ok);
        Assert.Equal("bench", parsedResp.Cmd);
        Assert.Null(parsedResp.Error);
        Assert.Equal(3, parsedResp.Lines.Count);
        Assert.Contains("BENCH onnxThreads=4", parsedResp.Lines);

        Assert.Throws<InvalidDataException>(() => RenderHostProcess.ParsePersistentResponseLine(""));
        Assert.Throws<InvalidDataException>(() => RenderHostProcess.ParsePersistentResponseLine("null"));
    }

    [Fact]
    public void ThreadSweep_BuildCandidateSettings_clears_scoped_thread_and_step_overrides_without_mutating_baseline()
    {
        var baseline = new EngineSettings
        {
            TotalStep = 8,
            OnnxThreads = 2,
            UseDirectML = false,
            PerEngine =
            {
                ["kokoro"] = new VoiceOverride { OnnxThreads = 6, TotalStep = 12, DspRate = 1.15f },
            },
            PerVoice =
            {
                ["kokoro:af_alloy"] = new VoiceOverride { OnnxThreads = 8, TotalStep = 10, VolumeTrimDb = -1.5f },
            },
        };

        var cpuCandidate = new SweepCandidate(Threads: 4, Provider: ThreadSweep.CpuProvider);
        var cpuSettings = ThreadSweep.BuildCandidateSettings(baseline, cpuCandidate, "kokoro:af_alloy");

        Assert.Equal(4, cpuSettings.OnnxThreads);
        Assert.False(cpuSettings.UseDirectML);
        Assert.Null(cpuSettings.PerEngine["kokoro"].OnnxThreads);
        Assert.Null(cpuSettings.PerEngine["kokoro"].TotalStep);
        Assert.Equal(1.15f, cpuSettings.PerEngine["kokoro"].DspRate);
        Assert.Null(cpuSettings.PerVoice["kokoro:af_alloy"].OnnxThreads);
        Assert.Null(cpuSettings.PerVoice["kokoro:af_alloy"].TotalStep);
        Assert.Equal(-1.5f, cpuSettings.PerVoice["kokoro:af_alloy"].VolumeTrimDb);

        // Baseline must remain untouched.
        Assert.Equal(2, baseline.OnnxThreads);
        Assert.Equal(6, baseline.PerEngine["kokoro"].OnnxThreads);
        Assert.Equal(8, baseline.PerVoice["kokoro:af_alloy"].OnnxThreads);

        var gpuCandidate = new SweepCandidate(Threads: CpuBudget.Auto, Provider: ThreadSweep.DirectMlProvider);
        var gpuSettings = ThreadSweep.BuildCandidateSettings(baseline, gpuCandidate, "kokoro:af_alloy");
        Assert.Equal(CpuBudget.Auto, gpuSettings.OnnxThreads);
        Assert.True(gpuSettings.UseDirectML);
    }

    [Fact]
    public void EngineSettingsCache_ResolveSettingsPath_uses_VST_SETTINGS_OVERRIDE_and_invalidates_without_touching_live_settings()
    {
        Assembly engineAsm = typeof(VibeSuperTonic.Engine.SapiEngine).Assembly;
        Type cacheType = engineAsm.GetType("VibeSuperTonic.Engine.Settings.EngineSettingsCache", throwOnError: true)!;
        MethodInfo resolvePath = cacheType.GetMethod(
            "ResolveSettingsPath", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo clearCache = cacheType.GetMethod(
            "ClearCacheForTest", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo resolve = cacheType.GetMethod(
            "Resolve", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

        string tmpDir = Path.Combine(Path.GetTempPath(), $"vst-engine-override-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string overrideFile = Path.Combine(tmpDir, "override-settings.json");

        string? prevOverride = Environment.GetEnvironmentVariable("VST_SETTINGS_OVERRIDE");
        string liveSettingsPath = WindowsDataPaths.SettingsFilePath;
        bool liveExistedBefore = File.Exists(liveSettingsPath);
        byte[]? liveBytesBefore = liveExistedBefore ? File.ReadAllBytes(liveSettingsPath) : null;

        try
        {
            Environment.SetEnvironmentVariable("VST_SETTINGS_OVERRIDE", null);
            clearCache.Invoke(null, null);

            string defaultResolved = (string)resolvePath.Invoke(null, null)!;
            Assert.Equal(liveSettingsPath, defaultResolved);

            // Missing override path falls back cleanly to live settings path.
            Environment.SetEnvironmentVariable("VST_SETTINGS_OVERRIDE", overrideFile);
            Assert.Equal(liveSettingsPath, (string)resolvePath.Invoke(null, null)!);

            // Existing override file takes precedence and feeds EngineSettingsCache.Resolve().
            File.WriteAllText(overrideFile, """{ "OnnxThreads": 5, "TotalStep": 12, "UseDirectML": true }""");
            Assert.Equal(Path.GetFullPath(overrideFile), (string)resolvePath.Invoke(null, null)!);

            clearCache.Invoke(null, null);
            object resolved1 = resolve.Invoke(null, null)!;
            Type engineSettingsType = resolved1.GetType();
            Assert.Equal(5, (int)engineSettingsType.GetProperty("OnnxThreads")!.GetValue(resolved1)!);
            Assert.Equal(12, (int)engineSettingsType.GetProperty("TotalStep")!.GetValue(resolved1)!);
            Assert.True((bool)engineSettingsType.GetProperty("UseDirectML")!.GetValue(resolved1)!);

            // Update override file + clear cache -> picks up new values without modifying live settings.json.
            File.WriteAllText(overrideFile, """{ "OnnxThreads": 2, "TotalStep": 4, "UseDirectML": false }""");
            File.SetLastWriteTimeUtc(overrideFile, DateTime.UtcNow.AddSeconds(2));
            clearCache.Invoke(null, null);
            object resolved2 = resolve.Invoke(null, null)!;
            Assert.Equal(2, (int)engineSettingsType.GetProperty("OnnxThreads")!.GetValue(resolved2)!);
            Assert.Equal(4, (int)engineSettingsType.GetProperty("TotalStep")!.GetValue(resolved2)!);
            Assert.False((bool)engineSettingsType.GetProperty("UseDirectML")!.GetValue(resolved2)!);

            Assert.Equal(liveExistedBefore, File.Exists(liveSettingsPath));
            if (liveBytesBefore is not null)
                Assert.Equal(liveBytesBefore, File.ReadAllBytes(liveSettingsPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VST_SETTINGS_OVERRIDE", prevOverride);
            clearCache.Invoke(null, null);
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsMachineFacts_ClearPowerStateCacheForTest_and_VST_POWER_override_work_deterministically()
    {
        MethodInfo? clearPower = typeof(WindowsMachineFacts).GetMethod(
            "ClearPowerStateCacheForTest", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(clearPower);

        string? prevPower = Environment.GetEnvironmentVariable("VST_POWER");
        try
        {
            Environment.SetEnvironmentVariable("VST_POWER", null);
            clearPower!.Invoke(null, null);

            string measured1 = WindowsMachineFacts.PowerState();
            Assert.Contains(measured1, new[] { PowerStates.Ac, PowerStates.Battery, PowerStates.Unknown });
            string measured2 = WindowsMachineFacts.PowerState();
            Assert.Equal(measured1, measured2);

            Environment.SetEnvironmentVariable("VST_POWER", "battery");
            Assert.Equal(PowerStates.Battery, WindowsMachineFacts.PowerState());

            Environment.SetEnvironmentVariable("VST_POWER", "AC");
            Assert.Equal(PowerStates.Ac, WindowsMachineFacts.PowerState());

            Environment.SetEnvironmentVariable("VST_POWER", null);
            clearPower.Invoke(null, null);
            string measuredAfter = WindowsMachineFacts.PowerState();
            Assert.Contains(measuredAfter, new[] { PowerStates.Ac, PowerStates.Battery, PowerStates.Unknown });
        }
        finally
        {
            Environment.SetEnvironmentVariable("VST_POWER", prevPower);
            clearPower?.Invoke(null, null);
        }
    }
}
