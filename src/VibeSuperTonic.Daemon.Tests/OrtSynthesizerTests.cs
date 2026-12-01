using VibeSuperTonic.Onnx.Ort;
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

        using var synth = new OrtSynthesizer(_models);
        Assert.Equal(44100, synth.SampleRate);
    }

    [Fact]
    public void SampleRate_throws_DirectoryNotFoundException_when_onnx_dir_missing()
    {
        using var synth = new OrtSynthesizer(_models);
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

        var synth = new OrtSynthesizer(_models);
        synth.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = synth.SampleRate);
    }
}
