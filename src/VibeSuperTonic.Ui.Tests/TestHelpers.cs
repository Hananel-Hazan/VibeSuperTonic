using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;

namespace VibeSuperTonic.Ui.Tests;

internal sealed class WindowScope : IDisposable
{
    public Window Window { get; }
    public WindowScope(Window window) => Window = window;
    public void Dispose() => Window.Close();
}

internal static class TestHelpers
{
    public static StatusPayload MakeStatus(
        SpeechState state = SpeechState.Idle,
        string? text = null,
        int? offset = null,
        int? length = null,
        string voice = "supertonic:M1",
        string language = "en",
        string version = "0.3.1") =>
        new(state, false, true, voice, language, version, text, offset, length);

    public static ConfigPayload MakeConfig(
        string dataDir = "/tmp",
        string provider = "cpu",
        int intraOpThreads = 4,
        string threadsReason = "test") =>
        new(dataDir, dataDir, dataDir, true, true, false, 0, true,
            "supertonic:M1", "en", 8, 200, 100, 0, [], provider, intraOpThreads, threadsReason);

    public static VoiceEntry MakeVoice(
        string id,
        string engine,
        string name,
        bool installed = true,
        bool isDefault = false,
        string? languageCode = null,
        string? language = null,
        string? quality = null,
        int? sampleRate = 22050,
        long? bytes = 10_000_000,
        string? licence = "MIT",
        string? licenceUrl = null,
        string? licenceClass = "mit",
        int? speakers = null,
        IReadOnlyList<string>? speakerNames = null) =>
        new(id, engine, name, installed, isDefault, languageCode, language, quality,
            sampleRate, bytes, licence, licenceClass, licenceUrl, speakers, speakerNames);

    public static DaemonClient CreateFakeClient(
        Func<Request, Response?> handler,
        IList<Request>? recorded = null)
    {
        return new DaemonClient(
            (req, _) =>
            {
                recorded?.Add(req);
                return Task.FromResult(handler(req));
            },
            (req, _, _) =>
            {
                recorded?.Add(req);
                return Task.FromResult<Response?>(null);
            });
    }

    public static DaemonClient CreateAsyncFakeClient(
        Func<Request, CancellationToken, Task<Response?>> send,
        Func<Request, Action<Response>, CancellationToken, Task<Response?>>? stream = null)
    {
        return new DaemonClient(
            send,
            stream ?? ((_, _, _) => Task.FromResult<Response?>(null)));
    }

    public static void FlushUi()
    {
        Dispatcher.UIThread.RunJobs(null);
    }

    public static async Task FlushAsync(int ticks = 4)
    {
        for (int i = 0; i < ticks; i++)
        {
            Dispatcher.UIThread.RunJobs(null);
            await Task.Yield();
        }
        Dispatcher.UIThread.RunJobs(null);
    }

    public static WindowScope HostInWindow(Control control, double width = 900, double height = 700)
    {
        var window = new Window
        {
            Width = width,
            Height = height,
            Content = control,
        };
        window.Show();
        FlushUi();
        return new WindowScope(window);
    }

    public static IEnumerable<T> Descendants<T>(Visual root) where T : Visual
        => root.GetVisualDescendants().OfType<T>();

    public static Button FindButton(Visual root, string content)
        => Descendants<Button>(root).First(b => string.Equals(b.Content?.ToString(), content, StringComparison.Ordinal));

    public static Button? TryFindButton(Visual root, string content)
        => Descendants<Button>(root).FirstOrDefault(b => string.Equals(b.Content?.ToString(), content, StringComparison.Ordinal));

    public static T FindByName<T>(Visual root, string automationName) where T : Visual
        => TryFindByName<T>(root, automationName)
           ?? throw new InvalidOperationException(
               $"{typeof(T).Name} with AutomationProperties.Name '{automationName}' not found under {root.GetType().Name}.");

    public static T? TryFindByName<T>(Visual root, string automationName) where T : Visual
        => Descendants<T>(root).FirstOrDefault(v => string.Equals(AutomationProperties.GetName(v), automationName, StringComparison.Ordinal))
           ?? ((ILogical)root).GetLogicalDescendants().OfType<T>()
               .FirstOrDefault(v => string.Equals(AutomationProperties.GetName(v), automationName, StringComparison.Ordinal));

    public static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }
}

internal sealed class TempDirectory : IDisposable
{
    public string Path { get; }

    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vst-ui-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
        catch
        {
        }
    }
}

internal sealed class NonSeekableReadStream : Stream
{
    private readonly MemoryStream _inner;
    public NonSeekableReadStream(byte[] bytes) => _inner = new MemoryStream(bytes, writable: false);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class GateReadStream : Stream
{
    private readonly byte[] _bytes;
    private readonly Task _gate;
    private readonly Exception? _afterGateException;
    private int _offset;
    private bool _gated;

    public GateReadStream(byte[] bytes, Task gate, Exception? afterGateException = null)
    {
        _bytes = bytes;
        _gate = gate;
        _afterGateException = afterGateException;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_gated)
        {
            _gated = true;
            await _gate;
            if (_afterGateException is not null) throw _afterGateException;
        }
        int remaining = _bytes.Length - _offset;
        if (remaining <= 0) return 0;
        int copy = Math.Min(remaining, buffer.Length);
        _bytes.AsSpan(_offset, copy).CopyTo(buffer.Span);
        _offset += copy;
        return copy;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal class FakeStorageFileProxy : DispatchProxy
{
    private string _name = "";
    private byte[] _bytes = [];
    private Uri _path = new("document-portal://test/file");
    private MemoryStream? _writeStream;
    private bool _nonSeekable;
    private Exception? _openReadException;
    private Func<Task<Stream>>? _openRead;

    public static IStorageFile Create(
        string name,
        byte[] bytes,
        Uri? path = null,
        MemoryStream? writeStream = null,
        bool nonSeekable = false,
        Exception? openReadException = null,
        Func<Task<Stream>>? openRead = null)
    {
        var proxy = Create<IStorageFile, FakeStorageFileProxy>();
        var self = (FakeStorageFileProxy)(object)proxy;
        self._name = name;
        self._bytes = bytes;
        self._path = path ?? new Uri($"document-portal://test/{Uri.EscapeDataString(name)}");
        self._writeStream = writeStream;
        self._nonSeekable = nonSeekable;
        self._openReadException = openReadException;
        self._openRead = openRead;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        return targetMethod?.Name switch
        {
            "get_Name" => _name,
            "get_Path" => _path,
            "get_CanBookmark" => false,
            "OpenReadAsync" => _openRead is not null
                ? _openRead()
                : _openReadException is not null
                    ? Task.FromException<Stream>(_openReadException)
                    : Task.FromResult<Stream>(_nonSeekable
                        ? new NonSeekableReadStream(_bytes)
                        : new MemoryStream(_bytes, writable: false)),
            "OpenWriteAsync" => Task.FromResult<Stream>(_writeStream ?? new MemoryStream()),
            "GetBasicPropertiesAsync" => Task.FromResult(new StorageItemProperties((ulong)_bytes.Length)),
            "SaveBookmarkAsync" => Task.FromResult<string?>(null),
            "GetParentAsync" => Task.FromResult<IStorageFolder?>(null),
            "DeleteAsync" => Task.CompletedTask,
            "MoveAsync" => Task.FromResult<IStorageItem?>(null),
            "Dispose" => null,
            _ => null,
        };
    }
}
