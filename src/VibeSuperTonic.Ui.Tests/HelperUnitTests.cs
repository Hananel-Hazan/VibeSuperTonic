using System.Text.Json.Nodes;
using Avalonia.Input;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Ui.Tests;

public sealed class HelperUnitTests
{
    [Fact]
    public void ReaderSlice_NeedsReslice_guards_left_and_right_edges()
    {
        Assert.False(ReaderSlice.NeedsReslice(0, 500, 1_000, 12_000, 3_000));
        Assert.False(ReaderSlice.NeedsReslice(8_000, 19_500, 20_000, 12_000, 3_000));
        Assert.True(ReaderSlice.NeedsReslice(0, 9_500, 20_000, 12_000, 3_000));
        Assert.True(ReaderSlice.NeedsReslice(8_000, 9_500, 20_000, 12_000, 3_000));
        Assert.True(ReaderSlice.NeedsReslice(-1, 0, 100));
        Assert.False(ReaderSlice.NeedsReslice(0, 0, 0));
    }

    [Fact]
    public void ReaderSlice_ComputeSlice_clamps_within_document()
    {
        Assert.Equal((0, 500), ReaderSlice.ComputeSlice(200, 500, 12_000));
        Assert.Equal((0, 12_000), ReaderSlice.ComputeSlice(1_000, 20_000, 12_000));
        Assert.Equal((8_000, 12_000), ReaderSlice.ComputeSlice(19_000, 20_000, 12_000));
    }

    [Fact]
    public void ReaderNavigation_ClampSeekOffset_clamps_to_valid_range()
    {
        Assert.Equal(0, ReaderNavigation.ClampSeekOffset(0, 0));
        Assert.Equal(0, ReaderNavigation.ClampSeekOffset(-5, 10));
        Assert.Equal(5, ReaderNavigation.ClampSeekOffset(5, 10));
        Assert.Equal(9, ReaderNavigation.ClampSeekOffset(10, 10));
        Assert.Equal(9, ReaderNavigation.ClampSeekOffset(99, 10));
    }

    [Fact]
    public void ReaderNavigation_NextOffset_handles_word_line_and_document_moves()
    {
        const string text = "don't stop\nwell-known test";
        // Ctrl+Right treats "don't" as a single word using BoundaryPlanner.IsWordChar
        int word2 = ReaderNavigation.NextOffset(text, 0, Key.Right, KeyModifiers.Control);
        Assert.Equal(6, word2);

        // Ctrl+Left from inside "stop" lands at 's' (6)
        Assert.Equal(6, ReaderNavigation.NextOffset(text, 8, Key.Left, KeyModifiers.Control));

        // End on line 0 lands before '\n' (10)
        Assert.Equal(10, ReaderNavigation.NextOffset(text, 2, Key.End, KeyModifiers.None));

        // Down from col 2 on line 0 lands at col 2 on line 1 (11 + 2 = 13)
        int down = ReaderNavigation.NextOffset(text, 2, Key.Down, KeyModifiers.None);
        Assert.Equal(13, down);

        // Home on line 1 lands at 11
        Assert.Equal(11, ReaderNavigation.NextOffset(text, down, Key.Home, KeyModifiers.None));

        // Ctrl+Home -> 0, Ctrl+End -> text.Length
        Assert.Equal(0, ReaderNavigation.NextOffset(text, down, Key.Home, KeyModifiers.Control));
        Assert.Equal(text.Length, ReaderNavigation.NextOffset(text, 0, Key.End, KeyModifiers.Control));
    }

    [Fact]
    public void ReaderHistory_Push_deduplicates_and_bounds()
    {
        var texts = new List<string>();
        var display = new List<string>();

        ReaderHistory.Push(texts, display, "", s => s, limit: 2);
        Assert.Empty(texts);

        ReaderHistory.Push(texts, display, "first", s => s.ToUpperInvariant(), limit: 2);
        ReaderHistory.Push(texts, display, "second", s => s.ToUpperInvariant(), limit: 2);
        ReaderHistory.Push(texts, display, "first", s => s.ToUpperInvariant(), limit: 2);

        Assert.Equal(["first", "second"], texts);
        Assert.Equal(["FIRST", "SECOND"], display);

        ReaderHistory.Push(texts, display, "third", s => s.ToUpperInvariant(), limit: 2);
        Assert.Equal(["third", "first"], texts);
    }

    [Fact]
    public void PronunciationRuleImport_validates_all_6_fields_and_merges_safely()
    {
        var incoming = new JsonArray
        {
            JsonValue.Create(123),
            new JsonObject { ["Match"] = "" },
            new JsonObject { ["Match"] = "a", ["Replace"] = 99 },
            new JsonObject { ["Match"] = "b", ["Notes"] = 42 },
            new JsonObject { ["Match"] = "c", ["Enabled"] = "yes" },
            new JsonObject { ["Match"] = "d", ["WholeWord"] = 1 },
            new JsonObject { ["Match"] = "e", ["CaseSensitive"] = "no" },
            new JsonObject { ["Match"] = "f", ["IsRegex"] = "yes" },
            new JsonObject { ["Match"] = "kg", ["Replace"] = "kilograms" },
            new JsonObject { ["Match"] = "kg", ["Replace"] = "kilograms" },
            new JsonObject { ["Match"] = "kg", ["Replace"] = "kilograms", ["IsRegex"] = true },
        };

        var existing = new List<JsonObject>
        {
            new() { ["Match"] = "Dr.", ["Replace"] = "Doctor" },
        };

        var (added, invalid) = PronunciationRuleImport.Merge(existing, incoming);
        Assert.Equal(8, invalid);
        Assert.Equal(2, added.Count);
        var addedLiteral = added[0];
        Assert.Equal("kg", PronunciationRuleImport.SafeString(addedLiteral, "Match"));
        Assert.Equal("kilograms", PronunciationRuleImport.SafeString(addedLiteral, "Replace"));
        Assert.Equal("", PronunciationRuleImport.SafeString(addedLiteral, "Notes"));
        Assert.True(PronunciationRuleImport.SafeBool(addedLiteral, "Enabled"));
        Assert.True(PronunciationRuleImport.SafeBool(addedLiteral, "WholeWord"));
        Assert.True(PronunciationRuleImport.SafeBool(addedLiteral, "CaseSensitive"));
        Assert.False(PronunciationRuleImport.SafeBool(addedLiteral, "IsRegex", false));

        var addedRegex = added[1];
        Assert.Equal("kg", PronunciationRuleImport.SafeString(addedRegex, "Match"));
        Assert.True(PronunciationRuleImport.SafeBool(addedRegex, "IsRegex", false));
    }

    [Fact]
    public void VoiceDownloadTracker_tracks_bare_and_qualified_ids_and_resets()
    {
        var tracker = new VoiceDownloadTracker();
        Assert.False(tracker.IsActive);

        Assert.True(tracker.TryBegin("piper:en_US-ljspeech-high"));
        Assert.False(tracker.TryBegin("piper:en_GB-cori-high"));
        Assert.True(tracker.IsDownloading("piper:en_US-ljspeech-high"));
        Assert.True(tracker.IsDownloading("en_US-ljspeech-high"));
        Assert.False(tracker.IsDownloading("piper:en_GB-cori-high"));

        // Daemon emits bare voice ID in VoiceProgress
        tracker.Update(new VoiceProgress("en_US-ljspeech-high", "model.onnx", 5 * 1024 * 1024, 10 * 1024 * 1024));
        Assert.Equal(0.5, tracker.ProgressFraction, precision: 3);
        Assert.Equal("5/10 MB", tracker.StatusText);

        // Unrelated voice progress is ignored
        tracker.Update(new VoiceProgress("other-voice", "model.onnx", 9 * 1024 * 1024, 10 * 1024 * 1024));
        Assert.Equal(0.5, tracker.ProgressFraction, precision: 3);

        // Log message updates StatusText without resetting fraction
        tracker.Update(new VoiceProgress("en_US-ljspeech-high", Message: "verifying checksum…"));
        Assert.Equal("verifying checksum…", tracker.StatusText);

        tracker.Complete();
        Assert.False(tracker.IsActive);
        Assert.Equal(0, tracker.ProgressFraction);
        Assert.Equal("", tracker.StatusText);

        // Updates after Complete are ignored
        tracker.Update(new VoiceProgress("en_US-ljspeech-high", "model.onnx", 10, 10));
        Assert.False(tracker.IsActive);
    }

    [Fact]
    public void VoiceDownloadTracker_ignores_whitespace_VoiceId_without_throwing()
    {
        var tracker = new VoiceDownloadTracker();
        Assert.False(tracker.TryBegin("   "));
        Assert.False(tracker.IsActive);

        Assert.True(tracker.TryBegin("piper:en_US-ljspeech-high"));
        Assert.False(tracker.IsDownloading("   "));

        tracker.Update(new VoiceProgress("   ", "model.onnx", 1024, 2048));
        Assert.Equal(0, tracker.ProgressFraction);
        Assert.Equal("", tracker.StatusText);
    }

    [Fact]
    public void StatusFormat_formats_zero_as_auto_and_nonzero_with_threads()
    {
        Assert.Equal("auto", StatusFormat.FormatThreads(0));
        Assert.Equal("4 threads", StatusFormat.FormatThreads(4));
    }
}
