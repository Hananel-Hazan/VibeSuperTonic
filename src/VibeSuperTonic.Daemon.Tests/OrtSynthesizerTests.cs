using System.Text;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Onnx.Shared.Piper;
using VibeSuperTonic.Onnx.Shared.Supertonic;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class OrtSynthesizerTests : IDisposable
{
    private readonly string _models = Path.Combine(
        Path.GetTempPath(), $"vst-ort-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_models, recursive: true); } catch { }
    }

    [Fact]
    public void SampleRate_reads_tts_json_without_loading_onnx_models()
    {
        string onnxDir = Path.Combine(_models, "onnx");
        Directory.CreateDirectory(onnxDir);
        File.WriteAllText(Path.Combine(onnxDir, "tts.json"),
            """{"ae":{"sample_rate":44100,"base_chunk_size":512},"ttl":{"chunk_compress_factor":6,"latent_dim":24}}""");

        using var synth = new SupertonicSynthesizer(_models);
        Assert.Equal(44100, synth.SampleRate);
    }

    [Fact]
    public void SampleRate_throws_DirectoryNotFoundException_when_onnx_dir_missing()
    {
        using var synth = new SupertonicSynthesizer(_models);
        var ex = Assert.Throws<DirectoryNotFoundException>(() => _ = synth.SampleRate);
        Assert.Contains("Models download on first run", ex.Message);
    }

    [Fact]
    public void SampleRate_throws_ObjectDisposedException_after_dispose()
    {
        string onnxDir = Path.Combine(_models, "onnx");
        Directory.CreateDirectory(onnxDir);
        File.WriteAllText(Path.Combine(onnxDir, "tts.json"),
            """{"ae":{"sample_rate":44100,"base_chunk_size":512},"ttl":{"chunk_compress_factor":6,"latent_dim":24}}""");

        var synth = new SupertonicSynthesizer(_models);
        synth.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = synth.SampleRate);
    }

    // --------------------------------------------------- #156 drain-timeout UAF

    [Fact]
    public async Task SupertonicSynthesizer_Dispose_skips_native_dispose_when_render_does_not_drain_in_time()
    {
        WriteTinySupertonicModels(_models);
        var synth = new SupertonicSynthesizer(_models, ExecutionProviders.Cpu, 1, 1)
        {
            DrainTimeout = TimeSpan.FromMilliseconds(40),
        };
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        synth.BeforeCallForTest = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            throw new OperationCanceledException();
        };

        var renderTask = Task.Run(() => synth.Synthesize("hello", new SupertonicOptions("M1", "en")));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            synth.Dispose();
            Assert.Equal(0, synth.NativeDisposals);
        }
        finally
        {
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renderTask.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task SupertonicSynthesizer_Dispose_disposes_native_sessions_when_render_drains_in_time()
    {
        WriteTinySupertonicModels(_models);
        var synth = new SupertonicSynthesizer(_models, ExecutionProviders.Cpu, 1, 1);
        await synth.PreloadAsync();

        synth.Dispose();
        Assert.Equal(1, synth.NativeDisposals);
    }

    [Fact]
    public async Task PiperSynthesizer_Dispose_skips_native_dispose_when_render_does_not_drain_in_time()
    {
        string model = WriteTinyPiperModel(_models);
        var synth = new VibeSuperTonic.Onnx.Shared.Piper.PiperSynthesizer(model, new OnePhoneme(), ExecutionProviders.Cpu, 1, 1)
        {
            DrainTimeout = TimeSpan.FromMilliseconds(40),
        };
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        synth.BeforeCallForTest = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            throw new OperationCanceledException();
        };

        var renderTask = Task.Run(() => synth.Synthesize("hello", new PiperOptions("xx_XX-test-low")));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            synth.Dispose();
            Assert.Equal(0, synth.NativeDisposals);
        }
        finally
        {
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renderTask.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task PiperSynthesizer_Dispose_disposes_native_session_when_render_drains_in_time()
    {
        string model = WriteTinyPiperModel(_models);
        var synth = new VibeSuperTonic.Onnx.Shared.Piper.PiperSynthesizer(model, new OnePhoneme(), ExecutionProviders.Cpu, 1, 1);
        await synth.PreloadAsync();

        synth.Dispose();
        Assert.Equal(1, synth.NativeDisposals);
    }

    private sealed class OnePhoneme : IPhonemizer
    {
        public IReadOnlyList<IReadOnlyList<string>> Phonemize(string voice, string text) => [["a"]];
    }

    private static void WriteTinySupertonicModels(string root)
    {
        string onnxDir = Path.Combine(root, "onnx");
        string stylesDir = Path.Combine(root, "voice_styles");
        Directory.CreateDirectory(onnxDir);
        Directory.CreateDirectory(stylesDir);

        File.WriteAllText(Path.Combine(onnxDir, "tts.json"),
            """{"ae":{"sample_rate":44100,"base_chunk_size":512},"ttl":{"chunk_compress_factor":6,"latent_dim":24}}""");
        File.WriteAllText(Path.Combine(onnxDir, "unicode_indexer.json"), "[0,1,2]");

        byte[] tiny = BuildIdentityOnnx();
        foreach (string name in new[] { "duration_predictor", "text_encoder", "vector_estimator", "vocoder" })
            File.WriteAllBytes(Path.Combine(onnxDir, name + ".onnx"), tiny);

        File.WriteAllText(Path.Combine(stylesDir, "M1.json"),
            """{"style_ttl":{"dims":[1,1,1],"data":[[[1.0]]]},"style_dp":{"dims":[1,1,1],"data":[[[1.0]]]}}""");
    }

    private static string WriteTinyPiperModel(string root)
    {
        string voiceDir = Path.Combine(root, "xx_XX-test-low");
        Directory.CreateDirectory(voiceDir);
        string model = Path.Combine(voiceDir, "xx_XX-test-low.onnx");
        File.WriteAllBytes(model, BuildIdentityOnnx());
        File.WriteAllText(model + ".json", """
            {
              "audio": { "sample_rate": 16000, "quality": "low" },
              "espeak": { "voice": "en-us" },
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
