using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class Stage1PhonikudUiTests
{
    [AvaloniaFact]
    public async Task VoicesTab_samples_he_IL_shaul_phonikud_in_Hebrew_and_displays_RAM_and_NC_licence()
    {
        using var tmp = new TempDirectory();
        var recorded = new List<Request>();
        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice(
                    "piper:he_IL-shaul-phonikud",
                    "piper",
                    "shaul",
                    isDefault: true,
                    languageCode: "he_IL",
                    language: "Hebrew (Israel)",
                    quality: "phonikud",
                    sampleRate: 22050,
                    licence: "CC BY-NC 4.0",
                    licenceClass: "nc") with { EstimatedRamMb = 820 },
            ],
            [
                TestHelpers.MakeVoice(
                    "piper:he_IL-shaul-phonikud",
                    "piper",
                    "shaul",
                    languageCode: "he_IL",
                    language: "Hebrew (Israel)",
                    quality: "phonikud",
                    sampleRate: 22050,
                    licence: "CC BY-NC 4.0",
                    licenceClass: "nc") with { EstimatedRamMb = 820 },
                TestHelpers.MakeVoice(
                    "piper:en_US-lessac-medium",
                    "piper",
                    "lessac",
                    languageCode: "en_US",
                    language: "English (US)",
                    quality: "medium",
                    sampleRate: 22050),
            ],
            "/tmp/store");

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            _ => new Response { Ok = true },
        }, recorded);

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var installed = TestHelpers.GetPrivateField<StackPanel>(tab, "_installed");
        var texts = TestHelpers.Descendants<TextBlock>(installed).Select(t => t.Text ?? "").ToList();
        Assert.Contains(texts, t => t.Contains("~820 MB RAM", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("CC BY-NC 4.0", StringComparison.Ordinal));

        // Quality filter dynamically exposes the "phonikud" tier and narrows the available list cleanly.
        var quality = TestHelpers.GetPrivateField<ComboBox>(tab, "_quality");
        var tiers = ((IEnumerable<string>)quality.ItemsSource!).ToList();
        Assert.Contains("phonikud", tiers);
        quality.SelectedItem = "phonikud";
        await TestHelpers.FlushAsync();
        var available = TestHelpers.GetPrivateField<ItemsControl>(tab, "_availableList");
        var availTexts = TestHelpers.Descendants<TextBlock>(available).Select(t => t.Text ?? "").ToList();
        Assert.Contains(availTexts, t => t == "piper:he_IL-shaul-phonikud");
        Assert.DoesNotContain(availTexts, t => t == "piper:en_US-lessac-medium");
        Assert.Contains(availTexts, t => t.Contains("NON-COMMERCIAL use only", StringComparison.Ordinal));

        var shaulRow = installed.Children.OfType<Panel>()
            .Single(r => r.Children.OfType<TextBlock>().Any(t => t.Text == "piper:he_IL-shaul-phonikud"));
        var sampleBtn = TestHelpers.Descendants<Button>(shaulRow).Single(b => b.Content?.ToString() == "Sample");
        sampleBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync();

        var seekReq = Assert.Single(recorded, r => r.Verb == RequestVerb.Seek);
        Assert.Equal("piper:he_IL-shaul-phonikud", seekReq.Voice);
        Assert.Equal(VoiceSampleText.ForLanguage("he_IL", tuneTest: false), seekReq.Text);
    }

    [AvaloniaFact]
    public async Task TuneTab_Save_and_Test_for_he_IL_shaul_phonikud_sends_Hebrew_test_sentence()
    {
        using var tmp = new TempDirectory();
        var recorded = new List<Request>();
        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice(
                    "piper:he_IL-shaul-phonikud",
                    "piper",
                    "shaul",
                    isDefault: true,
                    languageCode: "he_IL",
                    language: "Hebrew (Israel)",
                    quality: "phonikud",
                    sampleRate: 22050),
            ],
            [],
            "/tmp/store");

        var cfg = TestHelpers.MakeConfig(tmp.Path) with { Voice = "piper:he_IL-shaul-phonikud" };
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            RequestVerb.Config => new Response { Ok = true, Config = cfg },
            _ => new Response { Ok = true },
        }, recorded);

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var testBtn = TestHelpers.FindButton(tab, "Save & test");
        testBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync(8);

        var seekReq = Assert.Single(recorded, r => r.Verb == RequestVerb.Seek);
        Assert.Equal("piper:he_IL-shaul-phonikud", seekReq.Voice);
        Assert.Equal(VoiceSampleText.ForLanguage("he_IL", tuneTest: true), seekReq.Text);
    }

    [AvaloniaFact]
    public void ReaderTab_RTL_highlights_and_navigates_Hebrew_niqqud_geresh_and_gershayim_intact()
    {
        const string text = "שָׁלוֹם צה״ל ג׳אז";
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        tab.Apply(SessionEvent.Preparing(text, 0));
        var textBlock = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_text");
        Assert.Equal(FlowDirection.RightToLeft, textBlock.FlowDirection);
        Assert.Equal(TextAlignment.Right, textBlock.TextAlignment);

        // Verify BoundaryPlanner keeps niqqud, gershayim (״), and geresh (׳) intact as 3 whole words.
        var events = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            events, text, TextOffsetMap.Identity(text.Length),
            sourceBase: 0, chunkFrames: 22050, streamStartFrame: 0);
        var words = events.Where(e => e.Kind == BoundaryKind.Word).ToList();
        Assert.Equal(3, words.Count);
        Assert.Equal("שָׁלוֹם", text.Substring(words[0].SourceOffset, words[0].SourceLength));
        Assert.Equal("צה״ל", text.Substring(words[1].SourceOffset, words[1].SourceLength));
        Assert.Equal("ג׳אז", text.Substring(words[2].SourceOffset, words[2].SourceLength));

        // Applying word highlight on "צה״ל" selects the entire 4-char acronym in the RTL Reader view.
        tab.Apply(new SessionEvent
        {
            Kind = SessionEventKind.WordBoundary,
            SourceOffset = words[1].SourceOffset,
            SourceLength = words[1].SourceLength,
        });
        Assert.Equal(words[1].SourceOffset, textBlock.SelectionStart);
        Assert.Equal(words[1].SourceOffset + words[1].SourceLength, textBlock.SelectionEnd);
        Assert.Equal("צה״ל", textBlock.SelectedText);

        // RTL keyboard navigation moves forward on Left and backward on Right across all 3 intact tokens.
        int w2 = ReaderNavigation.NextOffset(text, 0, Key.Left, KeyModifiers.Control, rtl: true);
        Assert.Equal(words[1].SourceOffset, w2);
        int w3 = ReaderNavigation.NextOffset(text, w2, Key.Left, KeyModifiers.Control, rtl: true);
        Assert.Equal(words[2].SourceOffset, w3);
        int back = ReaderNavigation.NextOffset(text, w3, Key.Right, KeyModifiers.Control, rtl: true);
        Assert.Equal(w2, back);
    }
}
