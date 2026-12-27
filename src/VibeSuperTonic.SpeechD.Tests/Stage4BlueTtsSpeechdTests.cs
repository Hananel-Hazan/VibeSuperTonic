using VibeSuperTonic.SpeechD;
using Xunit;

namespace VibeSuperTonic.SpeechD.Tests;

public sealed class Stage4BlueTtsSpeechdTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-stage4-speechd-{Guid.NewGuid():N}");

    public Stage4BlueTtsSpeechdTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Models => Path.Combine(_root, "models");

    [Fact]
    public void InstalledVoices_ignores_partial_real_BlueTTS_install_and_refreshes_when_tts_and_vocab_arrive()
    {
        string blueDir = Path.Combine(Models, "bluetts");
        string voicesDir = Path.Combine(blueDir, "voices");
        Directory.CreateDirectory(voicesDir);

        // Real BlueTTS marker present, but missing tts.json and vocab.json -> MUST NOT list voices!
        File.WriteAllText(Path.Combine(blueDir, "duration_predictor_style.onnx"), "x");
        File.WriteAllText(Path.Combine(blueDir, "text_encoder.onnx"), "x");
        File.WriteAllText(Path.Combine(blueDir, "vector_estimator.int8.onnx"), "x");
        File.WriteAllText(Path.Combine(blueDir, "vocoder.onnx"), "x");
        File.WriteAllText(Path.Combine(voicesDir, "adam.json"), "{}");
        File.WriteAllText(Path.Combine(voicesDir, "my_cloned.json"), "{\"metadata\":{\"cloned\":true}}");

        var scanner = new InstalledVoices(Models);
        Assert.DoesNotContain(scanner.Read(), v => v.RenderVoice.StartsWith("bluetts:", StringComparison.Ordinal));

        // Adding tts.json alone is still incomplete (vocab.json missing).
        File.WriteAllText(Path.Combine(blueDir, "tts.json"), "{}");
        Assert.DoesNotContain(scanner.Read(), v => v.RenderVoice.StartsWith("bluetts:", StringComparison.Ordinal));

        // Adding vocab.json completes the EN/EU core, but WITHOUT renikud/model_int8.onnx
        // Hebrew/Yiddish MUST stay hidden (M2 audit invariant) while EN/ES/IT/DE/RU appear!
        File.WriteAllText(Path.Combine(blueDir, "vocab.json"), "{}");
        var voicesNoHe = scanner.Read();

        Assert.Contains(voicesNoHe, v => v.Name == "bluetts-adam-en" && v.RenderVoice == "bluetts:adam" && v.RenderLanguage == "en");
        Assert.Contains(voicesNoHe, v => v.Name == "bluetts-my_cloned-en" && v.RenderVoice == "bluetts:my_cloned");
        Assert.DoesNotContain(voicesNoHe, v => v.Name == "bluetts-adam-he");
        Assert.DoesNotContain(voicesNoHe, v => v.Name == "bluetts-adam-yi");

        // Adding renikud/model_int8.onnx invalidates the stamp automatically and exposes he/yi!
        string renikudDir = Path.Combine(blueDir, "renikud");
        Directory.CreateDirectory(renikudDir);
        File.WriteAllText(Path.Combine(renikudDir, "model_int8.onnx"), "x");
        var voicesWithHe = scanner.Read();

        Assert.Contains(voicesWithHe, v => v.Name == "bluetts-adam-he" && v.RenderVoice == "bluetts:adam" && v.RenderLanguage == "he");
        Assert.Contains(voicesWithHe, v => v.Name == "bluetts-adam-yi" && v.RenderVoice == "bluetts:adam" && v.RenderLanguage == "yi");
    }
}
