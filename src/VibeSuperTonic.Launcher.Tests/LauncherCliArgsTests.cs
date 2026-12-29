using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class LauncherCliArgsTests
{
    [Fact]
    public void EmptyArgs_LaunchesGui()
    {
        Assert.True(LauncherCliArgs.TryParse(Array.Empty<string>(), out var parsed, out var err));
        Assert.Null(err);
        Assert.Equal(LauncherCommand.Gui, parsed!.Command);
    }

    [Fact]
    public void Bench_WithTextMatchingFlagName_NeverTriggersUnregister()
    {
        // Regression for #117: `--bench --text --unregister` previously matched HasFlag("--unregister").
        string[] args = { "--bench", "--text", "--unregister", "--words", "250", "--voice", "F2" };
        Assert.True(LauncherCliArgs.TryParse(args, out var parsed, out var err));
        Assert.Null(err);
        Assert.Equal(LauncherCommand.Bench, parsed!.Command);
        Assert.Equal("--unregister", parsed.Text);
        Assert.Equal(250, parsed.Words);
        Assert.Equal("F2", parsed.Voice);
    }

    [Fact]
    public void ConflictingPrimaryCommands_AreRejected()
    {
        Assert.False(LauncherCliArgs.TryParse(new[] { "--register", "--unregister" }, out _, out var err1));
        Assert.Contains("conflicting", err1, StringComparison.OrdinalIgnoreCase);

        Assert.False(LauncherCliArgs.TryParse(new[] { "--bench", "--sweep" }, out _, out var err2));
        Assert.Contains("conflicting", err2, StringComparison.OrdinalIgnoreCase);

        Assert.False(LauncherCliArgs.TryParse(new[] { "--config", "--set", "onnxthreads=4" }, out _, out var err3));
        Assert.Contains("conflicting", err3, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Diag_WithOutPath_ParsesCleanly()
    {
        Assert.True(LauncherCliArgs.TryParse(new[] { "--diag", "--out", @"C:\tmp\bundle.zip" }, out var parsed, out var err));
        Assert.Null(err);
        Assert.Equal(LauncherCommand.Diag, parsed!.Command);
        Assert.Equal(@"C:\tmp\bundle.zip", parsed.OutPath);
    }

    [Fact]
    public void OutWithoutDiag_IsRejected()
    {
        Assert.False(LauncherCliArgs.TryParse(new[] { "--config", "--out", "x.zip" }, out _, out var err));
        Assert.Contains("--diag", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Set_MultiplePairs_ParsesAllInOrder()
    {
        Assert.True(LauncherCliArgs.TryParse(new[] { "--set", "onnxthreads=4", "--set", "language=de" }, out var parsed, out var err));
        Assert.Null(err);
        Assert.Equal(LauncherCommand.Set, parsed!.Command);
        Assert.Equal(2, parsed.Sets.Count);
        Assert.Equal(("onnxthreads", "4"), parsed.Sets[0]);
        Assert.Equal(("language", "de"), parsed.Sets[1]);
    }

    [Theory]
    [InlineData("--set")]
    [InlineData("--words")]
    [InlineData("--voice")]
    [InlineData("--text")]
    [InlineData("--out")]
    public void ValueFlagWithoutValue_IsRejected(string flag)
    {
        Assert.False(LauncherCliArgs.TryParse(new[] { flag }, out _, out var err));
        Assert.Contains("needs a value", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MalformedSetAndWords_AreRejected()
    {
        Assert.False(LauncherCliArgs.TryParse(new[] { "--set", "onnxthreads" }, out _, out var err1));
        Assert.Contains("<key>=<value>", err1, StringComparison.OrdinalIgnoreCase);

        Assert.False(LauncherCliArgs.TryParse(new[] { "--bench", "--words", "0" }, out _, out var err2));
        Assert.Contains("positive integer", err2, StringComparison.OrdinalIgnoreCase);

        Assert.False(LauncherCliArgs.TryParse(new[] { "--bench", "--words", "abc" }, out _, out var err3));
        Assert.Contains("positive integer", err3, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RegisterScopeConflict_AndModifierMismatch_AreRejected()
    {
        Assert.False(LauncherCliArgs.TryParse(new[] { "--register", "--all-users", "--this-user" }, out _, out var err1));
        Assert.Contains("cannot both", err1, StringComparison.OrdinalIgnoreCase);

        Assert.False(LauncherCliArgs.TryParse(new[] { "--voice", "M1" }, out _, out var err2));
        Assert.Contains("only applies to", err2, StringComparison.OrdinalIgnoreCase);

        Assert.False(LauncherCliArgs.TryParse(new[] { "config" }, out _, out var err3));
        Assert.Contains("unrecognised", err3, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("-?")]
    public void HelpFlags_SelectHelp(string flag)
    {
        Assert.True(LauncherCliArgs.TryParse(new[] { flag }, out var parsed, out var err));
        Assert.Null(err);
        Assert.Equal(LauncherCommand.Help, parsed!.Command);
    }

    [Fact]
    public void VersionFlag_SelectsVersion()
    {
        Assert.True(LauncherCliArgs.TryParse(new[] { "--version" }, out var parsed, out var err));
        Assert.Null(err);
        Assert.Equal(LauncherCommand.Version, parsed!.Command);
    }

    [Fact]
    public void CheckUpdatesAndHygieneFlags_ParseAndValidateModifiers()
    {
        Assert.True(LauncherCliArgs.TryParse(new[] { "--check-updates" }, out var upd, out var err1));
        Assert.Null(err1);
        Assert.Equal(LauncherCommand.CheckUpdates, upd!.Command);
        Assert.False(upd.Force);

        Assert.True(LauncherCliArgs.TryParse(new[] { "--check-updates", "--force" }, out var updForce, out var err2));
        Assert.Null(err2);
        Assert.Equal(LauncherCommand.CheckUpdates, updForce!.Command);
        Assert.True(updForce.Force);

        Assert.True(LauncherCliArgs.TryParse(new[] { "--hygiene", "--dry-run" }, out var hygDry, out var err3));
        Assert.Null(err3);
        Assert.Equal(LauncherCommand.Hygiene, hygDry!.Command);
        Assert.True(hygDry.DryRun);

        Assert.True(LauncherCliArgs.TryParse(new[] { "--cleanup" }, out var cleanup, out var err4));
        Assert.Null(err4);
        Assert.Equal(LauncherCommand.Hygiene, cleanup!.Command);
        Assert.False(cleanup.DryRun);

        // --dry-run must be rejected on other commands; primary conflicts rejected
        Assert.False(LauncherCliArgs.TryParse(new[] { "--check-updates", "--dry-run" }, out _, out var err5));
        Assert.Contains("--hygiene", err5, StringComparison.OrdinalIgnoreCase);

        Assert.False(LauncherCliArgs.TryParse(new[] { "--check-updates", "--hygiene" }, out _, out var err6));
        Assert.Contains("conflicting", err6, StringComparison.OrdinalIgnoreCase);
    }
}
