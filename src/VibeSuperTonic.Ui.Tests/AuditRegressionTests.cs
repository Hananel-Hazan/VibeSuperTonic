using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using VibeSuperTonic.Core.Ipc;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public void ReaderSlice_preserves_tail_and_avoids_reslice_thrash_on_surrogate_boundary()
    {
        // Window = 10, doc length = 21: tail slice starts at 11. Place a surrogate pair
        // spanning indices 10..11 so ComputeSlice backs start up to 10. It must still
        // reach doc.Length (21) and NeedsReslice must stay false at the tail.
        string doc = new string('a', 10) + "\U0001F600" + new string('b', 9);
        Assert.Equal(21, doc.Length);

        var (start, length) = ReaderSlice.ComputeSlice(doc, offset: 20, windowChars: 10);
        Assert.Equal(10, start);
        Assert.Equal(11, length);
        Assert.Equal(doc.Length, start + length);

        Assert.False(ReaderSlice.NeedsReslice(start, offset: 20, docLength: doc.Length, windowChars: 10, margin: 3, sliceLength: length));
    }

    [Fact]
    public void PronunciationRuleImport_Merge_deduplicates_case_insensitively_on_language()
    {
        var existing = new List<JsonObject>();
        for (int i = 0; i < 300; i++)
        {
            existing.Add(new JsonObject
            {
                ["Match"] = $"word{i}",
                ["Replace"] = $"rep{i}",
                ["Language"] = "en",
            });
        }

        var incoming = new JsonArray();
        for (int i = 0; i < 300; i++)
        {
            incoming.Add(new JsonObject
            {
                ["Match"] = $"word{i}",
                ["Replace"] = $"rep{i}",
                ["Language"] = "EN", // duplicate differing only in language case
            });
        }
        for (int i = 0; i < 100; i++)
        {
            incoming.Add(new JsonObject
            {
                ["Match"] = $"fresh{i}",
                ["Replace"] = $"out{i}",
                ["Language"] = "de",
            });
        }

        var (added, invalid) = PronunciationRuleImport.Merge(existing, incoming);
        Assert.Equal(0, invalid);
        Assert.Equal(100, added.Count);
    }

    [Fact]
    public void SettingsFile_Number_uses_invariant_culture_and_rejects_non_finite()
    {
        var obj = new JsonObject
        {
            ["ok"] = "1.25",
            ["nan"] = "NaN",
            ["inf"] = "Infinity",
        };

        Assert.Equal(1.25, obj.Number("ok"));
        Assert.Null(obj.Number("nan"));
        Assert.Null(obj.Number("inf"));
    }

    [AvaloniaFact]
    public async Task TuneTab_rejects_decimal_TotalStep_instead_of_truncating()
    {
        using var tmp = new TempDirectory();
        File.WriteAllText(tmp.File("settings.json"), """{"TotalStep":8,"VoiceId":"supertonic:M1"}""");

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response
            {
                Ok = true,
                Voices = new VoicesPayload(
                    [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100)],
                    [], tmp.Path, null, null),
            },
            _ => new Response { Ok = true },
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        fields["TotalStep"].Text = "8.5";
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("whole number", status.Text ?? "", StringComparison.OrdinalIgnoreCase);

        var onDisk = SettingsFile.Read(tmp.File("settings.json"));
        Assert.Equal(8, onDisk.Number("TotalStep"));
    }
}
