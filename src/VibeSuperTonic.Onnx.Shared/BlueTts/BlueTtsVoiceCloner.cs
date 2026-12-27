using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.Win32.SafeHandles;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.Onnx.Shared.BlueTts;

/// <summary>
/// Stage 4B opt-in offline voice cloner for BlueTTS V3: turns a local clean WAV
/// recording (recommended 8–10 s; minimum 1 s, maximum 60 s) into a reusable local
/// style JSON (<c>models/bluetts/voices/&lt;voiceId&gt;.json</c>) using the on-demand
/// <c>reference_encoder.onnx</c> graph (MIT).
///
/// <para>Matches upstream <c>blue_onnx/style.py</c> (<c>_release_style_from_wav</c> and
/// <c>_resample_training</c>) including Kaiser-windowed sinc resampling to 44.1 kHz,
/// 16-bit grid rounding for upsampled clips, and right-padding to a multiple of 3072
/// samples. Disposes the ONNX session immediately after extraction so cloning leaves
/// zero persistent RAM resident.</para>
/// </summary>
public static class BlueTtsVoiceCloner
{
    public const int TargetSampleRate = BlueTtsAssets.SampleRate;
    public const int PadMultiple = BlueTtsAssets.FrameLen; // 3072
    public const double MinDurationSeconds = 1.0;
    public const double MaxDurationSeconds = 60.0;
    public const long MaxWavFileBytes = 64L * 1024 * 1024;
    public const int MinSampleRate = 8000;
    public const int MaxSampleRate = 192000;
    public const int MaxChannels = 16;

    // Upper bound on precomputed polyphase table floats (~16 MB). Coprime sample rates
    // (e.g. 44101 -> 44100) switch automatically to O(1)-memory on-the-fly Kaiser-sinc.
    private const long MaxPolyphaseTableElements = 4_000_000L;

    // Exact torchaudio sinc_interp_kaiser parameters used by BlueV3 training.
    private const int LowpassFilterWidth = 64;
    private const double Rolloff = 0.9475937167399596;
    private const double KaiserBeta = 14.769656459379492;

    // Linux statx / open(2) constants (architecture-independent ABI for statx).
    private const int AtFdcwd = -100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x0001;
    private const uint StatxSize = 0x0200;
    private const ushort SIfmt = 0xF000;
    private const ushort SIfreg = 0x8000;
    private const int LinuxORdonly = 0;
    private const int LinuxONonblock = 0x800;
    private const int LinuxOCloexec = 0x80000;
    private const int Enoent = 2;

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int dirfd, string pathname, int flags, uint mask, byte[] statxbuf);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int LinuxOpen(string pathname, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int LinuxClose(int fd);

    /// <summary>
    /// Fast, non-blocking validation that <paramref name="wavPath"/> points to an existing
    /// regular local file within <see cref="MaxWavFileBytes"/> (rejecting FIFOs, device nodes,
    /// sockets, and directories before acquiring locks or reading audio).
    /// </summary>
    public static void ValidateReferenceFile(string wavPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);

        if (OperatingSystem.IsLinux())
        {
            var buf = new byte[256];
            if (LinuxStatx(AtFdcwd, wavPath, 0, StatxType | StatxSize, buf) != 0)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err == Enoent)
                    throw new FileNotFoundException($"Reference WAV file not found: '{wavPath}'.", wavPath);
                throw new IOException($"Cannot stat reference WAV file '{wavPath}' (errno {err}).");
            }
            ValidateStatxRegularAndBounded(buf, wavPath);
            return;
        }

        if (!File.Exists(wavPath))
            throw new FileNotFoundException($"Reference WAV file not found: '{wavPath}'.", wavPath);

        FileAttributes attrs = File.GetAttributes(wavPath);
        if ((attrs & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new InvalidDataException("Reference audio must be a regular local .wav file (devices and directories are not supported).");

        long len = new FileInfo(wavPath).Length;
        if (len < 44)
            throw new InvalidDataException("File is too small to be a valid WAV file.");
        if (len > MaxWavFileBytes)
            throw new InvalidDataException($"Reference WAV file exceeds the {MaxWavFileBytes / (1024 * 1024)} MB safety limit.");
    }

    private static void ValidateStatxRegularAndBounded(byte[] statxBuf, string wavPath)
    {
        uint mask = BinaryPrimitives.ReadUInt32LittleEndian(statxBuf.AsSpan(0, 4));
        if ((mask & (StatxType | StatxSize)) != (StatxType | StatxSize))
            throw new InvalidDataException($"Could not determine regular-file type and size for '{Path.GetFileName(wavPath)}'.");

        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(statxBuf.AsSpan(28, 2));
        if ((mode & SIfmt) != SIfreg)
            throw new InvalidDataException(
                $"Reference audio '{Path.GetFileName(wavPath)}' must be a regular local .wav file (pipes, devices, and sockets are not supported).");

        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(statxBuf.AsSpan(40, 8));
        if (size < 44)
            throw new InvalidDataException("File is too small to be a valid WAV file.");
        if (size > (ulong)MaxWavFileBytes)
            throw new InvalidDataException($"Reference WAV file exceeds the {MaxWavFileBytes / (1024 * 1024)} MB safety limit.");
    }

    private static FileStream OpenRegularWavStream(string wavPath)
    {
        if (OperatingSystem.IsLinux())
        {
            int fd = LinuxOpen(wavPath, LinuxORdonly | LinuxONonblock | LinuxOCloexec);
            if (fd < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err == Enoent)
                    throw new FileNotFoundException($"Reference WAV file not found: '{wavPath}'.", wavPath);
                throw new IOException($"Cannot open reference WAV file '{wavPath}' (errno {err}).");
            }

            SafeFileHandle? safeHandle = null;
            try
            {
                var buf = new byte[256];
                if (LinuxStatx(fd, string.Empty, AtEmptyPath, StatxType | StatxSize, buf) != 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    throw new IOException($"Cannot inspect reference WAV file '{wavPath}' (errno {err}).");
                }
                ValidateStatxRegularAndBounded(buf, wavPath);
                safeHandle = new SafeFileHandle((nint)fd, ownsHandle: true);
                return new FileStream(safeHandle, FileAccess.Read);
            }
            catch
            {
                if (safeHandle is not null)
                    safeHandle.Dispose();
                else
                    LinuxClose(fd);
                throw;
            }
        }

        ValidateReferenceFile(wavPath);
        return File.OpenRead(wavPath);
    }

    public sealed record CloneResult(
        string VoiceId,
        string OutputPath,
        double SourceDurationSeconds,
        int SourceSampleRate);

    /// <summary>
    /// Extract a BlueTTS V3 voice style from <paramref name="wavPath"/> and atomically write
    /// <c>models/bluetts/voices/&lt;voiceId&gt;.json</c>.
    /// </summary>
    public static CloneResult CloneFromWav(
        string modelsRoot,
        string wavPath,
        string voiceId,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        cancellationToken.ThrowIfCancellationRequested();

        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare))
            throw new ArgumentException(
                $"'{voiceId}' is not a valid voice name (use letters, digits, hyphens, or underscores).",
                nameof(voiceId));

        ValidateReferenceFile(wavPath);

        string refEncoderPath = BlueTtsAssets.ReferenceEncoderPathFor(modelsRoot);
        if (!File.Exists(refEncoderPath))
            throw new FileNotFoundException(
                $"BlueTTS voice cloning encoder (reference_encoder.onnx) is not installed at '{refEncoderPath}'. " +
                "Download the Voice Cloning pack first.",
                refEncoderPath);

        (float[] mono, int srcSr) = ReadWavMonoFloat32(wavPath);
        double durationSec = (double)mono.Length / srcSr;
        if (durationSec < MinDurationSeconds)
            throw new ArgumentException(
                $"Reference clip is {durationSec:F2} s: use at least 1.0 s of clean speech (8–10 s works best).",
                nameof(wavPath));
        if (durationSec > MaxDurationSeconds)
            throw new ArgumentException(
                $"Reference clip is {durationSec:F1} s: maximum supported clip length is {MaxDurationSeconds:0} s (8–10 s works best).",
                nameof(wavPath));

        cancellationToken.ThrowIfCancellationRequested();

        float[] prepared = PrepareReferenceWaveform(mono, srcSr, TargetSampleRate, PadMultiple);
        string modelTag = ReadModelTagOrDefault(modelsRoot);

        var sessionConfig = new OrtSessionConfig(
            Provider: provider,
            DeviceId: 0,
            IntraOpThreads: Math.Max(0, intraOpThreads),
            InterOpThreads: 1,
            EnableOptCache: false,
            OptCacheDir: null,
            CacheOwnerTag: "bluetts-cloner",
            GraphOptimizationLevel: GraphOptimizationLevel.ORT_ENABLE_ALL);

        float[] styleTtl;
        int[] styleTtlDims;
        float[] styleDp;
        int[] styleDpDims;

        using var session = OrtSessionFactory.Create(refEncoderPath, sessionConfig, out _);
        string[] refOutputs = ["style_ttl", "style_dp"];
        foreach (string reqOut in refOutputs)
        {
            if (!session.OutputMetadata.ContainsKey(reqOut))
                throw new InvalidDataException($"reference_encoder.onnx is missing required output '{reqOut}'.");
        }

        var (runOptions, reg) = OrtDrainGate.CreateRunOptions(cancellationToken);
        using var _1 = runOptions;
        using var _2 = reg;

        cancellationToken.ThrowIfCancellationRequested();
        var wavTensor = new DenseTensor<float>(prepared, [1, prepared.Length]);
        try
        {
            using var results = session.Run([NamedOnnxValue.CreateFromTensor("wav", wavTensor)], refOutputs, runOptions);
            cancellationToken.ThrowIfCancellationRequested();

            var ttlTensor = results[0].AsTensor<float>();
            var dpTensor = results[1].AsTensor<float>();

            styleTtlDims = ttlTensor.Dimensions.ToArray();
            styleDpDims = dpTensor.Dimensions.ToArray();
            styleTtl = ttlTensor is DenseTensor<float> d1 ? d1.Buffer.ToArray() : ttlTensor.ToArray();
            styleDp = dpTensor is DenseTensor<float> d2 ? d2.Buffer.ToArray() : dpTensor.ToArray();
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("BlueTTS voice cloning cancelled: ONNX Run terminated.", cancellationToken);
        }

        foreach (float f in styleTtl)
            if (!float.IsFinite(f))
                throw new InvalidDataException("reference_encoder.onnx returned non-finite style_ttl values.");
        foreach (float f in styleDp)
            if (!float.IsFinite(f))
                throw new InvalidDataException("reference_encoder.onnx returned non-finite style_dp values.");

        string voicesDir = BlueTtsAssets.VoicesDirectoryFor(modelsRoot);
        Directory.CreateDirectory(voicesDir);
        string outPath = StorePath.Under(voicesDir, bare + ".json")
            ?? throw new ArgumentException($"Voice id '{voiceId}' resolves outside BlueTTS voices directory.", nameof(voiceId));
        string tmpPath = StorePath.Under(voicesDir, $".{bare}.{Guid.NewGuid():N}.tmp")
            ?? throw new InvalidOperationException("Failed to allocate temp path inside BlueTTS voices directory.");

        try
        {
            string json = SerializeVoiceStyleJson(
                styleTtl, styleTtlDims, styleDp, styleDpDims, modelTag, Path.GetFileName(wavPath));
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, outPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }

        return new CloneResult(bare, outPath, durationSec, srcSr);
    }

    /// <summary>
    /// Prepare mono audio for <c>reference_encoder.onnx</c>: Kaiser-windowed sinc resample
    /// to <paramref name="targetSampleRate"/> + 16-bit grid rounding when sample rate differs,
    /// then zero-pad on the right to a multiple of <paramref name="padMultiple"/>.
    /// </summary>
    public static float[] PrepareReferenceWaveform(
        float[] mono,
        int sourceSampleRate,
        int targetSampleRate = TargetSampleRate,
        int padMultiple = PadMultiple)
    {
        float[] wav = mono;
        if (sourceSampleRate != targetSampleRate)
        {
            wav = ResampleTraining(mono, sourceSampleRate, targetSampleRate);
            for (int i = 0; i < wav.Length; i++)
                wav[i] = MathF.Round(wav[i] * 32767f) / 32767f;
        }

        int rem = wav.Length % padMultiple;
        if (rem == 0) return wav;
        int paddedLen = wav.Length + (padMultiple - rem);
        var padded = new float[paddedLen];
        Array.Copy(wav, padded, wav.Length);
        return padded;
    }

    /// <summary>
    /// Pure-C# port of <c>blue_onnx/style.py</c> <c>_resample_training</c> (Kaiser-windowed
    /// sinc interpolation matching torchaudio <c>sinc_interp_kaiser</c>).
    /// </summary>
    public static float[] ResampleTraining(
        float[] wav,
        int origSr,
        int newSr,
        int lowpassFilterWidth = LowpassFilterWidth,
        double rolloff = Rolloff,
        double beta = KaiserBeta)
    {
        if (origSr <= 0) throw new ArgumentOutOfRangeException(nameof(origSr));
        if (newSr <= 0) throw new ArgumentOutOfRangeException(nameof(newSr));
        if (wav.Length == 0 || origSr == newSr) return (float[])wav.Clone();

        int g = Gcd(origSr, newSr);
        int orig = origSr / g;
        int target = newSr / g;

        double baseFreq = Math.Min(orig, target) * rolloff;
        int width = checked((int)Math.Ceiling((double)lowpassFilterWidth * orig / baseFreq));
        int outLen = checked((int)Math.Ceiling((double)target * wav.Length / orig));
        double i0Beta = BesselI0(beta);
        double scale = baseFreq / orig;

        long kernelLenLong = 2L * width + orig;
        if (kernelLenLong > int.MaxValue || (long)target * kernelLenLong > MaxPolyphaseTableElements)
        {
            // O(1)-memory exact Kaiser-sinc path for coprime/large-LCM sample rates (e.g. 44101 -> 44100):
            // mathematically identical to the polyphase kernel table with zero multi-GB allocation.
            var direct = new float[outLen];
            double ratioStep = (double)orig / target;
            double tapHalfSpan = lowpassFilterWidth / scale;
            for (int o = 0; o < outLen; o++)
            {
                double center = o * ratioStep;
                int mStart = Math.Max(0, (int)Math.Ceiling(center - tapHalfSpan));
                int mEnd = Math.Min(wav.Length - 1, (int)Math.Floor(center + tapHalfSpan));
                float acc = 0f;
                for (int m = mStart; m <= mEnd; m++)
                {
                    double t = (m - center) * scale;
                    if (t < -lowpassFilterWidth) t = -lowpassFilterWidth;
                    else if (t > lowpassFilterWidth) t = lowpassFilterWidth;
                    double r = t / lowpassFilterWidth;
                    double win = BesselI0(beta * Math.Sqrt(Math.Max(0.0, 1.0 - r * r))) / i0Beta;
                    double tPi = t * Math.PI;
                    double sinc = tPi == 0.0 ? 1.0 : Math.Sin(tPi) / tPi;
                    acc += wav[m] * (float)(sinc * win * scale);
                }
                direct[o] = acc;
            }
            return direct;
        }

        int kernelLen = (int)kernelLenLong;
        int tableLen = checked(target * kernelLen);
        var kernels = new float[tableLen];

        for (int p = 0; p < target; p++)
        {
            double phase = -(double)p / target;
            int rowOff = p * kernelLen;
            for (int k = 0; k < kernelLen; k++)
            {
                double idx = (k - width) / (double)orig;
                double t = (phase + idx) * baseFreq;
                if (t < -lowpassFilterWidth) t = -lowpassFilterWidth;
                else if (t > lowpassFilterWidth) t = lowpassFilterWidth;

                double ratio = t / lowpassFilterWidth;
                double arg = Math.Max(0.0, 1.0 - ratio * ratio);
                double win = BesselI0(beta * Math.Sqrt(arg)) / i0Beta;

                double tPi = t * Math.PI;
                double sinc = tPi == 0.0 ? 1.0 : Math.Sin(tPi) / tPi;
                kernels[rowOff + k] = (float)(sinc * win * scale);
            }
        }

        // Pad input: width zeros left, width + orig zeros right.
        var padded = new float[checked(wav.Length + 2 * width + orig)];
        Array.Copy(wav, 0, padded, width, wav.Length);

        var output = new float[outLen];
        int numFrames = (padded.Length - kernelLen) / orig + 1;

        for (int f = 0; f < numFrames; f++)
        {
            int srcOff = f * orig;
            int dstBase = f * target;
            if (dstBase >= outLen) break;

            int phases = Math.Min(target, outLen - dstBase);
            for (int p = 0; p < phases; p++)
            {
                int kOff = p * kernelLen;
                float acc = 0f;
                for (int k = 0; k < kernelLen; k++)
                    acc += padded[srcOff + k] * kernels[kOff + k];
                output[dstBase + p] = acc;
            }
        }

        return output;
    }

    /// <summary>
    /// Pure-C# RIFF/WAVE reader supporting 16/24/32-bit PCM and 32-bit IEEE float,
    /// averaging multi-channel files down to mono float32 in [-1, 1].
    /// </summary>
    public static (float[] Samples, int SampleRate) ReadWavMonoFloat32(string path)
    {
        using var fs = OpenRegularWavStream(path);
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);

        if (fs.Length < 44)
            throw new InvalidDataException("File is too small to be a valid WAV file.");
        if (fs.Length > MaxWavFileBytes)
            throw new InvalidDataException($"WAV file exceeds the {MaxWavFileBytes / (1024 * 1024)} MB safety limit.");

        string riff = new(br.ReadChars(4));
        _ = br.ReadUInt32();
        string wave = new(br.ReadChars(4));
        if (riff != "RIFF" || wave != "WAVE")
            throw new InvalidDataException("Reference audio must be an uncompressed RIFF/WAVE (.wav) file.");

        ushort audioFormat = 0;
        ushort channels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        bool hasFmt = false;
        long dataOffset = -1;
        uint dataSize = 0;

        while (fs.Position + 8 <= fs.Length)
        {
            string chunkId = new(br.ReadChars(4));
            uint chunkSize = br.ReadUInt32();
            long chunkStart = fs.Position;
            long chunkEnd = chunkStart + chunkSize;
            if (chunkEnd > fs.Length)
                throw new InvalidDataException($"WAV chunk '{chunkId}' extends past end of file.");

            if (chunkId == "fmt ")
            {
                if (chunkSize < 16)
                    throw new InvalidDataException("WAV fmt chunk is truncated.");
                audioFormat = br.ReadUInt16();
                channels = br.ReadUInt16();
                sampleRate = br.ReadInt32();
                _ = br.ReadInt32(); // byteRate
                _ = br.ReadUInt16(); // blockAlign
                bitsPerSample = br.ReadUInt16();

                // WAVE_FORMAT_EXTENSIBLE (0xFFFE): inspect subformat GUID first 2 bytes.
                if (audioFormat == 0xFFFE && chunkSize >= 40)
                {
                    _ = br.ReadUInt16(); // cbSize
                    _ = br.ReadUInt16(); // validBitsPerSample
                    _ = br.ReadUInt32(); // channelMask
                    audioFormat = br.ReadUInt16(); // SubFormat tag (1=PCM, 3=IEEE float)
                }
                hasFmt = true;
            }
            else if (chunkId == "data" && dataOffset < 0)
            {
                if (chunkSize > MaxWavFileBytes)
                    throw new InvalidDataException($"WAV data chunk exceeds {MaxWavFileBytes / (1024 * 1024)} MB safety limit.");
                dataOffset = chunkStart;
                dataSize = chunkSize;
            }

            // Chunks are word-aligned (padded to even byte boundary).
            long next = chunkEnd + (chunkSize & 1);
            fs.Position = Math.Min(next, fs.Length);
        }

        if (!hasFmt || dataOffset < 0)
            throw new InvalidDataException("WAV file is missing required fmt or data chunk.");
        if (channels == 0 || channels > MaxChannels || sampleRate < MinSampleRate || sampleRate > MaxSampleRate)
            throw new InvalidDataException(
                $"WAV has unsupported format (channels={channels}, sampleRate={sampleRate}; expected 1–{MaxChannels} ch, {MinSampleRate}–{MaxSampleRate} Hz).");
        if (audioFormat != 1 && audioFormat != 3)
            throw new InvalidDataException(
                $"Unsupported WAV compression format 0x{audioFormat:X4}; supply uncompressed PCM or IEEE float WAV.");

        bool supportedSampleFormat =
            (audioFormat == 1 && bitsPerSample is 16 or 24 or 32)
            || (audioFormat == 3 && bitsPerSample == 32);
        if (!supportedSampleFormat)
            throw new InvalidDataException(
                $"Unsupported WAV format=0x{audioFormat:X4} bits={bitsPerSample}; expected 16/24/32-bit PCM or 32-bit IEEE float.");

        int bytesPerSample = bitsPerSample / 8;

        int frameSize = checked(bytesPerSample * channels);
        int frameCount = (int)(dataSize / (uint)frameSize);
        double durationSec = (double)frameCount / sampleRate;
        // Reject clips far above MaxDurationSeconds BEFORE allocating sample buffers.
        if (durationSec > MaxDurationSeconds * 2.0)
            throw new ArgumentException(
                $"Reference clip is {durationSec:F1} s: maximum supported clip length is {MaxDurationSeconds:0} s (8–10 s works best).",
                nameof(path));

        fs.Position = dataOffset;
        byte[] dataBytes = br.ReadBytes((int)dataSize);
        if (dataBytes.Length < frameCount * frameSize)
            throw new InvalidDataException("WAV data chunk was truncated.");

        var mono = new float[frameCount];
        float invChannels = 1f / channels;

        for (int f = 0; f < frameCount; f++)
        {
            int frameOff = f * frameSize;
            float sum = 0f;
            for (int c = 0; c < channels; c++)
            {
                int off = frameOff + c * bytesPerSample;
                float v;
                if (audioFormat == 3 && bitsPerSample == 32)
                {
                    v = BitConverter.ToSingle(dataBytes, off);
                    if (!float.IsFinite(v))
                        throw new InvalidDataException("WAV IEEE float data contains non-finite (NaN/Infinity) samples.");
                }
                else if (audioFormat == 1 && bitsPerSample == 16)
                {
                    short s16 = BitConverter.ToInt16(dataBytes, off);
                    v = s16 / 32768f;
                }
                else if (audioFormat == 1 && bitsPerSample == 24)
                {
                    int s24 = dataBytes[off] | (dataBytes[off + 1] << 8) | ((sbyte)dataBytes[off + 2] << 16);
                    v = s24 / 8388608f;
                }
                else if (audioFormat == 1 && bitsPerSample == 32)
                {
                    int s32 = BitConverter.ToInt32(dataBytes, off);
                    v = (float)(s32 / 2147483648.0);
                }
                else
                {
                    throw new InvalidDataException($"Unsupported WAV format={audioFormat} bits={bitsPerSample}.");
                }
                sum += v;
            }
            mono[f] = sum * invChannels;
        }

        return (mono, sampleRate);
    }

    private static string ReadModelTagOrDefault(string modelsRoot)
    {
        string ttsPath = Path.Combine(BlueTtsAssets.DirectoryFor(modelsRoot), BlueTtsAssets.TtsConfigFileName);
        if (!File.Exists(ttsPath)) return BlueTtsAssets.ExpectedModelTag;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ttsPath));
            if (doc.RootElement.TryGetProperty("blue_release", out var rel)
                && rel.TryGetProperty("model", out var m)
                && m.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(m.GetString()))
                return m.GetString()!;
        }
        catch { }
        return BlueTtsAssets.ExpectedModelTag;
    }

    private static string SerializeVoiceStyleJson(
        float[] styleTtl,
        int[] styleTtlDims,
        float[] styleDp,
        int[] styleDpDims,
        string modelTag,
        string refWavBaseName)
    {
        using var ms = new MemoryStream(64 * 1024);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();

            w.WritePropertyName("style_ttl");
            WriteTensorJson(w, styleTtl, styleTtlDims);

            w.WritePropertyName("style_dp");
            WriteTensorJson(w, styleDp, styleDpDims);

            w.WriteString("model", modelTag);

            w.WriteStartObject("metadata");
            w.WriteString("ref_wav", refWavBaseName);
            w.WriteBoolean("cloned", true);
            w.WriteEndObject();

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteTensorJson(Utf8JsonWriter w, float[] data, int[] dims)
    {
        w.WriteStartObject();
        w.WritePropertyName("data");
        int offset = 0;
        WriteNestedArray(w, data, dims, 0, ref offset);
        w.WritePropertyName("dims");
        w.WriteStartArray();
        foreach (int d in dims) w.WriteNumberValue(d);
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteNestedArray(Utf8JsonWriter w, float[] data, int[] dims, int dimIdx, ref int offset)
    {
        w.WriteStartArray();
        int len = dims[dimIdx];
        if (dimIdx == dims.Length - 1)
        {
            for (int i = 0; i < len; i++)
                w.WriteNumberValue(data[offset++]);
        }
        else
        {
            for (int i = 0; i < len; i++)
                WriteNestedArray(w, data, dims, dimIdx + 1, ref offset);
        }
        w.WriteEndArray();
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            int t = a % b;
            a = b;
            b = t;
        }
        return a;
    }

    // Modified Bessel function of the first kind I_0(x), accurate to ~1e-15 across all x <= 30.
    private static double BesselI0(double x)
    {
        double ax = Math.Abs(x);
        double sum = 1.0;
        double term = 1.0;
        double halfXSq = 0.25 * ax * ax;
        for (int k = 1; k <= 40; k++)
        {
            term *= halfXSq / (k * k);
            sum += term;
            if (term < sum * 1e-16) break;
        }
        return sum;
    }
}
