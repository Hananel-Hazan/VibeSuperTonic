using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Piper;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Milestone 1B unit, concurrency, drain, LRU cache, phonemizer dispatch, and
/// layer-boundary guardrail tests for <c>VibeSuperTonic.Onnx.Shared</c> and
/// <c>VibeSuperTonic.Core</c>.
/// </summary>
public sealed class Phase1OnnxSharedTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-phase1-1b-{Guid.NewGuid():N}");

    public Phase1OnnxSharedTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class DummyNativeResource : IDisposable
    {
        private int _disposed;
        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public int DisposeCalls => Volatile.Read(ref _disposed);
        public void Dispose() => Interlocked.Increment(ref _disposed);
    }

    // =========================================================================
    // 1. UnloadableOnnxSession<T> concurrency & drain
    // =========================================================================

    [Fact]
    public async Task UnloadableOnnxSession_cold_load_does_not_block_IsLoaded_or_Dispose()
    {
        using var factoryEntered = new ManualResetEventSlim(false);
        using var releaseFactory = new ManualResetEventSlim(false);
        var createdResources = new List<DummyNativeResource>();

        var session = new UnloadableOnnxSession<DummyNativeResource>(
            this,
            _ =>
            {
                factoryEntered.Set();
                releaseFactory.Wait(TimeSpan.FromSeconds(5));
                var res = new DummyNativeResource();
                lock (createdResources) createdResources.Add(res);
                return res;
            });

        var preloadTask = session.PreloadAsync();
        Assert.True(factoryEntered.Wait(TimeSpan.FromSeconds(5)));

        // While factory() is blocked inside _loadGate, _lifecycle.SyncRoot must NOT be held:
        // IsLoaded and Dispose() must complete immediately without waiting for factory().
        Assert.False(session.IsLoaded);

        var sw = Stopwatch.StartNew();
        var disposeTask = Task.Run(() => session.Dispose());
        var completed = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.True(
            ReferenceEquals(completed, disposeTask),
            "Dispose() deadlocked or waited on cold factory load — _loadGate must sit outside _lifecycle.SyncRoot.");
        await disposeTask;
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Dispose took {sw.ElapsedMilliseconds} ms");
        Assert.True(session.IsDisposed);

        // Unblock factory(); PreloadAsync observes ObjectDisposedException and cleans up created resource.
        releaseFactory.Set();
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => preloadTask.WaitAsync(TimeSpan.FromSeconds(5)));
        var res = Assert.Single(createdResources);
        Assert.True(res.Disposed);
        Assert.Equal(0, session.LoadCount);
    }

    [Fact]
    public async Task UnloadableOnnxSession_TryUnloadWhenIdle_returns_false_while_in_flight_and_unloads_once_idle()
    {
        var created = new List<DummyNativeResource>();
        var session = new UnloadableOnnxSession<DummyNativeResource>(
            this,
            _ =>
            {
                var r = new DummyNativeResource();
                created.Add(r);
                return r;
            });

        await session.PreloadAsync();
        Assert.True(session.IsLoaded);
        var res = Assert.Single(created);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        session.BeforeCallForTest = () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };

        var runTask = Task.Run(() => session.RunWithSession((s, _) =>
        {
            Assert.False(s.Disposed);
            return 42;
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        // In-flight call active: TryUnloadWhenIdle must return false immediately without waiting.
        var sw = Stopwatch.StartNew();
        Assert.False(session.TryUnloadWhenIdle());
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(500));
        Assert.True(session.IsLoaded);
        Assert.False(res.Disposed);
        Assert.Equal(0, session.NativeDisposals);

        release.Set();
        Assert.Equal(42, await runTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // Gate predicate can still defer unload when idle.
        Assert.False(session.TryUnloadWhenIdle(() => false));
        Assert.True(session.IsLoaded);

        // Once idle and allowed, TryUnloadWhenIdle disposes the native resource exactly once.
        Assert.True(session.TryUnloadWhenIdle(() => true));
        Assert.False(session.IsLoaded);
        Assert.True(res.Disposed);
        Assert.Equal(1, res.DisposeCalls);
        Assert.Equal(1, session.NativeDisposals);
    }

    [Fact]
    public async Task UnloadableOnnxSession_parallel_Dispose_drains_in_flight_before_disposing_zero_UAF()
    {
        var created = new List<DummyNativeResource>();
        var session = new UnloadableOnnxSession<DummyNativeResource>(
            this,
            _ =>
            {
                var r = new DummyNativeResource();
                created.Add(r);
                return r;
            })
        {
            DrainTimeout = TimeSpan.FromSeconds(5),
        };

        await session.PreloadAsync();
        var res = Assert.Single(created);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        session.BeforeCallForTest = () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };

        bool observedDisposedInsideCall = false;
        var runTask = Task.Run(() => session.RunWithSession((s, _) =>
        {
            observedDisposedInsideCall = s.Disposed;
            return 7;
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        var disposeTask = Task.Run(() => session.Dispose());

        // Give Dispose() a moment to enter _drained.Wait(DrainTimeout); it must NOT dispose while in-flight.
        await Task.Delay(60);
        Assert.False(disposeTask.IsCompleted);
        Assert.False(res.Disposed);
        Assert.Equal(0, session.NativeDisposals);

        release.Set();
        Assert.Equal(7, await runTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(observedDisposedInsideCall);
        Assert.True(res.Disposed);
        Assert.Equal(1, res.DisposeCalls);
        Assert.Equal(1, session.NativeDisposals);
    }

    // =========================================================================
    // 2. VoiceCache<T> LRU eviction & stamp invalidation
    // =========================================================================

    [Fact]
    public void VoiceCache_evicts_strictly_LRU_entry_on_overflow_and_reloads_on_stamp_change()
    {
        var cache = new VoiceCache<string>(maxEntries: 2);
        int loads = 0;

        string Load(string key, long ticks, long len) =>
            cache.GetOrAdd(key, ticks, len, () => $"{key}#{++loads}");

        Assert.Equal("a#1", Load("a", 100, 10));
        Assert.Equal("b#2", Load("b", 100, 10));
        Assert.Equal(2, cache.Count);

        // Touch "a" so "b" becomes least-recently-used.
        Assert.Equal("a#1", Load("a", 100, 10));
        Assert.Equal(2, loads);

        // Adding "c" must evict ONLY "b", leaving "a" cached (Count stays 2, MRU hit avoids reload).
        Assert.Equal("c#3", Load("c", 100, 10));
        Assert.Equal(2, cache.Count);

        Assert.Equal("a#1", Load("a", 100, 10));
        Assert.Equal("c#3", Load("c", 100, 10));
        Assert.Equal(3, loads); // Neither "a" nor "c" reloaded!

        // "b" was evicted, so asking for "b" reloads it (evicting "a" now since "c" was touched).
        Assert.Equal("b#4", Load("b", 100, 10));
        Assert.Equal(4, loads);

        // Stamp change (mtime ticks or byte length) invalidates and reloads that entry in-place.
        Assert.Equal("b#5", Load("b", 101, 10));
        Assert.Equal("b#6", Load("b", 101, 11));
        Assert.Equal(6, loads);
        Assert.Equal(2, cache.Count);
    }

    // =========================================================================
    // 3. PiperSynthesizer IPhonemizer.PhonemeType dispatch
    // =========================================================================

    private sealed class CustomNamedEspeakPhonemizer : IPhonemizer
    {
        // Deliberately NOT named "EspeakPhonemizer" — verifies PhonemeType property dispatch.
        public IReadOnlyList<IReadOnlyList<string>> Phonemize(string voice, string text) => [["a"]];
    }

    private sealed class CustomPhonikudTaggedPhonemizer : IPhonemizer
    {
        public string PhonemeType => PiperVoiceConfig.PhonikudPhonemeType;
        public IReadOnlyList<IReadOnlyList<string>> Phonemize(string voice, string text) => [["a"]];
    }

    [Fact]
    public void PiperSynthesizer_dispatches_via_IPhonemizer_PhonemeType_not_type_name()
    {
        string espeakModel = WriteTinyPiperModel(_root, "xx_XX-espeak-low", PiperVoiceConfig.EspeakPhonemeType);
        string phonikudModel = WriteTinyPiperModel(_root, "he_IL-phonikud-low", PiperVoiceConfig.PhonikudPhonemeType);

        using (var synth = new PiperSynthesizer(espeakModel, new CustomNamedEspeakPhonemizer(), ExecutionProviders.Cpu, 1, 1))
            Assert.Equal(16000, synth.SampleRate);

        using (var synth = new PiperSynthesizer(phonikudModel, new CustomPhonikudTaggedPhonemizer(), ExecutionProviders.Cpu, 1, 1))
            Assert.Equal(16000, synth.SampleRate);

        var mismatchedEx = Assert.Throws<InvalidOperationException>(() =>
            new PiperSynthesizer(phonikudModel, new CustomNamedEspeakPhonemizer(), ExecutionProviders.Cpu, 1, 1));
        Assert.Contains("phonikud", mismatchedEx.Message, StringComparison.OrdinalIgnoreCase);

        var reverseMismatchEx = Assert.Throws<InvalidOperationException>(() =>
            new PiperSynthesizer(espeakModel, new CustomPhonikudTaggedPhonemizer(), ExecutionProviders.Cpu, 1, 1));
        Assert.Contains("phonikud", reverseMismatchEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // 4. Static 1B Boundary Guardrails (Core & Onnx.Shared)
    // =========================================================================

    [Fact]
    public void Core_and_OnnxShared_enforce_Milestone_1B_layer_and_license_boundaries()
    {
        string repoRoot = FindRepoRoot();

        // Core: zero Polyg2pLibrary, NativeLibrary, DllImport, or LibraryImport in code.
        string coreDir = Path.Combine(repoRoot, "src", "VibeSuperTonic.Core");
        Assert.Empty(Directory.GetFiles(coreDir, "Polyg2pLibrary.cs", SearchOption.AllDirectories));

        foreach (string file in EnumerateSourceFiles(coreDir))
        {
            string code = StripLineComments(File.ReadAllText(file));
            Assert.DoesNotContain("Polyg2pLibrary", code, StringComparison.Ordinal);
            Assert.DoesNotContain("NativeLibrary", code, StringComparison.Ordinal);
            Assert.DoesNotContain("DllImport", code, StringComparison.Ordinal);
            Assert.DoesNotContain("LibraryImport", code, StringComparison.Ordinal);
        }

        // Onnx.Shared: zero DllImport("libc" / LibraryImport("libc" / VibeSuperTonic.Piper / EspeakPhonemizer / libespeak.
        string sharedDir = Path.Combine(repoRoot, "src", "VibeSuperTonic.Onnx.Shared");
        foreach (string file in EnumerateSourceFiles(sharedDir))
        {
            string code = StripLineComments(File.ReadAllText(file));
            Assert.DoesNotMatch(new Regex(@"(?:DllImport|LibraryImport)\s*\(\s*""libc""", RegexOptions.IgnoreCase), code);
            Assert.DoesNotContain("VibeSuperTonic.Piper", code, StringComparison.Ordinal);
            Assert.DoesNotContain("EspeakPhonemizer", code, StringComparison.Ordinal);
            Assert.DoesNotContain("EspeakLibrary", code, StringComparison.Ordinal);
            Assert.DoesNotContain("libespeak", code, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root) =>
        Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(p =>
            {
                string norm = p.Replace('\\', '/');
                return !norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                       && !norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
            });

    private static string StripLineComments(string source) =>
        Regex.Replace(source, @"//.*$", "", RegexOptions.Multiline);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing VibeSuperTonic.linux.slnx.");
    }

    private static string WriteTinyPiperModel(string root, string id, string phonemeType)
    {
        string voiceDir = Path.Combine(root, id);
        Directory.CreateDirectory(voiceDir);
        string model = Path.Combine(voiceDir, id + ".onnx");
        File.WriteAllBytes(model, BuildIdentityOnnx());
        File.WriteAllText(model + ".json", $$"""
            {
              "audio": { "sample_rate": 16000, "quality": "low" },
              "espeak": { "voice": "en-us" },
              "phoneme_type": "{{phonemeType}}",
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2], "a": [3] },
              "num_speakers": 1
            }
            """);
        return model;
    }

    private static byte[] BuildIdentityOnnx()
    {
        static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
        static byte[] Raw(ulong v)
        {
            var bytes = new List<byte>();
            do
            {
                byte b = (byte)(v & 0x7F);
                v >>= 7;
                if (v != 0) b |= 0x80;
                bytes.Add(b);
            } while (v != 0);
            return bytes.ToArray();
        }
        static byte[] Varint(int field, ulong value) => Concat(Raw((ulong)(field << 3)), Raw(value));
        static byte[] Bytes(int field, byte[] payload) =>
            Concat(Raw((ulong)((field << 3) | 2)), Raw((ulong)payload.Length), payload);
        static byte[] Str(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s));

        byte[] tensorType = Concat(Varint(1, 1), Bytes(2, Bytes(1, Varint(1, 1))));
        byte[] ValueInfo(string name) => Concat(Str(1, name), Bytes(2, Bytes(1, tensorType)));
        byte[] node = Concat(Str(1, "x"), Str(2, "y"), Str(3, "n"), Str(4, "Identity"));
        byte[] graph = Concat(Bytes(1, node), Str(2, "g"), Bytes(11, ValueInfo("x")), Bytes(12, ValueInfo("y")));
        return Concat(Varint(1, 8), Str(2, "vst-test"), Bytes(7, graph), Bytes(8, Varint(2, 13)));
    }
}
