using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed partial class UiReflectionGuardrailTests
{
    private static readonly (string Label, Func<Regex> GetRegex)[] ForbiddenRules =
    [
        (string.Concat("Get", "PrivateField"), PrivateFieldHelperRegex),
        (string.Concat("Invoke", "PrivateMethod"), PrivateMethodHelperRegex),
        (string.Concat("BindingFlags.", "NonPublic"), NonPublicFlagsRegex),
        (string.Concat(".Get", "Field / .Get", "Property / .Get", "Method("), ReflectionMemberLookupRegex),
    ];

    [GeneratedRegex("\\bGet" + "PrivateField\\b", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateFieldHelperRegex();

    [GeneratedRegex("\\bInvoke" + "PrivateMethod\\b", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateMethodHelperRegex();

    [GeneratedRegex("\\bBindingFlags\\s*\\.\\s*" + "NonPublic\\b", RegexOptions.CultureInvariant)]
    private static partial Regex NonPublicFlagsRegex();

    [GeneratedRegex("\\.\\s*Get" + "(?:Field|Property|Method)" + "\\s*\\(", RegexOptions.CultureInvariant)]
    private static partial Regex ReflectionMemberLookupRegex();

    [Fact]
    public void UiTests_contain_zero_private_reflection_calls()
    {
        string uiTestsDir = LocateUiTestsDirectory();
        var csFiles = Directory.EnumerateFiles(uiTestsDir, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                string norm = path.Replace('\\', '/');
                return !norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                    && !norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(csFiles);

        var violations = new List<string>();
        foreach (string file in csFiles)
        {
            string source = File.ReadAllText(file);
            string rel = Path.GetRelativePath(uiTestsDir, file).Replace('\\', '/');
            violations.AddRange(FindViolations(rel, source));
        }

        Assert.True(
            violations.Count == 0,
            "Found forbidden reflection usage in VibeSuperTonic.Ui.Tests:\n" + string.Join('\n', violations));
    }

    internal static List<string> FindViolations(string relPath, string source)
    {
        string stripped = StripComments(source);
        var matches = new List<(int Index, string Message)>();

        // FakeStorageFileProxy in TestHelpers.cs uses DispatchProxy.Invoke(MethodInfo?, ...),
        // which does not use any forbidden token; scan all files uniformly after stripping comments.
        foreach (var (label, getRegex) in ForbiddenRules)
        {
            foreach (Match match in getRegex().Matches(stripped))
            {
                int line = stripped.AsSpan(0, match.Index).Count('\n') + 1;
                matches.Add((match.Index, $"{relPath}:{line}: forbidden token '{label}'"));
            }
        }

        matches.Sort((a, b) => a.Index.CompareTo(b.Index));
        return matches.ConvertAll(m => m.Message);
    }

    [Fact]
    public void CommentStripper_ignores_comments_and_preserves_code_calls()
    {
        string sample = string.Join('\n',
            "// " + string.Concat("Get", "PrivateField") + " in line comment",
            "/* " + string.Concat("BindingFlags.", "NonPublic") + " in block comment */",
            "var s = \"https://example.com//not-a-comment\";",
            "var x = obj" + string.Concat(".Get", "Field(") + "\"_y\");");

        string stripped = StripComments(sample);
        Assert.DoesNotContain(string.Concat("Get", "PrivateField"), stripped, StringComparison.Ordinal);
        Assert.DoesNotContain(string.Concat("BindingFlags.", "NonPublic"), stripped, StringComparison.Ordinal);
        Assert.Contains("https://example.com//not-a-comment", stripped, StringComparison.Ordinal);
        Assert.Contains(string.Concat(".Get", "Field("), stripped, StringComparison.Ordinal);
    }

    [Fact]
    public void CommentStripper_preserves_interpolated_string_holes_with_comment_tokens()
    {
        string sample = string.Join('\n',
            "var s = $\"x {Helper(\"/*\")}\";",
            "var t = $@\"x {Helper(@\"/*\")}\";",
            "var u = @$\"x {Helper(\"//\")}\";",
            "var r = $\"\"\"x {Helper(\"\"\"/*\"\"\")}\"\"\";",
            "var e = $\"{{ {Helper(\"/*\")} }}\";",
            "var n = $\"x {a switch { 1 => \"/*\", _ => \"//\" }}\";",
            "var y = obj" + string.Concat(".Get", "Field(") + "\"_x\");");

        string stripped = StripComments(sample);
        Assert.Contains("var s = $\"x {Helper(\"/*\")}\";", stripped, StringComparison.Ordinal);
        Assert.Contains("var t = $@\"x {Helper(@\"/*\")}\";", stripped, StringComparison.Ordinal);
        Assert.Contains("var u = @$\"x {Helper(\"//\")}\";", stripped, StringComparison.Ordinal);
        Assert.Contains("var r = $\"\"\"x {Helper(\"\"\"/*\"\"\")}\"\"\";", stripped, StringComparison.Ordinal);
        Assert.Contains("var e = $\"{{ {Helper(\"/*\")} }}\";", stripped, StringComparison.Ordinal);
        Assert.Contains("var n = $\"x {a switch { 1 => \"/*\", _ => \"//\" }}\";", stripped, StringComparison.Ordinal);

        List<string> violations = FindViolations("Sample.cs", sample);
        Assert.Single(violations);
        Assert.StartsWith("Sample.cs:7:", violations[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Scanner_catches_whitespace_newline_and_comment_gap_evasions()
    {
        string sample = string.Join('\n',
            "var a = obj" + string.Concat(".Get", "Property (\"Value\");"),
            "var b = obj.",
            string.Concat("Get", "Field(\"_x\");"),
            "var c = obj" + string.Concat(".Get", "Method /* comment */ (\"M\");"),
            "var d = " + string.Concat("BindingFlags.", "\n", "NonPublic;"));

        List<string> violations = FindViolations("Sample.cs", sample);
        Assert.Equal(4, violations.Count);
        Assert.StartsWith("Sample.cs:1:", violations[0], StringComparison.Ordinal);
        Assert.StartsWith("Sample.cs:2:", violations[1], StringComparison.Ordinal);
        Assert.StartsWith("Sample.cs:4:", violations[2], StringComparison.Ordinal);
        Assert.StartsWith("Sample.cs:5:", violations[3], StringComparison.Ordinal);
    }

    private static string LocateUiTestsDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
            {
                string uiTests = Path.Combine(dir.FullName, "src", "VibeSuperTonic.Ui.Tests");
                if (Directory.Exists(uiTests))
                    return uiTests;
            }
            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate repository root containing VibeSuperTonic.linux.slnx starting from '{AppContext.BaseDirectory}'.");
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
    /// Strips C# line (<c>//</c>) and block (<c>/* ... */</c>) comments while preserving
    /// line numbers and avoiding false matches inside string/char/verbatim/raw/interpolated literals.
    /// </summary>
    internal static string StripComments(string source)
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

                // Block comment (preserve newlines for accurate line numbering)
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

                // Char literal ('...')
                if (c == '\'')
                {
                    sb.Append(c);
                    i++;
                    while (i < n)
                    {
                        char cc = source[i];
                        if (cc == '\\' && i + 1 < n)
                        {
                            sb.Append(source.AsSpan(i, 2));
                            i += 2;
                            continue;
                        }
                        sb.Append(cc);
                        i++;
                        if (cc == '\'')
                            break;
                    }
                    continue;
                }

                // String literal prefixes: $, @, $@, @$, $$, ... before '"'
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
                    sb.Append(source.AsSpan(i, 2));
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
                        sb.Append("{{");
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
                    sb.Append("}}");
                    i += 2;
                    continue;
                }
                sb.Append(c);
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
                        sb.Append("\"\"");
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
                        sb.Append("{{");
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
                    sb.Append("}}");
                    i += 2;
                    continue;
                }
                sb.Append(c);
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
                    sb.Append('"', run);
                    i += run;
                    continue;
                }
                if (top.DollarCount > 0 && c == '{')
                {
                    int run = CountRun(source, i, '{');
                    if (run >= top.DollarCount)
                    {
                        int literalBraces = run - top.DollarCount;
                        if (literalBraces > 0)
                            sb.Append('{', literalBraces);
                        sb.Append('{', top.DollarCount);
                        stack.Push(new LexFrame { Kind = LexFrameKind.Code });
                        i += run;
                        continue;
                    }
                    sb.Append('{', run);
                    i += run;
                    continue;
                }
                sb.Append(c);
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
