using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Ui.Tests;

public sealed class ExportTabTests
{
    private static DaemonClient CreateExportClient(IList<Request> sent)
    {
        return TestHelpers.CreateFakeClient(req =>
        {
            if (req.Verb == RequestVerb.Voices)
            {
                return new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [
                            TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100),
                            TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "en_US-lessac-medium", languageCode: "en_US", language: "en_US", quality: "medium"),
                        ],
                        [],
                        "/tmp",
                        null,
                        null),
                };
            }
            return new Response { Ok = true };
        }, sent);
    }

    [AvaloniaFact]
    public async Task ExportTab_Read_passes_ChosenVoice_and_uses_interrupting_Seek_0()
    {
        var sent = new List<Request>();
        var client = CreateExportClient(sent);
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var voiceBox = TestHelpers.GetPrivateField<ComboBox>(tab, "_voice");
        voiceBox.SelectedItem = "piper:en_US-lessac-medium";

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        textBox.Text = "Speak with the chosen voice";

        var readBtn = TestHelpers.FindButton(tab, "Read");
        TestHelpers.Click(readBtn);
        await TestHelpers.FlushAsync();

        var speakReq = Assert.Single(sent, r => r.Verb is RequestVerb.Seek or RequestVerb.Speak);
        Assert.Equal(RequestVerb.Seek, speakReq.Verb);
        Assert.Equal(0, speakReq.Offset);
        Assert.Equal("piper:en_US-lessac-medium", speakReq.Voice);
    }

    [AvaloniaFact]
    public async Task ExportTab_Preview_uses_interrupting_Seek_0()
    {
        var sent = new List<Request>();
        var client = CreateExportClient(sent);
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        textBox.Text = "Preview this text";

        var previewBtn = TestHelpers.FindButton(tab, "Preview");
        TestHelpers.Click(previewBtn);
        await TestHelpers.FlushAsync();

        var req = Assert.Single(sent, r => r.Verb is RequestVerb.Seek or RequestVerb.Speak);
        Assert.Equal(RequestVerb.Seek, req.Verb);
        Assert.Equal(0, req.Offset);
    }

    [AvaloniaFact]
    public void ExportTab_SetBusy_disables_all_interactive_controls()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);

        TestHelpers.InvokePrivateMethod(tab, "SetBusy", true);

        Assert.False(TestHelpers.FindButton(tab, "Load text file…").IsEnabled);
        Assert.False(TestHelpers.FindButton(tab, "Use the last text read").IsEnabled);
        Assert.False(TestHelpers.FindButton(tab, "Read").IsEnabled);
        Assert.False(TestHelpers.GetPrivateField<ComboBox>(tab, "_voice").IsEnabled);
        Assert.False(TestHelpers.GetPrivateField<ComboBox>(tab, "_format").IsEnabled);
        Assert.False(TestHelpers.GetPrivateField<ComboBox>(tab, "_bitrate").IsEnabled);
        Assert.False(TestHelpers.GetPrivateField<Button>(tab, "_export").IsEnabled);
        Assert.False(TestHelpers.GetPrivateField<Button>(tab, "_preview").IsEnabled);
        Assert.False(TestHelpers.GetPrivateField<TextBox>(tab, "_text").IsEnabled);
        Assert.True(TestHelpers.GetPrivateField<Button>(tab, "_cancel").IsEnabled);
    }

    [AvaloniaFact]
    public void ExportTab_bitrate_is_hidden_initially_for_WAV()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);

        var bitrate = TestHelpers.GetPrivateField<ComboBox>(tab, "_bitrate");
        var bitrateLabel = TestHelpers.GetPrivateField<TextBlock>(tab, "_bitrateLabel");
        Assert.False(bitrate.IsVisible);
        Assert.False(bitrateLabel.IsVisible);
    }

    [AvaloniaFact]
    public void ExportTab_controls_have_automation_names()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);

        Control[] controls =
        [
            TestHelpers.GetPrivateField<TextBox>(tab, "_text"),
            TestHelpers.GetPrivateField<ComboBox>(tab, "_voice"),
            TestHelpers.GetPrivateField<ComboBox>(tab, "_format"),
            TestHelpers.GetPrivateField<ComboBox>(tab, "_bitrate"),
            TestHelpers.GetPrivateField<TextBlock>(tab, "_status"),
            TestHelpers.GetPrivateField<Button>(tab, "_export"),
            TestHelpers.GetPrivateField<Button>(tab, "_cancel"),
            TestHelpers.GetPrivateField<Button>(tab, "_preview"),
            TestHelpers.GetPrivateField<Button>(tab, "_stopPreview"),
            TestHelpers.FindButton(tab, "Load text file…"),
            TestHelpers.FindButton(tab, "Use the last text read"),
            TestHelpers.FindButton(tab, "Read"),
        ];

        foreach (var ctrl in controls)
            Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(ctrl)));
    }

    [AvaloniaFact]
    public async Task ExportTab_LoadFromFileAsync_loads_multi_chunk_utf8_with_bom()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);

        string content = string.Concat(Enumerable.Repeat("Chunked UTF-8 line — café 0123456789\n", 4500));
        Assert.True(content.Length > 65_536);
        byte[] bom = Encoding.UTF8.GetPreamble();
        byte[] body = Encoding.UTF8.GetBytes(content);
        byte[] combined = new byte[bom.Length + body.Length];
        Buffer.BlockCopy(bom, 0, combined, 0, bom.Length);
        Buffer.BlockCopy(body, 0, combined, bom.Length, body.Length);

        var file = FakeStorageFileProxy.Create("large-utf8.txt", combined);
        await tab.LoadFromFileAsync(file);

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Equal(content, textBox.Text);
        Assert.Equal($"Loaded large-utf8.txt ({content.Length:N0} characters).", status.Text);
    }

    [AvaloniaFact]
    public async Task ExportTab_LoadFromFileAsync_rejects_oversized_seekable_and_non_seekable_streams()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        textBox.Text = "existing text";

        byte[] oversized = Enumerable.Repeat((byte)'a', (5 * 1024 * 1024) + 128).ToArray();

        await tab.LoadFromFileAsync(FakeStorageFileProxy.Create("seek-big.txt", oversized, nonSeekable: false));
        Assert.Contains("larger than 5 MB", status.Text);
        Assert.Equal("existing text", textBox.Text);

        status.Text = "";
        await tab.LoadFromFileAsync(FakeStorageFileProxy.Create("pipe-big.txt", oversized, nonSeekable: true));
        Assert.Contains("larger than 5 MB", status.Text);
        Assert.Equal("existing text", textBox.Text);
    }

    [AvaloniaFact]
    public async Task ExportTab_LoadFromFileAsync_rejects_oversized_non_seekable_streams_with_bom_or_multibyte_utf8()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        textBox.Text = "existing text";

        // 3-byte UTF-8 BOM + (5 MB - 2) ASCII bytes = 5,242,881 raw bytes (> 5 MB), 5,242,878 chars
        byte[] bom = Encoding.UTF8.GetPreamble();
        int asciiCount = (5 * 1024 * 1024) - 2;
        byte[] bomOverBytes = new byte[bom.Length + asciiCount];
        Buffer.BlockCopy(bom, 0, bomOverBytes, 0, bom.Length);
        Array.Fill(bomOverBytes, (byte)'a', bom.Length, asciiCount);

        await tab.LoadFromFileAsync(FakeStorageFileProxy.Create("pipe-bom-over.txt", bomOverBytes, nonSeekable: true));
        Assert.Contains("larger than 5 MB", status.Text);
        Assert.Equal("existing text", textBox.Text);

        // 3,000,000 'é' chars = 6,000,000 raw UTF-8 bytes (> 5 MB), 3,000,000 chars
        status.Text = "";
        byte[] multibyteOverBytes = Encoding.UTF8.GetBytes(new string('é', 3_000_000));
        Assert.Equal(6_000_000, multibyteOverBytes.Length);
        await tab.LoadFromFileAsync(FakeStorageFileProxy.Create("pipe-6mb-utf8.txt", multibyteOverBytes, nonSeekable: true));
        Assert.Contains("larger than 5 MB", status.Text);
        Assert.Equal("existing text", textBox.Text);

        // Boundary check: exact 5 MB (5,242,880 bytes) non-seekable with UTF-8 BOM still succeeds
        status.Text = "";
        int exactAsciiCount = (5 * 1024 * 1024) - bom.Length;
        byte[] bomExactBytes = new byte[5 * 1024 * 1024];
        Buffer.BlockCopy(bom, 0, bomExactBytes, 0, bom.Length);
        Array.Fill(bomExactBytes, (byte)'a', bom.Length, exactAsciiCount);
        await tab.LoadFromFileAsync(FakeStorageFileProxy.Create("pipe-bom-exact.txt", bomExactBytes, nonSeekable: true));
        Assert.StartsWith("Loaded pipe-bom-exact.txt", status.Text);
        Assert.Equal(exactAsciiCount, textBox.Text?.Length);
    }

    [AvaloniaFact]
    public async Task ExportTab_LoadFromFileAsync_catches_non_io_exceptions_and_updates_status()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        textBox.Text = "preserve me";

        var failingFile = FakeStorageFileProxy.Create(
            "portal-broken.txt",
            [],
            openReadException: new NotSupportedException("portal unsupported"));

        await tab.LoadFromFileAsync(failingFile);

        Assert.Contains("Could not read", status.Text);
        Assert.Contains("portal-broken.txt", status.Text);
        Assert.Equal("preserve me", textBox.Text);
    }

    [AvaloniaFact]
    public async Task ExportTab_DoubleClickExport_DuringSlowStatus_EntersExportAsyncOnce()
    {
        var statusGate = new TaskCompletionSource<Response?>();
        int statusCalls = 0;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Status)
            {
                statusCalls++;
                return statusCalls == 1
                    ? statusGate.Task
                    : Task.FromResult<Response?>(new Response { Ok = true, Status = TestHelpers.MakeStatus() });
            }
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        var exportBtn = TestHelpers.GetPrivateField<Button>(tab, "_export");
        textBox.Text = "Hello";

        TestHelpers.Click(exportBtn);
        TestHelpers.Click(exportBtn);
        await TestHelpers.FlushAsync();

        Assert.Equal(1, statusCalls);

        statusGate.SetResult(new Response { Ok = true, Status = TestHelpers.MakeStatus() });
        await TestHelpers.FlushAsync();

        Assert.True(exportBtn.IsEnabled);

        TestHelpers.Click(exportBtn);
        await TestHelpers.FlushAsync();
        Assert.Equal(2, statusCalls);
    }

    [AvaloniaFact]
    public async Task ExportTab_LoadFromFileAsync_SlowStream_DoesNotClobberNewerLoad()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);

        var readGate = new TaskCompletionSource();
        var slowFile = FakeStorageFileProxy.Create(
            "old.txt",
            [],
            openRead: () => Task.FromResult<Stream>(
                new GateReadStream(Encoding.UTF8.GetBytes("STALE OLD TEXT"), readGate.Task)));
        var fastFile = FakeStorageFileProxy.Create("new.txt", Encoding.UTF8.GetBytes("NEW TEXT"));

        var slowTask = tab.LoadFromFileAsync(slowFile);
        await TestHelpers.FlushAsync();

        await tab.LoadFromFileAsync(fastFile);

        readGate.SetResult();
        await slowTask;

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Equal("NEW TEXT", textBox.Text);
        Assert.Equal("Loaded new.txt (8 characters).", status.Text);
    }

    [AvaloniaFact]
    public async Task ExportTab_RefreshAsync_OverlappingTabVisits_DoesNotRevertVoices()
    {
        var tcs1 = new TaskCompletionSource<Response?>();
        var tcs2 = new TaskCompletionSource<Response?>();
        int voiceCalls = 0;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb != RequestVerb.Voices)
                return Task.FromResult<Response?>(new Response { Ok = true });
            voiceCalls++;
            return voiceCalls == 1 ? tcs1.Task : tcs2.Task;
        });

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Export", Content = tab },
            },
            SelectedIndex = 0,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 1;
        for (int i = 0; i < 100 && voiceCalls < 1; i++)
        {
            await Task.Delay(10);
            await TestHelpers.FlushAsync();
        }
        Assert.Equal(1, voiceCalls);

        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 1;
        for (int i = 0; i < 100 && voiceCalls < 2; i++)
        {
            await Task.Delay(10);
            await TestHelpers.FlushAsync();
        }
        Assert.Equal(2, voiceCalls);

        tcs2.SetResult(new Response
        {
            Ok = true,
            Voices = new VoicesPayload(
                [
                    TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100),
                    TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "en_US-lessac-medium", languageCode: "en_US", language: "en_US", quality: "medium"),
                ],
                [], "/tmp", null, null),
        });
        await TestHelpers.FlushAsync();

        tcs1.SetResult(new Response
        {
            Ok = true,
            Voices = new VoicesPayload(
                [
                    TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100),
                ],
                [], "/tmp", null, null),
        });
        await TestHelpers.FlushAsync();

        var voiceBox = TestHelpers.GetPrivateField<ComboBox>(tab, "_voice");
        var items = Assert.IsAssignableFrom<IEnumerable<string>>(voiceBox.ItemsSource).ToList();
        Assert.Contains("piper:en_US-lessac-medium", items);
    }

    [AvaloniaFact]
    public async Task ExportTab_Preview_StaleRpc_DoesNotOverwriteNewerStatus()
    {
        var seekGate = new TaskCompletionSource<Response?>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
            req.Verb == RequestVerb.Seek
                ? seekGate.Task
                : Task.FromResult<Response?>(new Response { Ok = true }));

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        textBox.Text = "Preview me";

        TestHelpers.Click(TestHelpers.FindButton(tab, "Preview"));
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Use the last text read"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Equal("Nothing has been read in this window yet.", status.Text);

        seekGate.SetResult(new Response { Ok = false, Error = "stale preview" });
        await TestHelpers.FlushAsync();

        Assert.Equal("Nothing has been read in this window yet.", status.Text);
    }

    private static RenderSession CreateLoopbackRenderSession(Action<StreamWriter, NetworkStream> serverWrite)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        clientSocket.Connect((IPEndPoint)listener.LocalEndPoint!);
        var serverSocket = listener.Accept();

        _ = Task.Run(() =>
        {
            try
            {
                using var serverStream = new NetworkStream(serverSocket, ownsSocket: true);
                using var writer = new StreamWriter(serverStream, new UTF8Encoding(false)) { AutoFlush = true };
                serverWrite(writer, serverStream);
            }
            catch
            {
            }
        });

        var clientStream = new NetworkStream(clientSocket, ownsSocket: false);
        var reader = new StreamReader(clientStream, Encoding.UTF8);
        return new RenderSession(clientSocket, clientStream, reader);
    }

    [AvaloniaFact]
    public async Task ExportTab_ExportAsync_Done_SavesWavAndRestoresControls()
    {
        using var tmp = new TempDirectory();
        string outPath = tmp.File("exported.wav");

        var client = new DaemonClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus() },
                RequestVerb.Voices => new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 22050)],
                        [], "/tmp", null, null),
                },
                _ => new Response { Ok = true },
            }),
            (_, _, _) => Task.FromResult<Response?>(null),
            _ => CreateLoopbackRenderSession((writer, _) =>
            {
                byte[] pcm = new byte[4410];
                writer.WriteLine(Protocol.Encode(new Response
                {
                    Ok = true,
                    Audio = new AudioChunk(22050, 1, Convert.ToBase64String(pcm), false),
                }));
                writer.WriteLine(Protocol.Encode(new Response
                {
                    Ok = true,
                    Audio = new AudioChunk(22050, 1, null, true),
                }));
            }));

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader)
        {
            PickExportPathAsync = _ => Task.FromResult<string?>(outPath),
        };
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        TestHelpers.GetPrivateField<TextBox>(tab, "_text").Text = "Export this audio.";
        var exportBtn = TestHelpers.GetPrivateField<Button>(tab, "_export");
        var cancelBtn = TestHelpers.GetPrivateField<Button>(tab, "_cancel");
        var progress = TestHelpers.GetPrivateField<ProgressBar>(tab, "_progress");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");

        await tab.ExportAsync();
        await TestHelpers.FlushAsync();

        Assert.Equal($"Saved {outPath}", status.Text);
        Assert.True(File.Exists(outPath));
        Assert.True(new FileInfo(outPath).Length > RenderWav.HeaderBytes);
        Assert.True(exportBtn.IsEnabled);
        Assert.False(cancelBtn.IsEnabled);
        Assert.False(progress.IsVisible);
    }

    [AvaloniaFact]
    public async Task ExportTab_ExportAsync_Cancel_StopsAndLeavesNoFile()
    {
        using var tmp = new TempDirectory();
        string outPath = tmp.File("cancelled.wav");
        var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = new DaemonClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus() },
                RequestVerb.Voices => new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 22050)],
                        [], "/tmp", null, null),
                },
                _ => new Response { Ok = true },
            }),
            (_, _, _) => Task.FromResult<Response?>(null),
            _ => CreateLoopbackRenderSession((writer, stream) =>
            {
                byte[] pcm = new byte[4410];
                writer.WriteLine(Protocol.Encode(new Response
                {
                    Ok = true,
                    Audio = new AudioChunk(22050, 1, Convert.ToBase64String(pcm), false),
                }));
                firstChunkSent.TrySetResult();
                // Wait until client Abort() shuts down the socket
                stream.ReadByte();
            }));

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader)
        {
            PickExportPathAsync = _ => Task.FromResult<string?>(outPath),
        };
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        TestHelpers.GetPrivateField<TextBox>(tab, "_text").Text = "Cancel this audio.";
        var exportBtn = TestHelpers.GetPrivateField<Button>(tab, "_export");
        var cancelBtn = TestHelpers.GetPrivateField<Button>(tab, "_cancel");
        var progress = TestHelpers.GetPrivateField<ProgressBar>(tab, "_progress");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");

        var exportTask = tab.ExportAsync();
        await firstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 50 && !cancelBtn.IsEnabled; i++)
        {
            await Task.Delay(10);
            await TestHelpers.FlushAsync();
        }

        Assert.True(cancelBtn.IsEnabled);
        Assert.True(progress.IsVisible);

        TestHelpers.Click(cancelBtn);
        await exportTask.WaitAsync(TimeSpan.FromSeconds(5));
        await TestHelpers.FlushAsync();

        Assert.Equal("Cancelled. No file was written.", status.Text);
        Assert.False(File.Exists(outPath));
        Assert.True(exportBtn.IsEnabled);
        Assert.False(cancelBtn.IsEnabled);
        Assert.False(progress.IsVisible);
    }

    [AvaloniaFact]
    public async Task ExportTab_SlowLoadFromFile_then_earlyExit_Export_does_not_allow_stale_load_to_overwrite()
    {
        var client = TestHelpers.CreateAsyncFakeClient((req, _) => Task.FromResult<Response?>(req.Verb switch
        {
            RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus(VibeSuperTonic.Core.Session.SpeechState.Speaking) },
            _ => new Response { Ok = true },
        }));

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        textBox.Text = "Current text";

        var readGate = new TaskCompletionSource();
        var slowFile = FakeStorageFileProxy.Create(
            "stale.txt",
            [],
            openRead: () => Task.FromResult<Stream>(
                new GateReadStream(Encoding.UTF8.GetBytes("STALE TEXT"), readGate.Task)));

        var slowLoad = tab.LoadFromFileAsync(slowFile);
        await TestHelpers.FlushAsync();

        await tab.ExportAsync();
        await TestHelpers.FlushAsync();
        string postExportStatus = status.Text ?? "";
        Assert.Contains("Cannot export while", postExportStatus);

        readGate.SetResult();
        await slowLoad;
        await TestHelpers.FlushAsync();

        Assert.Equal("Current text", textBox.Text);
        Assert.Equal(postExportStatus, status.Text);
    }

    [AvaloniaFact]
    public async Task ExportTab_Format_and_Bitrate_fit_inside_default_MainWindow_without_clipping()
    {
        var sent = new List<Request>();
        var client = CreateExportClient(sent);
        var window = new MainWindow(client);
        window.Show();
        try
        {
            await TestHelpers.FlushAsync();

            var tabs = TestHelpers.GetPrivateField<TabControl>(window, "_tabs");
            int exportIdx = -1;
            for (int i = 0; i < tabs.ItemCount; i++)
            {
                if (tabs.Items[i] is TabItem ti && ti.Content is ExportTab)
                {
                    exportIdx = i;
                    break;
                }
            }
            Assert.True(exportIdx >= 0, "Export tab not found in MainWindow");

            tabs.SelectedIndex = exportIdx;
            await TestHelpers.FlushAsync(8);

            var tab = Assert.IsType<ExportTab>(((TabItem)tabs.Items[exportIdx]!).Content);
            var engineFilter = TestHelpers.GetPrivateField<ComboBox>(tab, "_engineFilter");
            var voice = TestHelpers.GetPrivateField<ComboBox>(tab, "_voice");
            var format = TestHelpers.GetPrivateField<ComboBox>(tab, "_format");
            var bitrateLabel = TestHelpers.GetPrivateField<TextBlock>(tab, "_bitrateLabel");
            var bitrate = TestHelpers.GetPrivateField<ComboBox>(tab, "_bitrate");

            void AssertFitsInWindow(Avalonia.Visual control, string name)
            {
                Assert.True(control.IsVisible, $"{name} should be visible");
                Assert.True(control.Bounds.Width > 0, $"{name} should have non-zero width");
                var origin = control.TranslatePoint(new Avalonia.Point(0, 0), window);
                Assert.NotNull(origin);
                double right = origin.Value.X + control.Bounds.Width;
                Assert.True(origin.Value.X >= 0, $"{name} starts off-screen left at x={origin.Value.X:F1}");
                Assert.True(right <= window.Bounds.Width - 8,
                    $"{name} overflows default MainWindow width ({window.Bounds.Width:F0}px): x={origin.Value.X:F1}..{right:F1} (w={control.Bounds.Width:F1})");
            }

            // Default WAV view: Engine, Voice, and Format must all fit inside the 900px window.
            AssertFitsInWindow(engineFilter, "Engine filter");
            AssertFitsInWindow(voice, "Voice picker");
            AssertFitsInWindow(format, "Format picker");

            // Selecting MP3 or AAC reveals Bitrate; both Format and Bitrate must fit inside the 900px window.
            foreach (var lossy in new[] { ExportFormat.Mp3, ExportFormat.Aac })
            {
                format.SelectedItem = lossy;
                await TestHelpers.FlushAsync(4);
                AssertFitsInWindow(format, $"Format picker ({lossy})");
                AssertFitsInWindow(bitrateLabel, $"Bitrate label ({lossy})");
                AssertFitsInWindow(bitrate, $"Bitrate picker ({lossy})");
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ExportTab_RefreshAsync_detects_ffmpeg_even_while_Voices_RPC_is_pending()
    {
        if (FfmpegDetector.Detect() is null) return;

        var voicesGate = new TaskCompletionSource<Response?>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
            req.Verb == RequestVerb.Voices
                ? voicesGate.Task
                : Task.FromResult<Response?>(new Response { Ok = true }));

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);

        // Wait up to 3s for ffmpeg detection to finish while Voices RPC stays unresolved.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (TestHelpers.GetPrivateField<FfmpegTools?>(tab, "_ffmpeg") is null && DateTime.UtcNow < deadline)
        {
            await TestHelpers.FlushAsync(2);
            await Task.Delay(20);
        }

        Assert.NotNull(TestHelpers.GetPrivateField<FfmpegTools?>(tab, "_ffmpeg"));
        var format = TestHelpers.GetPrivateField<ComboBox>(tab, "_format");
        format.SelectedItem = ExportFormat.Mp3;
        await TestHelpers.FlushAsync(2);
        var formatNote = TestHelpers.GetPrivateField<TextBlock>(tab, "_formatNote");
        Assert.Equal("", formatNote.Text);

        voicesGate.SetResult(new Response { Ok = true });
        await TestHelpers.FlushAsync();
    }

    [AvaloniaFact]
    public async Task ExportTab_ExportAsync_saves_Mp3_Aac_and_Flac_with_real_ffmpeg()
    {
        var detected = FfmpegDetector.Detect();
        if (detected is null) return;

        using var tmp = new TempDirectory();
        var client = new DaemonClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus() },
                RequestVerb.Voices => new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 22050)],
                        [], "/tmp", null, null),
                },
                _ => new Response { Ok = true },
            }),
            (_, _, _) => Task.FromResult<Response?>(null),
            _ => CreateLoopbackRenderSession((writer, _) =>
            {
                // 0.25 s of simple tone PCM (16-bit mono @ 22050 Hz) so real ffmpeg produces valid frames.
                int samples = 5512;
                byte[] pcm = new byte[samples * 2];
                for (int i = 0; i < samples; i++)
                {
                    short s = (short)(Math.Sin(2 * Math.PI * 440 * i / 22050.0) * 12000);
                    pcm[i * 2] = (byte)(s & 0xFF);
                    pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
                }
                writer.WriteLine(Protocol.Encode(new Response
                {
                    Ok = true,
                    Audio = new AudioChunk(22050, 1, Convert.ToBase64String(pcm), false),
                }));
                writer.WriteLine(Protocol.Encode(new Response
                {
                    Ok = true,
                    Audio = new AudioChunk(22050, 1, null, true),
                }));
            }));

        ExportFormat? pickedFormat = null;
        string currentTarget = "";
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader)
        {
            PickExportPathAsync = fmt =>
            {
                pickedFormat = fmt;
                return Task.FromResult<string?>(currentTarget);
            },
        };
        using var window = TestHelpers.HostInWindow(tab);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (TestHelpers.GetPrivateField<FfmpegTools?>(tab, "_ffmpeg") is null && DateTime.UtcNow < deadline)
        {
            await TestHelpers.FlushAsync(2);
            await Task.Delay(20);
        }
        Assert.NotNull(TestHelpers.GetPrivateField<FfmpegTools?>(tab, "_ffmpeg"));

        var formatBox = TestHelpers.GetPrivateField<ComboBox>(tab, "_format");
        var bitrateBox = TestHelpers.GetPrivateField<ComboBox>(tab, "_bitrate");
        var bitrateLabel = TestHelpers.GetPrivateField<TextBlock>(tab, "_bitrateLabel");
        var formatNote = TestHelpers.GetPrivateField<TextBlock>(tab, "_formatNote");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        TestHelpers.GetPrivateField<TextBox>(tab, "_text").Text = "Export in multiple formats.";

        foreach (var fmt in new[] { ExportFormat.Mp3, ExportFormat.Aac, ExportFormat.Flac })
        {
            if (!detected.Supports(fmt)) continue;

            formatBox.SelectedItem = fmt;
            await TestHelpers.FlushAsync(2);

            Assert.Equal("", formatNote.Text);
            Assert.Equal(ExportFormats.HasBitrate(fmt), bitrateBox.IsVisible);
            Assert.Equal(ExportFormats.HasBitrate(fmt), bitrateLabel.IsVisible);

            var labelText = Assert.IsType<TextBlock>(formatBox.ItemTemplate!.Build(fmt)).Text ?? "";
            Assert.DoesNotContain("unavailable", labelText, StringComparison.OrdinalIgnoreCase);

            currentTarget = tmp.File("exported" + ExportFormats.Extension(fmt));
            pickedFormat = null;

            await tab.ExportAsync();
            await TestHelpers.FlushAsync(2);

            Assert.Equal(fmt, pickedFormat);
            Assert.Equal($"Saved {currentTarget}", status.Text);
            Assert.True(File.Exists(currentTarget), $"{fmt} output missing");
            Assert.True(new FileInfo(currentTarget).Length > 100, $"{fmt} output unexpectedly small");
        }
    }

    [AvaloniaFact]
    public async Task ExportTab_ExportAsync_waits_for_inflight_ffmpeg_detection_instead_of_falsely_refusing()
    {
        if (OperatingSystem.IsWindows()) return;
        using var tmp = new TempDirectory();
        string fakeFfmpeg = tmp.File("fake-ffmpeg");
        File.WriteAllText(fakeFfmpeg, "#!/bin/sh\nfor a; do out=\"$a\"; done\ncat > \"$out\"\n");
        File.SetUnixFileMode(fakeFfmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var fakeTools = new FfmpegTools(fakeFfmpeg, new HashSet<string> { "libmp3lame", "aac", "flac" });

        var probeStarted = new ManualResetEventSlim(false);
        var probeGate = new ManualResetEventSlim(false);
        string outPath = tmp.File("in-flight.mp3");

        var client = new DaemonClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus() },
                RequestVerb.Voices => new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 22050)],
                        [], "/tmp", null, null),
                },
                _ => new Response { Ok = true },
            }),
            (_, _, _) => Task.FromResult<Response?>(null),
            _ => CreateLoopbackRenderSession((writer, _) =>
            {
                byte[] pcm = new byte[4410];
                writer.WriteLine(Protocol.Encode(new Response
                {
                    Ok = true,
                    Audio = new AudioChunk(22050, 1, Convert.ToBase64String(pcm), false),
                }));
                writer.WriteLine(Protocol.Encode(new Response
                {
                    Ok = true,
                    Audio = new AudioChunk(22050, 1, null, true),
                }));
            }));

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader)
        {
            PickExportPathAsync = _ => Task.FromResult<string?>(outPath),
            DetectFfmpeg = () =>
            {
                probeStarted.Set();
                probeGate.Wait(TimeSpan.FromSeconds(5));
                return (null, fakeTools);
            },
        };
        using var window = TestHelpers.HostInWindow(tab);
        Assert.True(probeStarted.Wait(TimeSpan.FromSeconds(5)));

        // Select MP3 and click Export while detection is still running.
        TestHelpers.GetPrivateField<TextBox>(tab, "_text").Text = "Export while ffmpeg probe runs.";
        TestHelpers.GetPrivateField<ComboBox>(tab, "_format").SelectedItem = ExportFormat.Mp3;
        await TestHelpers.FlushAsync(2);

        var exportTask = tab.ExportAsync();
        await TestHelpers.FlushAsync(2);
        probeGate.Set();
        await exportTask.WaitAsync(TimeSpan.FromSeconds(5));
        await TestHelpers.FlushAsync(2);

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Equal($"Saved {outPath}", status.Text);
        Assert.True(File.Exists(outPath));
        Assert.True(new FileInfo(outPath).Length > RenderWav.HeaderBytes);
    }

    [AvaloniaFact]
    public async Task ExportTab_unsubscribes_Reader_StateChanged_when_detached_from_visual_tree()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        using (var scope = TestHelpers.HostInWindow(tab))
        {
            await TestHelpers.FlushAsync();
            // Put reader into Speaking and attempt Export so ExportBusyGate.Waiting becomes true.
            reader.Apply(new VibeSuperTonic.Core.Session.SessionEvent
            {
                Kind = VibeSuperTonic.Core.Session.SessionEventKind.StateChanged,
                State = VibeSuperTonic.Core.Session.SpeechState.Speaking,
            });
            TestHelpers.GetPrivateField<TextBox>(tab, "_text").Text = "Busy text";
            await tab.ExportAsync();
        }

        // After closing/detaching ExportTab, set a marker status and raise Idle on ReaderTab;
        // if ExportTab unsubscribed properly, _status.Text must NOT change to ReadyMessage.
        status.Text = "detached-marker";
        reader.Apply(new VibeSuperTonic.Core.Session.SessionEvent
        {
            Kind = VibeSuperTonic.Core.Session.SessionEventKind.StateChanged,
            State = VibeSuperTonic.Core.Session.SpeechState.Idle,
        });
        Assert.Equal("detached-marker", status.Text);

        var evtDelegate = typeof(ReaderTab)
            .GetField("StateChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(reader) as Delegate;
        Assert.Null(evtDelegate);
    }

    [Fact]
    public void ExportTab_ResolveFallbackSampleRate_uses_targetEntry_engine_rate_for_Kokoro_when_SampleRate_is_null()
    {
        var kokoroDefault = TestHelpers.MakeVoice(
            "kokoro:af_heart", "kokoro", "af_heart", isDefault: true, sampleRate: null);
        Assert.Equal(24000, ExportTab.ResolveFallbackSampleRate(kokoroDefault));
        Assert.Equal(24000, ExportTab.ResolveFallbackSampleRate(null, "kokoro:af_heart"));
        Assert.Equal(44100, ExportTab.ResolveFallbackSampleRate(null, voice: null));
    }
}
