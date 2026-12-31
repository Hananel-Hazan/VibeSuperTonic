using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Synthesis.Piper;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Phase 2 Milestone 2 NativeAOT / startup guardrail:
/// verifies zero compiled-regex flags remain anywhere under <c>src/</c>,
/// verifies all static regexes use <c>[GeneratedRegex]</c> source generation,
/// and verifies fast-path character guards stay aligned with generated regexes.
/// </summary>
public sealed class GeneratedRegexAotTests
{
    private const string ForbiddenCompiledRegexFlag = "RegexOptions." + "Compiled";

    [Fact]
    public void Core_OnnxShared_and_Piper_contain_zero_RegexOptions_Compiled_and_use_GeneratedRegex_for_static_patterns()
    {
        string? repoRoot = TryFindRepoRoot();
        if (repoRoot is null)
            return; // Isolated binary-only test execution without source tree.

        string srcDir = Path.Combine(repoRoot, "src");
        var compiledHits = new List<string>();
        if (Directory.Exists(srcDir))
        {
            foreach (string file in EnumerateSourceFiles(srcDir))
            {
                string code = StripLineComments(File.ReadAllText(file));
                if (code.Contains(ForbiddenCompiledRegexFlag, StringComparison.Ordinal))
                    compiledHits.Add(Path.GetRelativePath(repoRoot, file));
            }
        }

        Assert.True(
            compiledHits.Count == 0,
            $"Found unexpected {ForbiddenCompiledRegexFlag} occurrences (expected 0 — static patterns must use [GeneratedRegex] and dynamic patterns omit Compiled): " +
            string.Join(", ", compiledHits));

        // Verify all static regex classes carry [GeneratedRegex] and no static `new Regex(...)` remains.
        string[] staticRegexFiles =
        [
            "src/VibeSuperTonic.Core/Synthesis/BlueTts/BlueTtsIpaText.cs",
            "src/VibeSuperTonic.Core/Text/HebrewTextNormalizer.cs",
            "src/VibeSuperTonic.Core/Synthesis/Piper/PhonikudG2p.cs",
            "src/VibeSuperTonic.Core/Text/SpeechTextCleaner.cs",
            "src/VibeSuperTonic.Core/Text/SpeechNumberNormalizer.cs",
            "src/VibeSuperTonic.Core/Synthesis/Phonon/PhononTextPreprocessor.cs",
            "src/VibeSuperTonic.Core/Synthesis/Kokoro/KokoroTextNormalizer.cs",
            "src/VibeSuperTonic.Core/Text/SentenceChunker.cs",
            "src/VibeSuperTonic.Onnx.Shared/BlueTts/RenikudPlusPhonemizer.cs",
            "src/VibeSuperTonic.Onnx.Shared/Piper/PhonikudPhonemizer.cs",
            "src/VibeSuperTonic.Onnx.Shared/Supertonic/SupertonicSynthesizer.cs",
            "src/VibeSuperTonic.Piper/EspeakPhonemizer.cs",
        ];

        foreach (string rel in staticRegexFiles)
        {
            string full = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Expected source file missing: {rel}");
            string code = StripLineComments(File.ReadAllText(full));
            Assert.Contains("[GeneratedRegex", code, StringComparison.Ordinal);

            // PhonikudG2p.HyperPhonemesRx intentionally uses RegexOptions.NonBacktracking (unsupported by [GeneratedRegex]).
            bool allowNonBacktracking = rel.EndsWith("PhonikudG2p.cs", StringComparison.Ordinal);
            if (!allowNonBacktracking)
            {
                Assert.DoesNotMatch(
                    new Regex(@"\bRegex\s+\w+\s*=\s*new\b", RegexOptions.CultureInvariant),
                    code);
                Assert.DoesNotContain("new Regex(", code, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void PhonikudG2p_RemoveNikud_strips_isolated_hatama_and_nikud_haser_marks()
    {
        Assert.Equal("", PhonikudG2p.RemoveNikud("\u05AB\u05AF"));
        Assert.Equal("", PhonikudG2p.RemoveNikud("\u05AB"));
        Assert.Equal("", PhonikudG2p.RemoveNikud("\u05AF"));
        Assert.Equal("abcdef", PhonikudG2p.RemoveNikud("abc\u05ABdef\u05AF"));
        Assert.Equal("a", PhonikudG2p.Phonemize("a\u05AB\u05AF", usePostNormalize: false));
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
        Regex.Replace(source, @"//.*$", string.Empty, RegexOptions.Multiline);

    private static string? TryFindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
