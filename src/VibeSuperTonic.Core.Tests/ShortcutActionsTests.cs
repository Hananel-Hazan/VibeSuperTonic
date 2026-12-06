using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Ipc;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Keeps <see cref="ShortcutActions.All"/> locked 1-for-1 to <c>build/keybindings.sh</c>
/// and <see cref="CtlArgs.Parse"/>.
/// </summary>
public sealed class ShortcutActionsTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static string[] ParseBashArray(string script, string arrayName)
    {
        var blockMatch = Regex.Match(
            script,
            $@"^{Regex.Escape(arrayName)}=\((?<body>.*?)\)",
            RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(blockMatch.Success, $"Array {arrayName} not found in build/keybindings.sh");

        var items = new List<string>();
        var tokenRegex = new Regex(@"""(?<dq>(?:\\.|[^""])*)""|'(?<sq>[^']*)'");
        foreach (Match m in tokenRegex.Matches(blockMatch.Groups["body"].Value))
        {
            if (m.Groups["dq"].Success)
                items.Add(m.Groups["dq"].Value.Replace("\\\"", "\"").Replace("\\`", "`"));
            else
                items.Add(m.Groups["sq"].Value);
        }
        return items.ToArray();
    }

    [Fact]
    public void Canonical_table_has_8_unique_actions_and_case_insensitive_lookup()
    {
        Assert.Equal(8, ShortcutActions.All.Count);
        Assert.Equal(8, ShortcutActions.All.Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var action in ShortcutActions.All)
        {
            Assert.Same(action, ShortcutActions.FindById(action.Id));
            Assert.Same(action, ShortcutActions.FindById(action.Id.ToLowerInvariant()));
            Assert.Same(action, ShortcutActions.FindById("  " + action.Id.ToUpperInvariant() + " "));
            Assert.False(string.IsNullOrWhiteSpace(action.DefaultPortalTrigger));
        }

        Assert.Null(ShortcutActions.FindById(null));
        Assert.Null(ShortcutActions.FindById(""));
        Assert.Null(ShortcutActions.FindById("NotAnAction"));
    }

    [Fact]
    public void Every_shortcut_CtlCommandArgs_parses_cleanly_and_matches_BuildRequest()
    {
        foreach (var action in ShortcutActions.All)
        {
            string[] tokens = action.CtlCommandArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var parsed = CtlArgs.Parse(tokens);
            Assert.Equal(CtlOutcome.Run, parsed.Outcome);

            var built = action.BuildRequest();
            Assert.Equal(parsed.Verb, built.Verb);
            Assert.Equal(parsed.FromClipboard ? true : null, built.Clipboard);
            Assert.Equal(parsed.SeekSentences, built.Sentences);
            Assert.Equal(parsed.RateSteps, built.RateSteps);
            if (parsed.Verb == RequestVerb.Rate)
                Assert.Equal(parsed.RateAbsolute, built.RateAbsolute);
        }
    }

    [Fact]
    public void Matches_build_keybindings_sh_arrays_entry_for_entry()
    {
        string path = Path.Combine(RepoRoot(), "build", "keybindings.sh");
        string script = File.ReadAllText(path);

        string[] names = ParseBashArray(script, "VST_KB_NAMES");
        string[] verbs = ParseBashArray(script, "VST_KB_VERBS");
        string[] gtkAccels = ParseBashArray(script, "VST_KB_ACCELS");
        string[] kdeActions = ParseBashArray(script, "VST_KB_KDE_ACTIONS");
        string[] kdeAccels = ParseBashArray(script, "VST_KB_KDE_ACCELS");
        string[] kdeAlts = ParseBashArray(script, "VST_KB_KDE_ALT_ACCELS");
        string[] kdeLabels = ParseBashArray(script, "VST_KB_KDE_ACTION_NAMES");

        Assert.Equal(ShortcutActions.All.Select(a => a.Id), kdeActions);
        Assert.Equal(ShortcutActions.All.Select(a => a.Label), kdeLabels);
        Assert.Equal(ShortcutActions.All.Select(a => a.FullName), names);
        Assert.Equal(ShortcutActions.All.Select(a => a.CtlCommandArgs), verbs);
        Assert.Equal(ShortcutActions.All.Select(a => a.DefaultGtkAccel), gtkAccels);
        Assert.Equal(ShortcutActions.All.Select(a => a.DefaultKdeAccel), kdeAccels);
        Assert.Equal(ShortcutActions.All.Select(a => a.DefaultKdeAltAccel ?? ""), kdeAlts);
    }
}
