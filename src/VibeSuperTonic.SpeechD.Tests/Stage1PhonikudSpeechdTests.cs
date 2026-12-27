using VibeSuperTonic.SpeechD;
using Xunit;

namespace VibeSuperTonic.SpeechD.Tests;

public sealed class Stage1PhonikudSpeechdTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-stage1-speechd-{Guid.NewGuid():N}");

    public Stage1PhonikudSpeechdTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void InstalledVoices_discovers_he_IL_shaul_phonikud_and_resolves_Hebrew_requests()
    {
        string models = Path.Combine(_root, "models");
        string dir = Path.Combine(models, "piper", "he_IL-shaul-phonikud");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "he_IL-shaul-phonikud.onnx"), "x");
        File.WriteAllText(Path.Combine(dir, "he_IL-shaul-phonikud.onnx.json"), """
            { "phoneme_type": "phonikud", "lang_code": "he-IL", "audio": { "sample_rate": 22050 }, "phoneme_id_map": { "_": 0, "^": 1, "$": 2 } }
            """);

        var voices = new InstalledVoices(models).Read();
        var shaul = Assert.Single(voices);
        Assert.Equal("he_IL-shaul-phonikud", shaul.Name);
        Assert.Equal("he-il", shaul.Language);
        Assert.Equal("phonikud", shaul.Variant);
        Assert.Equal("piper:he_IL-shaul-phonikud", shaul.RenderVoice);
        Assert.Null(shaul.RenderLanguage);

        // Both exact name and symbolic Hebrew ("male1", "he") resolve to shaul!
        Assert.Equal(shaul, VoiceList.Resolve(voices, "he_IL-shaul-phonikud", null, null));
        Assert.Equal(shaul, VoiceList.Resolve(voices, null, "male1", "he"));
        Assert.Equal(shaul, VoiceList.Resolve(voices, null, "female1", "he-IL"));
    }
}
