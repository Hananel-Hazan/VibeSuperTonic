using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.Onnx.Shared.BlueTts;

/// <summary>
/// <see cref="SafeHandle"/> owning a native <c>Polyg2pHandle*</c> allocated by
/// <c>polyg2p_create</c> and released by <c>polyg2p_destroy</c>.
///
/// <para>Every call site increments the handle refcount via
/// <see cref="SafeHandle.DangerousAddRef"/> / <see cref="SafeHandle.DangerousRelease"/>
/// so a concurrent <see cref="IDisposable.Dispose"/> waits until all in-flight
/// <c>polyg2p_phonemize</c> calls finish before invoking <c>polyg2p_destroy</c>.</para>
/// </summary>
public sealed class Polyg2pSafeHandle : SafeHandle
{
    private readonly Polyg2pNativeBinding _binding;

    internal Polyg2pSafeHandle(Polyg2pNativeBinding binding, nint handle)
        : base(nint.Zero, ownsHandle: true)
    {
        _binding = binding;
        SetHandle(handle);
    }

    public override bool IsInvalid => handle == nint.Zero;

    protected override bool ReleaseHandle()
    {
        if (handle != nint.Zero)
        {
            _binding.Destroy(handle);
            SetHandle(nint.Zero);
        }
        return true;
    }
}

internal sealed class Polyg2pNativeBinding
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint CreateDelegate(nint dataDirUtf8);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint PhonemizeDelegate(nint handle, nint textUtf8, nint langUtf8);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void FreeStringDelegate(nint ptr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void DestroyDelegate(nint handle);

    private readonly nint _libraryHandle;
    public CreateDelegate Create { get; }
    public PhonemizeDelegate Phonemize { get; }
    public FreeStringDelegate FreeString { get; }
    public DestroyDelegate Destroy { get; }
    public string LibraryPath { get; }

    private Polyg2pNativeBinding(
        string libraryPath,
        nint libraryHandle,
        CreateDelegate create,
        PhonemizeDelegate phonemize,
        FreeStringDelegate freeString,
        DestroyDelegate destroy)
    {
        LibraryPath = libraryPath;
        _libraryHandle = libraryHandle;
        Create = create;
        Phonemize = phonemize;
        FreeString = freeString;
        Destroy = destroy;
    }

    public static Polyg2pNativeBinding Load(string libraryPath)
    {
        if (!NativeLibrary.TryLoad(libraryPath, out nint lib))
            throw new DllNotFoundException($"Could not load polyg2p native library at '{libraryPath}'.");

        try
        {
            var create = GetExport<CreateDelegate>(lib, "polyg2p_create", libraryPath);
            var phonemize = GetExport<PhonemizeDelegate>(lib, "polyg2p_phonemize", libraryPath);
            var freeString = GetExport<FreeStringDelegate>(lib, "polyg2p_free_string", libraryPath);
            var destroy = GetExport<DestroyDelegate>(lib, "polyg2p_destroy", libraryPath);
            return new Polyg2pNativeBinding(libraryPath, lib, create, phonemize, freeString, destroy);
        }
        catch
        {
            NativeLibrary.Free(lib);
            throw;
        }
    }

    private static T GetExport<T>(nint lib, string symbol, string libraryPath) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(lib, symbol, out nint fn))
            throw new EntryPointNotFoundException(
                $"polyg2p library '{libraryPath}' does not export required C-ABI symbol '{symbol}'.");
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    // Keep the loaded shared library alive for process lifetime once resolved (same rule
    // as EspeakLibrary: unloading a Rust cdylib with OnceLock statics while handles could
    // still finalize would risk dangling text pages).
    internal nint LibraryHandle => _libraryHandle;
}

/// <summary>
/// Thread-safe, <see cref="SafeHandle"/>-backed managed wrapper over the stripped
/// Rust C-ABI <c>libpolyg2p.so</c> / <c>polyg2p.dll</c> (Apache-2.0, zero eSpeak/GPL).
/// </summary>
public sealed class Polyg2pLibrary : IBlueTtsNonHebrewPhonemizer
{
    public const string EnvLibraryOverride = "VST_POLYG2P_LIB";

    private static readonly object BindingGate = new();
    private static readonly Dictionary<string, Polyg2pNativeBinding> LoadedBindings =
        new(StringComparer.Ordinal);
    private static readonly FrozenDictionary<string, nint> KnownLanguagePtrs = BuildKnownLanguagePtrs();

    private static FrozenDictionary<string, nint> BuildKnownLanguagePtrs()
    {
        string[] tags = ["en", "ru", "de", "es", "es-419", "it", "he", "ge", "fr", "pt", "en-us", "en-gb"];
        var map = new Dictionary<string, nint>(tags.Length, StringComparer.Ordinal);
        foreach (string tag in tags)
            map[tag] = AllocUtf8CString(tag);
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private readonly Polyg2pNativeBinding _binding;
    private readonly Polyg2pSafeHandle _handle;

    public string LibraryPath => _binding.LibraryPath;
    public string? DataDirectory { get; }
    public bool IsDisposed => _handle.IsClosed;

    /// <summary>
    /// Open a <c>polyg2p</c> handle using the library at <paramref name="libraryPath"/>
    /// and optional <paramref name="dataDirectory"/> (<c>models/bluetts/polyg2p_data</c>).
    /// </summary>
    public Polyg2pLibrary(string libraryPath, string? dataDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        _binding = GetOrLoadBinding(libraryPath);
        DataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? null : dataDirectory;

        nint dirPtr = nint.Zero;
        try
        {
            if (DataDirectory is not null)
                dirPtr = AllocUtf8CString(DataDirectory);

            nint raw = _binding.Create(dirPtr);
            if (raw == nint.Zero)
                throw new InvalidOperationException(
                    $"polyg2p_create failed for data directory '{DataDirectory ?? "(built-in)"}'.");

            _handle = new Polyg2pSafeHandle(_binding, raw);
        }
        finally
        {
            if (dirPtr != nint.Zero)
                Marshal.FreeCoTaskMem(dirPtr);
        }
    }

    /// <summary>
    /// Probe standard locations for <c>libpolyg2p.so</c> (Linux) or <c>polyg2p.dll</c> (Windows).
    /// Returns the first existing path, or <c>null</c> if not found.
    /// </summary>
    public static string? ProbeLibraryPath(string? baseDir = null)
    {
        string? env = Environment.GetEnvironmentVariable(EnvLibraryOverride);
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return Path.GetFullPath(env);

        string fileName = OperatingSystem.IsWindows() ? "polyg2p.dll"
            : OperatingSystem.IsMacOS() ? "libpolyg2p.dylib"
            : "libpolyg2p.so";

        var candidates = new List<string>(8);
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            candidates.Add(Path.Combine(baseDir, "polyg2p", fileName));
            candidates.Add(Path.Combine(baseDir, fileName));
        }

        string appBase = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(appBase))
        {
            candidates.Add(Path.Combine(appBase, "polyg2p", fileName));
            candidates.Add(Path.Combine(appBase, fileName));
        }

        // Dev/test fallback: walk up from AppContext.BaseDirectory looking for build/polyg2p-out/polyg2p/
        string? walk = appBase;
        for (int depth = 0; depth < 7 && !string.IsNullOrWhiteSpace(walk); depth++)
        {
            candidates.Add(Path.Combine(walk, "build", "polyg2p-out", "polyg2p", fileName));
            walk = Path.GetDirectoryName(walk.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        foreach (string path in candidates)
        {
            if (File.Exists(path))
                return Path.GetFullPath(path);
        }
        return null;
    }

    /// <summary>
    /// Thread-safe phonemization. Uses <see cref="SafeHandle.DangerousAddRef"/> so a concurrent
    /// <see cref="Dispose"/> cannot destroy the native handle mid-call.
    /// </summary>
    public string Phonemize(string text, string lang)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        ArgumentException.ThrowIfNullOrWhiteSpace(lang);

        bool addedRef = false;
        byte[]? rentedText = null;
        byte[]? rentedLang = null;
        nint resultPtr = nint.Zero;
        try
        {
            _handle.DangerousAddRef(ref addedRef);
            nint rawHandle = _handle.DangerousGetHandle();
            if (rawHandle == nint.Zero)
                throw new ObjectDisposedException(nameof(Polyg2pLibrary));

            string cleanText = text.Contains('\0')
                ? text.Replace("\0", string.Empty, StringComparison.Ordinal)
                : text;
            int maxTextBytes = Encoding.UTF8.GetMaxByteCount(cleanText.Length) + 1;
            Span<byte> textBuf = maxTextBytes <= 1024
                ? stackalloc byte[1024]
                : (rentedText = ArrayPool<byte>.Shared.Rent(maxTextBytes));
            int textByteLen = Encoding.UTF8.GetBytes(cleanText, textBuf);
            textBuf[textByteLen] = 0;

            nint cachedLangPtr = KnownLanguagePtrs.TryGetValue(lang, out nint lp) ? lp : nint.Zero;
            string? cleanLang = null;
            int maxLangBytes = 0;
            if (cachedLangPtr == nint.Zero)
            {
                cleanLang = lang.Contains('\0')
                    ? lang.Replace("\0", string.Empty, StringComparison.Ordinal)
                    : lang;
                maxLangBytes = Encoding.UTF8.GetMaxByteCount(cleanLang.Length) + 1;
            }
            Span<byte> langBuf = cachedLangPtr != nint.Zero
                ? default
                : (maxLangBytes <= 64
                    ? stackalloc byte[64]
                    : (rentedLang = ArrayPool<byte>.Shared.Rent(maxLangBytes)));
            if (cleanLang is not null)
            {
                int langByteLen = Encoding.UTF8.GetBytes(cleanLang, langBuf);
                langBuf[langByteLen] = 0;
            }

            unsafe
            {
                fixed (byte* pText = textBuf)
                fixed (byte* pLang = langBuf)
                {
                    nint effectiveLangPtr = cachedLangPtr != nint.Zero ? cachedLangPtr : (nint)pLang;
                    resultPtr = _binding.Phonemize(rawHandle, (nint)pText, effectiveLangPtr);
                }
            }

            if (resultPtr == nint.Zero)
                throw new ArgumentException($"polyg2p rejected language '{lang}' or input.", nameof(lang));

            return Marshal.PtrToStringUTF8(resultPtr) ?? string.Empty;
        }
        finally
        {
            if (resultPtr != nint.Zero)
                _binding.FreeString(resultPtr);
            if (rentedText is not null)
                ArrayPool<byte>.Shared.Return(rentedText);
            if (rentedLang is not null)
                ArrayPool<byte>.Shared.Return(rentedLang);
            if (addedRef)
                _handle.DangerousRelease();
        }
    }

    public void Dispose() => _handle.Dispose();

    private static Polyg2pNativeBinding GetOrLoadBinding(string libraryPath)
    {
        string full = Path.GetFullPath(libraryPath);
        lock (BindingGate)
        {
            if (LoadedBindings.TryGetValue(full, out var existing))
                return existing;
            var loaded = Polyg2pNativeBinding.Load(full);
            LoadedBindings[full] = loaded;
            return loaded;
        }
    }

    private static nint AllocUtf8CString(string value)
    {
        // Strip embedded NUL characters (C strings terminate at the first NUL) and
        // encode via UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false)
        // so lone UTF-16 surrogates from fuzz/hostile inputs become U+FFFD rather than throwing.
        string clean = value.Contains('\0') ? value.Replace("\0", string.Empty, StringComparison.Ordinal) : value;
        byte[] utf8 = Encoding.UTF8.GetBytes(clean);
        nint mem = Marshal.AllocCoTaskMem(utf8.Length + 1);
        Marshal.Copy(utf8, 0, mem, utf8.Length);
        Marshal.WriteByte(mem, utf8.Length, 0);
        return mem;
    }
}

/// <summary>
/// Lazy <see cref="IBlueTtsNonHebrewPhonemizer"/> that loads <c>libpolyg2p.so</c> and
/// opens <c>polyg2p_data/</c> only on the first non-Hebrew BlueTTS utterance (zero
/// daemon startup cost), reloading cleanly if <c>polyg2p_data/</c> arrives later.
/// </summary>
public sealed class LazyPolyg2pPhonemizer : IBlueTtsNonHebrewPhonemizer
{
    private readonly string _modelsRoot;
    private readonly string? _baseDir;
    private readonly object _gate = new();
    private Polyg2pLibrary? _lib;
    private bool _hadDataDir;
    private bool _disposed;

    public LazyPolyg2pPhonemizer(string modelsRoot, string? baseDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _baseDir = baseDir;
    }

    public bool IsLoaded
    {
        get
        {
            lock (_gate) return !_disposed && _lib is not null;
        }
    }

    public string Phonemize(string text, string lang)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Polyg2pLibrary lib = EnsureLoaded();
            try
            {
                return lib.Phonemize(text, lang);
            }
            catch (ObjectDisposedException) when (attempt == 0 && !Volatile.Read(ref _disposed))
            {
                // Concurrent Invalidate() swapped the handle while we were acquiring it; retry once.
            }
        }
        throw new ObjectDisposedException(nameof(LazyPolyg2pPhonemizer));
    }

    public void Invalidate()
    {
        Polyg2pLibrary? old;
        lock (_gate)
        {
            old = _lib;
            _lib = null;
            _hadDataDir = false;
        }
        old?.Dispose();
    }

    public void Dispose()
    {
        Polyg2pLibrary? old;
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
            old = _lib;
            _lib = null;
        }
        old?.Dispose();
    }

    private Polyg2pLibrary EnsureLoaded()
    {
        string dataDir = BlueTtsAssets.Polyg2pDataDirectoryFor(_modelsRoot);
        bool dataPresent = Directory.Exists(dataDir) && File.Exists(Path.Combine(dataDir, "en.lex"));

        Polyg2pLibrary? retired = null;
        Polyg2pLibrary current;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_lib is not null && _hadDataDir == dataPresent)
                return _lib;

            string? libPath = Polyg2pLibrary.ProbeLibraryPath(_baseDir);
            if (libPath is null)
                throw new DllNotFoundException(
                    "BlueTTS phonemizer library (libpolyg2p.so / polyg2p.dll) was not found. " +
                    "Build it with build/build-polyg2p.sh or ensure the polyg2p/ folder sits beside the binaries.");

            retired = _lib;
            _lib = new Polyg2pLibrary(libPath, dataPresent ? dataDir : null);
            _hadDataDir = dataPresent;
            current = _lib;
        }

        retired?.Dispose();
        return current;
    }
}
