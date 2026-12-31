using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Cross-platform architectural, NativeAOT, boundary, catalog, version, and CI
/// invariants for VibeSuperTonic. Runs on both Windows and Linux CI runners.
/// </summary>
public class ArchitectureAndPackagingInvariantTests
{
    private static readonly string CompiledRegexToken = "RegexOptions." + "Compiled";

    private static string LocateRepoRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
                continue;

            var dir = new DirectoryInfo(Path.GetFullPath(start));
            while (dir is not null)
            {
                string slnx = Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx");
                string props = Path.Combine(dir.FullName, "Directory.Build.props");
                if (File.Exists(slnx) && File.Exists(props))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate repository root containing VibeSuperTonic.linux.slnx and Directory.Build.props " +
            $"from AppContext.BaseDirectory='{AppContext.BaseDirectory}' or CWD='{Directory.GetCurrentDirectory()}'.");
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');

    private static IReadOnlyList<string> EnumerateCSharpFiles(string rootDir)
    {
        Assert.True(Directory.Exists(rootDir), $"Expected source directory missing: {NormalizePath(rootDir)}");
        return Directory.EnumerateFiles(rootDir, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                string norm = "/" + NormalizePath(path) + "/";
                return !norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                    && !norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(NormalizePath, StringComparer.Ordinal)
            .ToArray();
    }

    // -------------------------------------------------------------------------
    // 1. VibeSuperTonic.Core purity
    // -------------------------------------------------------------------------

    [Fact]
    public void Core_csproj_enforces_net10_portable_zero_packages_and_zero_internals_visible_to()
    {
        string root = LocateRepoRoot();
        string csprojPath = Path.Combine(root, "src", "VibeSuperTonic.Core", "VibeSuperTonic.Core.csproj");
        Assert.True(File.Exists(csprojPath), $"Missing {NormalizePath(csprojPath)}");

        XDocument doc = XDocument.Load(csprojPath);
        XElement rootEl = doc.Root ?? throw new InvalidOperationException("Empty Core csproj XML.");

        string? tfm = rootEl.Descendants().FirstOrDefault(e => e.Name.LocalName == "TargetFramework")?.Value.Trim();
        Assert.Equal("net10.0", tfm);

        string? portable = rootEl.Descendants().FirstOrDefault(e => e.Name.LocalName == "VstPortable")?.Value.Trim();
        Assert.Equal("true", portable, ignoreCase: true);

        XElement[] packages = rootEl.Descendants().Where(e => e.Name.LocalName == "PackageReference").ToArray();
        Assert.Empty(packages);

        XElement[] ivts = rootEl.Descendants().Where(e => e.Name.LocalName == "InternalsVisibleTo").ToArray();
        Assert.Empty(ivts);
    }

    [Fact]
    public void Core_sources_have_no_native_interop_or_reflection()
    {
        string root = LocateRepoRoot();
        string coreDir = Path.Combine(root, "src", "VibeSuperTonic.Core");
        IReadOnlyList<string> files = EnumerateCSharpFiles(coreDir);
        Assert.NotEmpty(files);

        var forbiddenPatterns = new (string Label, Regex Pattern)[]
        {
            ("NativeLibrary", new Regex(@"\bNativeLibrary\b", RegexOptions.CultureInvariant)),
            ("DllImport", new Regex(@"\bDllImport\b", RegexOptions.CultureInvariant)),
            ("LibraryImport", new Regex(@"\bLibraryImport\b", RegexOptions.CultureInvariant)),
            ("InternalsVisibleTo", new Regex(@"\bInternalsVisibleTo\b", RegexOptions.CultureInvariant)),
            ("MethodInfo", new Regex(@"\bMethodInfo\b", RegexOptions.CultureInvariant)),
            ("FieldInfo", new Regex(@"\bFieldInfo\b", RegexOptions.CultureInvariant)),
            ("PropertyInfo", new Regex(@"\bPropertyInfo\b", RegexOptions.CultureInvariant)),
            ("Activator.CreateInstance", new Regex(@"\bActivator\s*\.\s*CreateInstance\b", RegexOptions.CultureInvariant)),
            ("Assembly.Load", new Regex(@"\bAssembly\s*\.\s*Load\b", RegexOptions.CultureInvariant)),
            ("Type.GetType(", new Regex(@"\bType\s*\.\s*GetType\s*\(", RegexOptions.CultureInvariant)),
        };

        var violations = new List<string>();
        foreach (string file in files)
        {
            string rel = NormalizePath(Path.GetRelativePath(root, file));
            string stripped = StripCSharp(File.ReadAllText(file), stripStrings: false);
            foreach (var (label, pattern) in forbiddenPatterns)
            {
                foreach (Match match in pattern.Matches(stripped))
                {
                    int line = CountLineNumber(stripped, match.Index);
                    violations.Add($"{rel}:{line}: forbidden token '{label}'");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "VibeSuperTonic.Core must remain reflection-free and P/Invoke-free:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Core_sources_use_source_generated_json_without_reflection_options()
    {
        string root = LocateRepoRoot();
        string coreDir = Path.Combine(root, "src", "VibeSuperTonic.Core");
        IReadOnlyList<string> files = EnumerateCSharpFiles(coreDir);
        Assert.NotEmpty(files);

        var declaredContexts = new HashSet<string>(StringComparer.Ordinal);
        var strippedByFile = new List<(string RelPath, string Stripped)>(files.Count);
        var contextDeclRegex = new Regex(@"\bclass\s+(\w+)\s*:\s*JsonSerializerContext\b", RegexOptions.CultureInvariant);

        foreach (string file in files)
        {
            string rel = NormalizePath(Path.GetRelativePath(root, file));
            string stripped = StripCSharp(File.ReadAllText(file), stripStrings: true);
            strippedByFile.Add((rel, stripped));

            foreach (Match m in contextDeclRegex.Matches(stripped))
                declaredContexts.Add(m.Groups[1].Value);
        }

        Assert.NotEmpty(declaredContexts);

        var callRegex = new Regex(
            @"\bJsonSerializer\s*\.\s*(Serialize|Deserialize|SerializeToUtf8Bytes|SerializeAsync|DeserializeAsync)\b",
            RegexOptions.CultureInvariant);

        var violations = new List<string>();
        int checkedCalls = 0;

        foreach (var (rel, stripped) in strippedByFile)
        {
            foreach (Match m in callRegex.Matches(stripped))
            {
                int line = CountLineNumber(stripped, m.Index);
                if (!TryExtractInvocationArgs(stripped, m.Index + m.Length, out string? argsRaw, out string? genericArgs))
                {
                    violations.Add($"{rel}:{line}: could not parse JsonSerializer.{m.Groups[1].Value} invocation");
                    continue;
                }

                checkedCalls++;
                string collapsed = Regex.Replace(argsRaw!, @"\s+", " ").Trim();
                List<string> args = SplitTopLevelArgs(argsRaw!);

                bool hasOptions = args.Any(a =>
                    a.Contains("JsonSerializerOptions", StringComparison.Ordinal) ||
                    Regex.IsMatch(a, @"\b(PrettyOptions|IndentedJson)\b", RegexOptions.CultureInvariant));

                bool hasSourceGenContext = args.Any(a =>
                    Regex.IsMatch(a, @"\bjsonTypeInfo\b", RegexOptions.CultureInvariant) ||
                    IsKnownContextDefaultArg(a, declaredContexts));

                if (args.Count < 2 || hasOptions || !hasSourceGenContext)
                {
                    string gen = string.IsNullOrEmpty(genericArgs) ? "" : $"<{genericArgs}>";
                    violations.Add(
                        $"{rel}:{line}: JsonSerializer.{m.Groups[1].Value}{gen}({collapsed}) must supply a *JsonContext.Default / JsonTypeInfo<T> without JsonSerializerOptions");
                }
            }
        }

        Assert.True(checkedCalls > 0, "Expected at least one JsonSerializer call in VibeSuperTonic.Core.");
        Assert.True(violations.Count == 0,
            "All JsonSerializer calls in VibeSuperTonic.Core must use source-generated contexts:\n" + string.Join("\n", violations));
    }

    // -------------------------------------------------------------------------
    // 2. VibeSuperTonic.Onnx.Shared boundary & ORT 1.22.1 pin
    // -------------------------------------------------------------------------

    [Fact]
    public void OnnxShared_boundary_has_no_piper_espeak_gpl_or_libc_pinvoke()
    {
        string root = LocateRepoRoot();
        string sharedDir = Path.Combine(root, "src", "VibeSuperTonic.Onnx.Shared");
        IReadOnlyList<string> files = EnumerateCSharpFiles(sharedDir);
        Assert.NotEmpty(files);

        var codeOnlyPatterns = new (string Label, Regex Pattern)[]
        {
            ("using VibeSuperTonic.Piper", new Regex(@"\busing\s+VibeSuperTonic\.Piper\b", RegexOptions.CultureInvariant)),
            ("VibeSuperTonic.Piper", new Regex(@"\bVibeSuperTonic\.Piper\b", RegexOptions.CultureInvariant)),
            ("EspeakPhonemizer", new Regex(@"\bEspeakPhonemizer\b", RegexOptions.CultureInvariant)),
            ("EspeakLibrary", new Regex(@"\bEspeakLibrary\b", RegexOptions.CultureInvariant)),
            ("libespeak", new Regex(@"libespeak", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)),
            ("espeak-ng", new Regex(@"espeak-ng", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)),
            ("GPL", new Regex(@"GPL", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)),
        };

        var libcDllImportPattern = new Regex(
            @"\[\s*(?:DllImport|LibraryImport)\s*\(\s*""libc",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        var violations = new List<string>();
        foreach (string file in files)
        {
            string rel = NormalizePath(Path.GetRelativePath(root, file));
            string raw = File.ReadAllText(file);
            string commentsStripped = StripCSharp(raw, stripStrings: false);
            string commentsAndStringsStripped = StripCSharp(raw, stripStrings: true);

            foreach (var (label, pattern) in codeOnlyPatterns)
            {
                foreach (Match m in pattern.Matches(commentsAndStringsStripped))
                {
                    int line = CountLineNumber(commentsAndStringsStripped, m.Index);
                    violations.Add($"{rel}:{line}: forbidden reference '{label}'");
                }
            }

            foreach (Match m in libcDllImportPattern.Matches(commentsStripped))
            {
                int line = CountLineNumber(commentsStripped, m.Index);
                violations.Add($"{rel}:{line}: forbidden [DllImport(\"libc...\")]");
            }
        }

        Assert.True(violations.Count == 0,
            "VibeSuperTonic.Onnx.Shared must stay GPL/eSpeak/Piper/libc-PInvoke free:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Engine_and_OnnxOrt_projects_pin_VstOrtVersion_and_Engine_omits_Piper()
    {
        string root = LocateRepoRoot();
        var (vstVersion, vstOrtVersion) = ReadBuildProps(root);

        Assert.False(string.IsNullOrWhiteSpace(vstVersion), "<VstVersion> in Directory.Build.props must be non-empty.");
        Assert.Equal("1.22.1", vstOrtVersion);

        string engineCsproj = Path.Combine(root, "src", "VibeSuperTonic.Engine", "VibeSuperTonic.Engine.csproj");
        Assert.True(File.Exists(engineCsproj), $"Missing {NormalizePath(engineCsproj)}");
        XDocument engineDoc = XDocument.Load(engineCsproj);
        XElement engineRoot = engineDoc.Root ?? throw new InvalidOperationException("Empty Engine csproj XML.");

        bool hasPiperRef = engineRoot.Descendants()
            .Where(e => e.Name.LocalName is "ProjectReference" or "PackageReference" or "Reference" or "Compile")
            .Any(e => (e.Attribute("Include")?.Value ?? "").Contains("VibeSuperTonic.Piper", StringComparison.OrdinalIgnoreCase));
        Assert.False(hasPiperRef, "VibeSuperTonic.Engine.csproj must never reference VibeSuperTonic.Piper.");

        string? engineOrtVersion = engineRoot.Descendants()
            .Where(e => e.Name.LocalName == "PackageReference" &&
                        string.Equals(e.Attribute("Include")?.Value, "Microsoft.ML.OnnxRuntime.DirectML", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Attribute("Version")?.Value?.Trim())
            .FirstOrDefault();
        Assert.Equal("$(VstOrtVersion)", engineOrtVersion);

        string ortCsproj = Path.Combine(root, "src", "VibeSuperTonic.Onnx.Ort", "VibeSuperTonic.Onnx.Ort.csproj");
        Assert.True(File.Exists(ortCsproj), $"Missing {NormalizePath(ortCsproj)}");
        XDocument ortDoc = XDocument.Load(ortCsproj);
        XElement ortRoot = ortDoc.Root ?? throw new InvalidOperationException("Empty Onnx.Ort csproj XML.");

        string? linuxOrtVersion = ortRoot.Descendants()
            .Where(e => e.Name.LocalName == "PackageReference" &&
                        string.Equals(e.Attribute("Include")?.Value, "Microsoft.ML.OnnxRuntime.Gpu.Linux", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Attribute("Version")?.Value?.Trim())
            .FirstOrDefault();
        Assert.Equal("$(VstOrtVersion)", linuxOrtVersion);
    }

    // -------------------------------------------------------------------------
    // 3. Zero RegexOptions.Compiled under src/
    // -------------------------------------------------------------------------

    [Fact]
    public void No_RegexOptions_Compiled_in_src()
    {
        string root = LocateRepoRoot();
        string srcDir = Path.Combine(root, "src");
        IReadOnlyList<string> files = EnumerateCSharpFiles(srcDir);
        Assert.NotEmpty(files);

        var regex = new Regex(@"\bRegexOptions\s*\.\s*Compiled\b", RegexOptions.CultureInvariant);
        var violations = new List<string>();

        foreach (string file in files)
        {
            string rel = NormalizePath(Path.GetRelativePath(root, file));
            string stripped = StripCSharp(File.ReadAllText(file), stripStrings: true);
            foreach (Match m in regex.Matches(stripped))
            {
                int line = CountLineNumber(stripped, m.Index);
                violations.Add($"{rel}:{line}: {CompiledRegexToken}");
            }
        }

        Assert.True(violations.Count == 0,
            $"{CompiledRegexToken} is forbidden under src/ (NativeAOT / startup budget):\n" + string.Join("\n", violations));
    }

    // -------------------------------------------------------------------------
    // 4. Catalog, Manifest, Version & CI Pin Sync
    // -------------------------------------------------------------------------

    [Fact]
    public void Catalogs_and_packers_and_flathub_workflow_stay_in_sync()
    {
        string root = LocateRepoRoot();
        string catalogsTxtPath = Path.Combine(root, "build", "catalogs.txt");
        Assert.True(File.Exists(catalogsTxtPath), $"Missing {NormalizePath(catalogsTxtPath)}");

        var entries = new List<(string FileName, string? Validator)>();
        foreach (string rawLine in File.ReadAllLines(catalogsTxtPath))
        {
            string line = rawLine.Split('#', 2)[0].Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            string[] parts = line.Split(':', 2);
            string fileName = parts[0].Trim();
            string? validator = parts.Length > 1 ? parts[1].Trim() : null;
            Assert.False(string.IsNullOrWhiteSpace(fileName), $"Malformed entry in build/catalogs.txt: '{rawLine}'");
            entries.Add((fileName, string.IsNullOrWhiteSpace(validator) ? null : validator));
        }

        Assert.NotEmpty(entries);

        foreach (var (fileName, validator) in entries)
        {
            string catalogPath = Path.Combine(root, fileName);
            Assert.True(File.Exists(catalogPath), $"Catalog/manifest '{fileName}' listed in build/catalogs.txt missing at {NormalizePath(catalogPath)}");

            if (validator is not null)
            {
                string validatorPath = Path.Combine(root, "build", validator);
                Assert.True(File.Exists(validatorPath), $"Python validator '{validator}' listed in build/catalogs.txt missing at {NormalizePath(validatorPath)}");
            }
        }

        string licenseModelsPath = Path.Combine(root, "build", "LICENSE-MODELS.txt");
        Assert.True(File.Exists(licenseModelsPath), $"Missing {NormalizePath(licenseModelsPath)}");

        string[] referencingFiles =
        {
            "build/pack-tar.sh",
            "build/pack-zip.ps1",
            "build/check-composed-tree.sh",
            "build/check-zip-tree.ps1",
            ".github/workflows/flathub.yml",
        };

        foreach (string rel in referencingFiles)
        {
            string full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Missing {rel}");
            string text = File.ReadAllText(full);
            Assert.Contains("catalogs.txt", text, StringComparison.Ordinal);
            Assert.Contains("LICENSE-MODELS.txt", text, StringComparison.Ordinal);
        }

        string flathubText = File.ReadAllText(Path.Combine(root, ".github", "workflows", "flathub.yml"))
            .Replace("\r\n", "\n");
        Match pathsBlock = Regex.Match(
            flathubText,
            @"(?m)^[ \t]+paths:\s*\n((?:[ \t]+-[^\n]*\n)+)",
            RegexOptions.CultureInvariant);
        Assert.True(pathsBlock.Success, "Could not find on.push.paths block in .github/workflows/flathub.yml");
        string pathsSection = pathsBlock.Groups[1].Value;

        foreach (var (fileName, _) in entries)
        {
            Assert.Contains(fileName, pathsSection, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Version_and_ort_and_ci_pins_are_in_sync()
    {
        string root = LocateRepoRoot();
        var (vstVersion, vstOrtVersion) = ReadBuildProps(root);

        Assert.False(string.IsNullOrWhiteSpace(vstVersion), "<VstVersion> in Directory.Build.props must be non-empty.");
        Assert.Equal("1.22.1", vstOrtVersion);

        // 1. AUR PKGBUILD
        string pkgbuildPath = Path.Combine(root, "build", "aur", "PKGBUILD");
        Assert.True(File.Exists(pkgbuildPath), $"Missing {NormalizePath(pkgbuildPath)}");
        string pkgbuildText = File.ReadAllText(pkgbuildPath).Replace("\r\n", "\n");
        Match pkgverMatch = Regex.Match(pkgbuildText, @"(?m)^pkgver=([^\s#]+)");
        Assert.True(pkgverMatch.Success, "build/aur/PKGBUILD has no pkgver= line.");
        Assert.Equal(vstVersion, pkgverMatch.Groups[1].Value);

        // 2. AUR .SRCINFO
        string srcinfoPath = Path.Combine(root, "build", "aur", ".SRCINFO");
        Assert.True(File.Exists(srcinfoPath), $"Missing {NormalizePath(srcinfoPath)}");
        string srcinfoText = File.ReadAllText(srcinfoPath).Replace("\r\n", "\n");
        Match srcPkgver = Regex.Match(srcinfoText, @"(?m)^\s*pkgver\s*=\s*(\S+)");
        Assert.True(srcPkgver.Success, "build/aur/.SRCINFO has no pkgver line.");
        Assert.Equal(vstVersion, srcPkgver.Groups[1].Value);

        Match srcNoextract = Regex.Match(srcinfoText, @"(?m)^\s*noextract\s*=\s*(\S+)");
        Assert.True(srcNoextract.Success, "build/aur/.SRCINFO has no noextract line.");
        Assert.Equal($"VibeSuperTonic-{vstVersion}-x86_64.AppImage", srcNoextract.Groups[1].Value);

        // 3. Winget manifests
        string wingetDir = Path.Combine(
            root, "build", "winget", "manifests", "h", "HananelHazan", "VibeSuperTonic", vstVersion);
        Assert.True(Directory.Exists(wingetDir), $"Winget manifest folder missing for {vstVersion}: {NormalizePath(wingetDir)}");

        string[] wingetFiles =
        {
            "HananelHazan.VibeSuperTonic.yaml",
            "HananelHazan.VibeSuperTonic.installer.yaml",
            "HananelHazan.VibeSuperTonic.locale.en-US.yaml",
        };
        foreach (string wf in wingetFiles)
        {
            string wfPath = Path.Combine(wingetDir, wf);
            Assert.True(File.Exists(wfPath), $"Missing winget manifest: {NormalizePath(wfPath)}");
            string wfText = File.ReadAllText(wfPath).Replace("\r\n", "\n");
            Match pvMatch = Regex.Match(wfText, @"(?m)^PackageVersion:\s*(\S+)");
            Assert.True(pvMatch.Success, $"{wf} missing PackageVersion");
            Assert.Equal(vstVersion, pvMatch.Groups[1].Value);
        }

        string installerYaml = File.ReadAllText(Path.Combine(wingetDir, "HananelHazan.VibeSuperTonic.installer.yaml"))
            .Replace("\r\n", "\n");
        Match urlMatch = Regex.Match(installerYaml, @"(?m)^\s*InstallerUrl:\s*(\S+)");
        Assert.True(urlMatch.Success, "Winget installer.yaml missing InstallerUrl");
        Assert.Equal(
            $"https://github.com/Hananel-Hazan/VibeSuperTonic/releases/download/v{vstVersion}/VibeSuperTonic-{vstVersion}-win.zip",
            urlMatch.Groups[1].Value);

        // 4. AppStream metainfo newest <release version="...">
        string metainfoPath = Path.Combine(root, "build", "desktop", "io.github.hananel_hazan.VibeSuperTonic.metainfo.xml");
        Assert.True(File.Exists(metainfoPath), $"Missing {NormalizePath(metainfoPath)}");
        XDocument metainfoDoc = XDocument.Load(metainfoPath);
        string? newestRelease = metainfoDoc
            .Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "releases")?
            .Elements()
            .FirstOrDefault(e => e.Name.LocalName == "release")?
            .Attribute("version")?
            .Value
            .Trim();
        Assert.Equal(vstVersion, newestRelease);

        // 5. build/install-gpu.sh ORT pin
        string installGpuPath = Path.Combine(root, "build", "install-gpu.sh");
        Assert.True(File.Exists(installGpuPath), $"Missing {NormalizePath(installGpuPath)}");
        string installGpuText = File.ReadAllText(installGpuPath).Replace("\r\n", "\n");
        Match ortVersionMatch = Regex.Match(installGpuText, @"(?m)^ORT_VERSION=""([^""]+)""");
        Assert.True(ortVersionMatch.Success, "build/install-gpu.sh missing ORT_VERSION=\"...\"");
        Assert.Equal(vstOrtVersion, ortVersionMatch.Groups[1].Value);

        Match ortShaForMatch = Regex.Match(installGpuText, @"(?m)^ORT_SHA512_FOR=""([^""]+)""");
        Assert.True(ortShaForMatch.Success, "build/install-gpu.sh missing ORT_SHA512_FOR=\"...\"");
        Assert.Equal(vstOrtVersion, ortShaForMatch.Groups[1].Value);

        // 6. .github/workflows/build.yml CI invariants
        string buildYmlPath = Path.Combine(root, ".github", "workflows", "build.yml");
        Assert.True(File.Exists(buildYmlPath), $"Missing {NormalizePath(buildYmlPath)}");
        string buildYmlText = File.ReadAllText(buildYmlPath).Replace("\r\n", "\n");

        Assert.Contains("win-x86", buildYmlText, StringComparison.Ordinal);
        Assert.Contains("onnxruntime.dll", buildYmlText, StringComparison.Ordinal);
        Assert.Contains("check-version-sync.sh", buildYmlText, StringComparison.Ordinal);
        Assert.Contains("test-catalog-check-lib.py", buildYmlText, StringComparison.Ordinal);

        Assert.Matches(
            new Regex(@"(?m)dotnet\s+test\s+VibeSuperTonic\.linux\.slnx\b[^\n]*-m:1(?:\s|$)", RegexOptions.CultureInvariant),
            buildYmlText);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static (string VstVersion, string VstOrtVersion) ReadBuildProps(string root)
    {
        string propsPath = Path.Combine(root, "Directory.Build.props");
        Assert.True(File.Exists(propsPath), $"Missing {NormalizePath(propsPath)}");
        XDocument doc = XDocument.Load(propsPath);
        XElement rootEl = doc.Root ?? throw new InvalidOperationException("Empty Directory.Build.props XML.");

        string vstVersion = rootEl.Descendants().FirstOrDefault(e => e.Name.LocalName == "VstVersion")?.Value.Trim() ?? "";
        string vstOrtVersion = rootEl.Descendants().FirstOrDefault(e => e.Name.LocalName == "VstOrtVersion")?.Value.Trim() ?? "";
        return (vstVersion, vstOrtVersion);
    }

    private static int CountLineNumber(string text, int index)
    {
        int line = 1;
        int limit = Math.Min(index, text.Length);
        for (int i = 0; i < limit; i++)
        {
            if (text[i] == '\n')
                line++;
        }
        return line;
    }

    private static bool IsKnownContextDefaultArg(string arg, HashSet<string> declaredContexts)
    {
        foreach (string ctx in declaredContexts)
        {
            if (Regex.IsMatch(arg, $@"\b{Regex.Escape(ctx)}\s*\.\s*Default\b", RegexOptions.CultureInvariant))
                return true;
        }
        return Regex.IsMatch(arg, @"\b\w*JsonContext\s*\.\s*Default\b", RegexOptions.CultureInvariant);
    }

    private static bool TryExtractInvocationArgs(string code, int startAfterMethodName, out string? args, out string? genericArgs)
    {
        args = null;
        genericArgs = null;
        int i = SkipWhitespace(code, startAfterMethodName);

        if (i < code.Length && code[i] == '<')
        {
            int gStart = i + 1;
            int angleDepth = 1;
            i++;
            while (i < code.Length && angleDepth > 0)
            {
                if (code[i] == '<') angleDepth++;
                else if (code[i] == '>') angleDepth--;
                i++;
            }
            if (angleDepth != 0) return false;
            genericArgs = code[gStart..(i - 1)].Trim();
            i = SkipWhitespace(code, i);
        }

        if (i >= code.Length || code[i] != '(')
            return false;

        int argStart = i + 1;
        int parenDepth = 1;
        i++;
        while (i < code.Length && parenDepth > 0)
        {
            if (TrySkipStringOrChar(code, ref i))
                continue;
            if (code[i] == '(') parenDepth++;
            else if (code[i] == ')') parenDepth--;
            i++;
        }

        if (parenDepth != 0) return false;
        args = code[argStart..(i - 1)];
        return true;
    }

    private static List<string> SplitTopLevelArgs(string argsText)
    {
        var result = new List<string>();
        int paren = 0, bracket = 0, brace = 0;
        int start = 0;
        int i = 0;
        while (i < argsText.Length)
        {
            if (TrySkipStringOrChar(argsText, ref i))
                continue;

            char c = argsText[i];
            switch (c)
            {
                case '(': paren++; break;
                case ')': paren--; break;
                case '[': bracket++; break;
                case ']': bracket--; break;
                case '{': brace++; break;
                case '}': brace--; break;
                case ',' when paren == 0 && bracket == 0 && brace == 0:
                    result.Add(argsText[start..i].Trim());
                    start = i + 1;
                    break;
            }
            i++;
        }

        string tail = argsText[start..].Trim();
        if (tail.Length > 0 || result.Count > 0)
            result.Add(tail);
        return result;
    }

    private static int SkipWhitespace(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i]))
            i++;
        return i;
    }

    private static bool TrySkipStringOrChar(string s, ref int i)
    {
        char c = s[i];
        if (c == '\'')
        {
            i++;
            while (i < s.Length)
            {
                if (s[i] == '\\') { i += 2; continue; }
                if (s[i] == '\'') { i++; return true; }
                i++;
            }
            return true;
        }

        if (c == '@' && i + 1 < s.Length && s[i + 1] == '"')
        {
            i += 2;
            while (i < s.Length)
            {
                if (s[i] == '"')
                {
                    if (i + 1 < s.Length && s[i + 1] == '"') { i += 2; continue; }
                    i++;
                    return true;
                }
                i++;
            }
            return true;
        }

        if (c == '"')
        {
            int q = CountRun(s, i, '"');
            if (q >= 3)
            {
                i += q;
                while (i < s.Length)
                {
                    if (s[i] == '"')
                    {
                        int run = CountRun(s, i, '"');
                        if (run >= q) { i += run; return true; }
                        i += run;
                        continue;
                    }
                    i++;
                }
                return true;
            }

            i++;
            while (i < s.Length)
            {
                if (s[i] == '\\') { i += 2; continue; }
                if (s[i] == '"') { i++; return true; }
                i++;
            }
            return true;
        }

        return false;
    }

    private enum LexFrameKind
    {
        Code,
        NormalString,
        VerbatimString,
        RawString,
    }

    private struct LexFrame
    {
        public LexFrameKind Kind;
        public int QuoteCount;
        public int DollarCount;
        public int BraceDepth;
    }

    /// <summary>
    /// Strips C# comments (// and /* */) and optionally strips string/char literal
    /// contents (supporting normal, verbatim, interpolated, and raw string literals),
    /// preserving newline positions so reported line numbers remain exact.
    /// </summary>
    private static string StripCSharp(string source, bool stripStrings)
    {
        var sb = new StringBuilder(source.Length);
        var stack = new Stack<LexFrame>();
        stack.Push(new LexFrame { Kind = LexFrameKind.Code });

        int i = 0;
        int n = source.Length;

        while (i < n)
        {
            LexFrame top = stack.Peek();

            if (top.Kind == LexFrameKind.Code)
            {
                char c = source[i];

                // Line comment
                if (c == '/' && i + 1 < n && source[i + 1] == '/')
                {
                    sb.Append("  ");
                    i += 2;
                    while (i < n && source[i] != '\n')
                    {
                        sb.Append(source[i] == '\r' ? '\r' : ' ');
                        i++;
                    }
                    continue;
                }

                // Block comment
                if (c == '/' && i + 1 < n && source[i + 1] == '*')
                {
                    sb.Append("  ");
                    i += 2;
                    while (i < n)
                    {
                        if (source[i] == '*' && i + 1 < n && source[i + 1] == '/')
                        {
                            sb.Append("  ");
                            i += 2;
                            break;
                        }
                        sb.Append(source[i] is '\n' or '\r' ? source[i] : ' ');
                        i++;
                    }
                    continue;
                }

                // Interpolation expression end: '}' when nested inside an interpolated string
                if (c == '}' && stack.Count > 1)
                {
                    if (top.BraceDepth > 0)
                    {
                        top.BraceDepth--;
                        stack.Pop();
                        stack.Push(top);
                        sb.Append(c);
                        i++;
                        continue;
                    }

                    // Check if parent raw interpolated string needs multiple '}'
                    LexFrame popped = stack.Pop();
                    LexFrame parent = stack.Peek();
                    if (parent.Kind == LexFrameKind.RawString && parent.DollarCount > 1)
                    {
                        int closeBraces = CountRun(source, i, '}');
                        if (closeBraces >= parent.DollarCount)
                        {
                            sb.Append('}', parent.DollarCount);
                            i += parent.DollarCount;
                            continue;
                        }
                        // Otherwise not enough closing braces — push frame back
                        stack.Push(popped);
                        sb.Append(c);
                        i++;
                        continue;
                    }

                    sb.Append(c);
                    i++;
                    continue;
                }

                if (c == '{' && stack.Count > 1)
                {
                    top.BraceDepth++;
                    stack.Pop();
                    stack.Push(top);
                    sb.Append(c);
                    i++;
                    continue;
                }

                // Char literal
                if (c == '\'')
                {
                    sb.Append(c);
                    i++;
                    while (i < n)
                    {
                        char ch = source[i];
                        if (ch == '\\' && i + 1 < n)
                        {
                            sb.Append(stripStrings ? "  " : source.AsSpan(i, 2));
                            i += 2;
                            continue;
                        }
                        if (ch == '\'')
                        {
                            sb.Append('\'');
                            i++;
                            break;
                        }
                        sb.Append(stripStrings && ch is not ('\n' or '\r') ? ' ' : ch);
                        i++;
                    }
                    continue;
                }

                // Check string prefixes: $, @, $@, @$, $$, ... before '"'
                int prefixDollars = 0;
                bool hasAt = false;
                int p = i;
                while (p < n && (source[p] == '$' || source[p] == '@'))
                {
                    if (source[p] == '$') prefixDollars++;
                    else hasAt = true;
                    p++;
                }

                if (p < n && source[p] == '"')
                {
                    int quotes = CountRun(source, p, '"');
                    // Append prefix + opening quotes
                    sb.Append(source, i, p - i + quotes);
                    i = p + quotes;

                    if (quotes >= 3)
                    {
                        stack.Push(new LexFrame
                        {
                            Kind = LexFrameKind.RawString,
                            QuoteCount = quotes,
                            DollarCount = prefixDollars,
                        });
                    }
                    else if (hasAt)
                    {
                        stack.Push(new LexFrame
                        {
                            Kind = LexFrameKind.VerbatimString,
                            DollarCount = prefixDollars,
                        });
                    }
                    else
                    {
                        stack.Push(new LexFrame
                        {
                            Kind = LexFrameKind.NormalString,
                            DollarCount = prefixDollars,
                        });
                    }
                    continue;
                }

                sb.Append(c);
                i++;
                continue;
            }

            if (top.Kind == LexFrameKind.NormalString)
            {
                char c = source[i];
                if (c == '\\' && i + 1 < n)
                {
                    sb.Append(stripStrings ? "  " : source.AsSpan(i, 2));
                    i += 2;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('"');
                    stack.Pop();
                    i++;
                    continue;
                }
                if (top.DollarCount > 0 && c == '{')
                {
                    if (i + 1 < n && source[i + 1] == '{')
                    {
                        sb.Append(stripStrings ? "  " : "{{");
                        i += 2;
                        continue;
                    }
                    sb.Append('{');
                    stack.Push(new LexFrame { Kind = LexFrameKind.Code });
                    i++;
                    continue;
                }
                if (top.DollarCount > 0 && c == '}' && i + 1 < n && source[i + 1] == '}')
                {
                    sb.Append(stripStrings ? "  " : "}}");
                    i += 2;
                    continue;
                }
                sb.Append(stripStrings && c is not ('\n' or '\r') ? ' ' : c);
                i++;
                continue;
            }

            if (top.Kind == LexFrameKind.VerbatimString)
            {
                char c = source[i];
                if (c == '"')
                {
                    if (i + 1 < n && source[i + 1] == '"')
                    {
                        sb.Append(stripStrings ? "  " : "\"\"");
                        i += 2;
                        continue;
                    }
                    sb.Append('"');
                    stack.Pop();
                    i++;
                    continue;
                }
                if (top.DollarCount > 0 && c == '{')
                {
                    if (i + 1 < n && source[i + 1] == '{')
                    {
                        sb.Append(stripStrings ? "  " : "{{");
                        i += 2;
                        continue;
                    }
                    sb.Append('{');
                    stack.Push(new LexFrame { Kind = LexFrameKind.Code });
                    i++;
                    continue;
                }
                if (top.DollarCount > 0 && c == '}' && i + 1 < n && source[i + 1] == '}')
                {
                    sb.Append(stripStrings ? "  " : "}}");
                    i += 2;
                    continue;
                }
                sb.Append(stripStrings && c is not ('\n' or '\r') ? ' ' : c);
                i++;
                continue;
            }

            if (top.Kind == LexFrameKind.RawString)
            {
                char c = source[i];
                if (c == '"')
                {
                    int run = CountRun(source, i, '"');
                    if (run >= top.QuoteCount)
                    {
                        sb.Append('"', run);
                        stack.Pop();
                        i += run;
                        continue;
                    }
                    sb.Append(stripStrings ? new string(' ', run) : new string('"', run));
                    i += run;
                    continue;
                }
                if (top.DollarCount > 0 && c == '{')
                {
                    int run = CountRun(source, i, '{');
                    if (run >= top.DollarCount)
                    {
                        // If run >= 2 * DollarCount, e.g. 2 braces in $""" is literal? In C#, $""" uses { for interp and {{ is invalid unless $$"""
                        sb.Append('{', top.DollarCount);
                        stack.Push(new LexFrame { Kind = LexFrameKind.Code });
                        i += top.DollarCount;
                        continue;
                    }
                    sb.Append(stripStrings ? new string(' ', run) : new string('{', run));
                    i += run;
                    continue;
                }
                sb.Append(stripStrings && c is not ('\n' or '\r') ? ' ' : c);
                i++;
            }
        }

        return sb.ToString();
    }

    private static int CountRun(string s, int start, char ch)
    {
        int i = start;
        while (i < s.Length && s[i] == ch)
            i++;
        return i - start;
    }
}
