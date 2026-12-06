using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class SpeechTextCleanerTests
{
    [Fact]
    public void Plain_prose_takes_identity_zero_alloc_fast_path()
    {
        string prose = "The quick brown fox jumps over the lazy dog. Plain prose needs no edits!";
        var opts = new TextCleanupOptions();

        string cleaned = SpeechTextCleaner.Clean(prose, opts, out var map);
        Assert.Same(prose, cleaned);
        Assert.True(map.IsIdentity);
        Assert.Equal(prose.Length, map.SourceLength);
    }

    [Fact]
    public void Disabled_or_null_options_bypass_cleanup()
    {
        string noisy = "Check https://example.com and **bold** text.";
        string off = SpeechTextCleaner.Clean(noisy, new TextCleanupOptions { Enabled = false }, out var m1);
        Assert.Same(noisy, off);
        Assert.True(m1.IsIdentity);

        string nullOpts = SpeechTextCleaner.Clean(noisy, null, out var m2);
        Assert.Same(noisy, nullOpts);
        Assert.True(m2.IsIdentity);
    }

    [Fact]
    public void Rule1_fenced_code_blocks_support_label_skip_literal_and_protect_inner_urls_and_dividers()
    {
        string input = "Before.\n```python\nurl = 'https://example.com'\n# ====\nprint(1)\n```\nAfter.";

        string labeled = SpeechTextCleaner.Clean(input, new TextCleanupOptions { CodeBlocks = "label" }, out _);
        Assert.Contains("python code block", labeled);
        Assert.DoesNotContain("URL link", labeled);
        Assert.DoesNotContain("print", labeled);

        string custom = SpeechTextCleaner.Clean(input, new TextCleanupOptions
        {
            CodeBlocks = "label",
            CodeBlockLabel = "snippet",
        }, out _);
        Assert.Contains("python snippet", custom);

        string skipped = SpeechTextCleaner.Clean(input, new TextCleanupOptions { CodeBlocks = "skip" }, out _);
        Assert.DoesNotContain("code block", skipped);
        Assert.Contains("Before.", skipped);
        Assert.Contains("After.", skipped);

        string literal = SpeechTextCleaner.Clean(input, new TextCleanupOptions
        {
            CodeBlocks = "literal",
            Urls = "literal",
            Markdown = false,
            Dividers = false,
        }, out _);
        Assert.Contains("print(1)", literal);
    }

    [Fact]
    public void Rule2_timestamps_and_quoted_email_threads_are_opt_in()
    {
        string input = "[14:32:05] 2026-12-01T18:48:47Z Hello team.\nOn Mon, Alice wrote:\n> Old reply\n-----Original Message-----\nFrom: Bob";

        // Off by default: timestamps remain.
        string defaultOut = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Dividers = false, Markdown = false }, out _);
        Assert.Contains("14:32:05", defaultOut);

        // Opt-in enabled: stripped cleanly.
        string cleaned = SpeechTextCleaner.Clean(input, new TextCleanupOptions { TimestampsAndQuotes = true }, out _);
        Assert.Contains("Hello team.", cleaned);
        Assert.DoesNotContain("14:32:05", cleaned);
        Assert.DoesNotContain("2026-12-01T18:48:47Z", cleaned);
        Assert.DoesNotContain("Old reply", cleaned);
        Assert.DoesNotContain("From: Bob", cleaned);
    }

    [Fact]
    public void Rule3_markdown_links_formatting_headings_and_math_false_positive_guard()
    {
        string input = "### Heading\n> Quote with [GitHub](https://github.com/org/repo), **bold**, *italic*, `code`, ~~old~~, and 2 * 3 * 4.";
        string cleaned = SpeechTextCleaner.Clean(input, new TextCleanupOptions(), out _);

        Assert.Contains("Heading", cleaned);
        Assert.DoesNotContain("###", cleaned);
        Assert.DoesNotContain("> ", cleaned);
        // Markdown link wins over URL rule: keeps label, does not say "URL link".
        Assert.Contains("GitHub", cleaned);
        Assert.DoesNotContain("URL link", cleaned);
        Assert.Contains("bold", cleaned);
        Assert.Contains("italic", cleaned);
        Assert.Contains("code", cleaned);
        Assert.Contains("old", cleaned);
        Assert.DoesNotContain("**", cleaned);
        Assert.DoesNotContain("~~", cleaned);
        // Math expression untouched!
        Assert.Contains("2 * 3 * 4", cleaned);
    }

    [Fact]
    public void Rule4_urls_handle_modes_wikipedia_parens_mailto_and_trailing_punctuation()
    {
        string input = "See https://en.wikipedia.org/wiki/Rust_(programming_language). Visit www.github.com/org/repo, or mailto:alice@example.com!";

        string labelMode = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Urls = "label", UrlLabel = "web link" }, out _);
        Assert.Equal("See web link. Visit web link, or web link!", labelMode);

        string domainMode = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Urls = "domain" }, out _);
        Assert.Equal("See link to en.wikipedia.org. Visit link to github.com, or email at example.com!", domainMode);

        string skipMode = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Urls = "skip" }, out _);
        Assert.Equal("See . Visit , or !", skipMode);

        string literalMode = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Urls = "literal", Emails = "literal" }, out _);
        Assert.Same(input, literalMode);
    }

    [Fact]
    public void Rule5_emails_handle_modes_and_leave_at_handles_intact()
    {
        string input = "Contact alice.smith@example.org or ping @alice_dev on chat.";

        string labeled = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Emails = "label", EmailLabel = "mail" }, out _);
        Assert.Equal("Contact mail or ping @alice_dev on chat.", labeled);

        string domain = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Emails = "domain" }, out _);
        Assert.Equal("Contact email at example.org or ping @alice_dev on chat.", domain);

        string skipped = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Emails = "skip" }, out _);
        Assert.Equal("Contact  or ping @alice_dev on chat.", skipped);
    }

    [Fact]
    public void Rule6_dividers_and_table_borders_preserve_em_dash_and_ellipsis()
    {
        string input = "Intro -- wait --- really...\n| A | B |\n|---|---|\n========\n----\nEnd.";
        string cleaned = SpeechTextCleaner.Clean(input, new TextCleanupOptions(), out _);

        Assert.Contains("Intro -- wait --- really...", cleaned);
        Assert.DoesNotContain("====", cleaned);
        Assert.DoesNotContain("----", cleaned);
        Assert.DoesNotContain("|---|---|", cleaned);
        Assert.Contains("End.", cleaned);
    }

    [Fact]
    public void Rule7_hashes_uuids_and_deep_paths_preserve_and_or_and_dates()
    {
        string input = "ID 550e8400-e29b-41d4-a716-446655440000 commit a1b2c3d4e5f67890 file /home/user/docs/report.pdf and/or 2026/12/06.";
        string shortOut = SpeechTextCleaner.Clean(input, new TextCleanupOptions { HashesAndPaths = "short" }, out _);

        Assert.Contains("ID ID", shortOut);
        Assert.Contains("commit hash", shortOut);
        Assert.Contains("file report.pdf", shortOut);
        Assert.DoesNotContain("/home/user/docs/", shortOut);
        Assert.Contains("and/or", shortOut);
        Assert.Contains("2026/12/06", shortOut);

        string winPath = SpeechTextCleaner.Clean(@"Open C:\Users\Alice\Projects\notes.txt now.", new TextCleanupOptions { HashesAndPaths = "short" }, out _);
        Assert.Equal("Open notes.txt now.", winPath);
    }

    [Fact]
    public void Rule8_citations_are_opt_in()
    {
        string input = "Water boils at 100 C[1][2, 5–7][citation needed] as shown (Smith et al., 2021).";

        string off = SpeechTextCleaner.Clean(input, new TextCleanupOptions(), out _);
        Assert.Contains("[1]", off);

        string on = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Citations = true }, out _);
        Assert.DoesNotContain("[1]", on);
        Assert.DoesNotContain("[2, 5–7]", on);
        Assert.DoesNotContain("[citation needed]", on);
        Assert.DoesNotContain("(Smith et al., 2021)", on);
        Assert.Contains("Water boils at 100 C", on);
    }

    [Fact]
    public void Rule9_emojis_zwj_flags_and_pdf_ligatures_give_piper_parity()
    {
        string input = "A ﬁle with ﬂow, ﬀ, ﬃ, ﬄ, rocket 🚀, family 👨‍👩‍👧‍👦, flag 🇺🇸, thumbs 👍🏽, done!";
        string cleaned = SpeechTextCleaner.Clean(input, new TextCleanupOptions(), out _);

        Assert.Contains("A file with flow, ff, ffi, ffl", cleaned);
        Assert.DoesNotContain("🚀", cleaned);
        Assert.DoesNotContain("👨", cleaned);
        Assert.DoesNotContain("🇺🇸", cleaned);
        Assert.DoesNotContain("👍", cleaned);
        Assert.Contains("done!", cleaned);
    }

    [Fact]
    public void Rule10_split_identifiers_preserves_acronyms_when_enabled()
    {
        string input = "Use HTMLParser and getUserName with max_chunk_chars.";

        string off = SpeechTextCleaner.Clean(input, new TextCleanupOptions { Markdown = false }, out _);
        Assert.Same(input, off);

        string on = SpeechTextCleaner.Clean(input, new TextCleanupOptions { SplitIdentifiers = true, Markdown = false }, out _);
        Assert.Equal("Use HTML Parser and get User Name with max chunk chars.", on);
    }

    [Fact]
    public void TextOffsetMap_stays_exact_across_chained_pipeline_passes()
    {
        string source = "Visit https://example.com/very/long/path and check **important** 5 kg today.";
        var pron = new PronunciationsConfig
        {
            Enabled = true,
            Rules = [new PronunciationRule { Match = "kg", Replace = "kilograms", WholeWord = true }],
        };

        string spoken = SynthTextPipeline.Prepare(source, pron, null, out var map, "en", new TextCleanupOptions());
        Assert.Equal("Visit URL link and check important 5 kilograms today.", spoken);

        // "URL link" maps back to the full URL span in source!
        int urlRewritten = spoken.IndexOf("URL link", StringComparison.Ordinal);
        int urlSourceStart = source.IndexOf("https://", StringComparison.Ordinal);
        int urlSourceEnd = source.IndexOf(" and check", StringComparison.Ordinal);
        Assert.Equal(urlSourceStart, map.ToSource(urlRewritten));
        Assert.Equal(urlSourceEnd - urlSourceStart, map.SourceSpanLength(urlRewritten, "URL link".Length));

        // "important" inside **important** maps to its exact inner characters!
        int impRewritten = spoken.IndexOf("important", StringComparison.Ordinal);
        int impSource = source.IndexOf("important", StringComparison.Ordinal);
        Assert.Equal(impSource, map.ToSource(impRewritten));

        // "today" after all edits maps to its exact original source index!
        int todayRewritten = spoken.IndexOf("today", StringComparison.Ordinal);
        int todaySource = source.IndexOf("today", StringComparison.Ordinal);
        Assert.Equal(todaySource, map.ToSource(todayRewritten));
        Assert.Equal("today".Length, map.SourceSpanLength(todayRewritten, "today".Length));
    }
}
