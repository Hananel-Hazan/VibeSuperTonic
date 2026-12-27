using System.Diagnostics;
using VibeSuperTonic.SpeechD;
using Xunit;

namespace VibeSuperTonic.SpeechD.Tests;

public sealed class Stage0BMultiEngineVoiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-stage0b-speechd-{Guid.NewGuid():N}");

    public Stage0BMultiEngineVoiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Models => Path.Combine(_root, "models");

    [Fact]
    public void InstalledVoices_discovers_all_five_engines_and_ignores_incomplete_installs()
    {
        // Supertonic style
        Directory.CreateDirectory(Path.Combine(Models, "voice_styles"));
        File.WriteAllText(Path.Combine(Models, "voice_styles", "M1.json"), "{}");

        // Piper voice (complete + incomplete)
        string pDir = Path.Combine(Models, "piper", "he_IL-shaul-medium");
        Directory.CreateDirectory(pDir);
        File.WriteAllText(Path.Combine(pDir, "he_IL-shaul-medium.onnx"), "x");
        File.WriteAllText(Path.Combine(pDir, "he_IL-shaul-medium.onnx.json"), "{}");
        string pPartial = Path.Combine(Models, "piper", "en_US-partial-low");
        Directory.CreateDirectory(pPartial);
        File.WriteAllText(Path.Combine(pPartial, "en_US-partial-low.onnx"), "x");

        // Kokoro (complete: .onnx + voices/*.bin)
        Directory.CreateDirectory(Path.Combine(Models, "kokoro", "voices"));
        File.WriteAllText(Path.Combine(Models, "kokoro", "kokoro-v1.0.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "kokoro", "voices", "af_heart.bin"), "x");
        File.WriteAllText(Path.Combine(Models, "kokoro", "voices", "bm_george.bin"), "x");
        File.WriteAllText(Path.Combine(Models, "kokoro", "voices", "jf_alpha.bin"), "x");

        // Phonon (incomplete initially: voice file without .onnx -> MUST be ignored)
        Directory.CreateDirectory(Path.Combine(Models, "phonon", "voices"));
        File.WriteAllText(Path.Combine(Models, "phonon", "voices", "en_default.bin"), "x");

        // BlueTTS (complete: .onnx + voices/*.json)
        Directory.CreateDirectory(Path.Combine(Models, "bluetts", "voices"));
        File.WriteAllText(Path.Combine(Models, "bluetts", "bluetts.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "bluetts", "voices", "speaker1.json"), "{}");

        var scanner = new InstalledVoices(Models);
        var voices = scanner.Read();
        Assert.Equal(1, scanner.RebuildCount);

        // Second read hits cache.
        var voices2 = scanner.Read();
        Assert.Equal(1, scanner.RebuildCount);
        Assert.Equal(voices.Count, voices2.Count);

        // Piper complete present, partial absent.
        Assert.Contains(voices, v => v.RenderVoice == "piper:he_IL-shaul-medium" && v.Language == "he-il");
        Assert.DoesNotContain(voices, v => v.RenderVoice.Contains("partial"));

        // Kokoro language + gender mapping.
        Assert.Contains(voices, v => v.Name == "kokoro-af_heart" && v.Language == "en-us" && v.Gender == VoiceGender.Female && v.RenderVoice == "kokoro:af_heart");
        Assert.Contains(voices, v => v.Name == "kokoro-bm_george" && v.Language == "en-gb" && v.Gender == VoiceGender.Male && v.RenderVoice == "kokoro:bm_george");
        Assert.Contains(voices, v => v.Name == "kokoro-jf_alpha" && v.Language == "ja" && v.Gender == VoiceGender.Female);

        // Incomplete Phonon NOT listed until .onnx arrives.
        Assert.DoesNotContain(voices, v => v.RenderVoice.StartsWith("phonon:", StringComparison.Ordinal));

        // BlueTTS exposes all 7 supported languages with RenderLanguage.
        foreach (string blueLang in new[] { "he", "en", "es", "it", "de", "ru", "yi" })
        {
            Assert.Contains(voices, v =>
                v.Name == $"bluetts-speaker1-{blueLang}"
                && v.Language == blueLang
                && v.RenderLanguage == blueLang
                && v.RenderVoice == "bluetts:speaker1");
        }

        // Add Phonon .onnx -> cache invalidates automatically and Phonon voice appears!
        File.WriteAllText(Path.Combine(Models, "phonon", "phonon.onnx"), "x");
        var voices3 = scanner.Read();
        Assert.Equal(2, scanner.RebuildCount);
        Assert.Contains(voices3, v => v.Name == "phonon-en_default" && v.Language == "en-us" && v.RenderVoice == "phonon:en_default");
    }

    [Fact]
    public void M2_InstalledVoices_ignores_partial_Phonon_install_missing_mimi_or_tokenizer()
    {
        Directory.CreateDirectory(Path.Combine(Models, "phonon", "voices"));
        File.WriteAllText(Path.Combine(Models, "phonon", "model_int8.onnx"), "x");
        File.WriteAllBytes(Path.Combine(Models, "phonon", "voices", "broken.bin"), new byte[64]);

        var scanner = new InstalledVoices(Models);
        Assert.DoesNotContain(scanner.Read(), v => v.RenderVoice.StartsWith("phonon:", StringComparison.Ordinal));

        // Completing the required shared assets makes phonon:broken appear without recreating InstalledVoices.
        File.WriteAllText(Path.Combine(Models, "phonon", "model_int8.onnx_data"), "x");
        File.WriteAllText(Path.Combine(Models, "phonon", "mimi_decoder.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "phonon", "mimi_decoder.onnx_data"), "x");
        File.WriteAllText(Path.Combine(Models, "phonon", "tokenizer.json"), "{}");

        Assert.Contains(scanner.Read(), v => v.Name == "phonon-broken" && v.RenderVoice == "phonon:broken");
    }

    [Fact]
    public void VoiceList_Resolve_matches_kokoro_by_name_and_by_symbolic_gender()
    {
        var list = VoiceList.Build(
            supertonicStyles: [],
            piperVoiceIds: [],
            supertonicLanguages: [],
            kokoroVoiceIds: ["af_heart", "am_michael", "bm_george"],
            phononVoiceIds: ["en_default"],
            blueTtsVoiceIds: ["hebrew_main"]);

        var byName = VoiceList.Resolve(list, "kokoro-af_heart", null, null);
        Assert.NotNull(byName);
        Assert.Equal("kokoro:af_heart", byName.RenderVoice);

        var femaleUs = VoiceList.Resolve(list, null, "female1", "en-us");
        Assert.NotNull(femaleUs);
        Assert.Equal("kokoro:af_heart", femaleUs.RenderVoice);

        var maleGb = VoiceList.Resolve(list, null, "male1", "en-gb");
        Assert.NotNull(maleGb);
        Assert.Equal("kokoro:bm_george", maleGb.RenderVoice);

        var hebrew = VoiceList.Resolve(list, "bluetts-hebrew_main-he", null, null);
        Assert.NotNull(hebrew);
        Assert.Equal("bluetts:hebrew_main", hebrew.RenderVoice);
        Assert.Equal("he", hebrew.RenderLanguage);
    }

    [Fact]
    public void SpeechdInstall_count_voices_counts_all_five_engines_in_isolated_temp_store()
    {
        // Pure isolated bash invocation of count_voices — never touches ~/.config/speech-dispatcher.
        Directory.CreateDirectory(Path.Combine(Models, "voice_styles"));
        File.WriteAllText(Path.Combine(Models, "voice_styles", "M1.json"), "{}");

        string pDir = Path.Combine(Models, "piper", "he_IL-shaul-medium");
        Directory.CreateDirectory(pDir);
        File.WriteAllText(Path.Combine(pDir, "he_IL-shaul-medium.onnx"), "x");
        File.WriteAllText(Path.Combine(pDir, "he_IL-shaul-medium.onnx.json"), "{}");

        Directory.CreateDirectory(Path.Combine(Models, "kokoro", "voices"));
        File.WriteAllText(Path.Combine(Models, "kokoro", "kokoro.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "kokoro", "voices", "af_heart.bin"), "x");
        File.WriteAllText(Path.Combine(Models, "kokoro", "voices", "am_michael.bin"), "x");

        Directory.CreateDirectory(Path.Combine(Models, "phonon", "voices"));
        File.WriteAllText(Path.Combine(Models, "phonon", "phonon.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "phonon", "voices", "en_default.bin"), "x");

        // BlueTTS without .onnx must count 0!
        Directory.CreateDirectory(Path.Combine(Models, "bluetts", "voices"));
        File.WriteAllText(Path.Combine(Models, "bluetts", "voices", "s1.json"), "{}");

        string scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "build", "speechd-install.sh"));
        Assert.True(File.Exists(scriptPath), $"Missing script at {scriptPath}");

        // Extract and invoke count_voices only (never run main installer logic).
        string bashCmd = $"eval \"$(sed -n '/^count_voices()/,/^}}/p' '{scriptPath}')\"; count_voices '{_root}'";
        var psi = new ProcessStartInfo("bash", ["-euo", "pipefail", "-c", bashCmd])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd().Trim();
        string stderr = proc.StandardError.ReadToEnd().Trim();
        proc.WaitForExit();

        Assert.True(proc.ExitCode == 0, $"bash failed: {stderr}");
        // 1 Supertonic + 1 Piper + 2 Kokoro + 1 Phonon + 0 incomplete BlueTTS = 5.
        Assert.Equal("5", stdout);

        // Now add bluetts/*.onnx -> count becomes 6.
        File.WriteAllText(Path.Combine(Models, "bluetts", "bluetts.onnx"), "x");
        using var proc2 = Process.Start(psi)!;
        string stdout2 = proc2.StandardOutput.ReadToEnd().Trim();
        proc2.WaitForExit();
        Assert.Equal(0, proc2.ExitCode);
        Assert.Equal("6", stdout2);

        // Paired .bin + .json files with the same stem MUST deduplicate (count stays 6, not 8)!
        File.WriteAllText(Path.Combine(Models, "phonon", "voices", "en_default.json"), "{}");
        File.WriteAllText(Path.Combine(Models, "bluetts", "voices", "s1.bin"), "x");
        using var proc3 = Process.Start(psi)!;
        string stdout3 = proc3.StandardOutput.ReadToEnd().Trim();
        proc3.WaitForExit();
        Assert.Equal(0, proc3.ExitCode);
        Assert.Equal("6", stdout3);
    }

    [Fact]
    public void InstalledVoices_ignores_padded_whitespace_piper_directory_names()
    {
        string paddedDir = Path.Combine(Models, "piper", " en_US-padded ");
        Directory.CreateDirectory(paddedDir);
        File.WriteAllText(Path.Combine(paddedDir, " en_US-padded .onnx"), "x");
        File.WriteAllText(Path.Combine(paddedDir, " en_US-padded .onnx.json"), "{}");

        string goodDir = Path.Combine(Models, "piper", "en_US-lessac-medium");
        Directory.CreateDirectory(goodDir);
        File.WriteAllText(Path.Combine(goodDir, "en_US-lessac-medium.onnx"), "x");
        File.WriteAllText(Path.Combine(goodDir, "en_US-lessac-medium.onnx.json"), "{}");

        var voices = new InstalledVoices(Models).Read();
        Assert.DoesNotContain(voices, v => v.RenderVoice.Contains("padded"));
        Assert.Contains(voices, v => v.RenderVoice == "piper:en_US-lessac-medium");
    }
}
