using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace VibeSuperTonic.Launcher.Export;

internal readonly record struct WavPcmFormat(int SampleRate, int Channels, int BitsPerSample)
{
    public int BlockAlign => Channels * (BitsPerSample / 8);
    public int AvgBytesPerSecond => SampleRate * BlockAlign;
}

/// <summary>
/// Media Foundation transcoder: reads a PCM WAV file at its native sample rate
/// and writes an MP3 or AAC/M4A file at the requested bitrate. Built on the
/// SourceReader → SinkWriter pattern — the simplest MF pipeline for one-shot
/// transcoding. No external dependencies; uses only Windows-shipped DLLs
/// (mfplat, mfreadwrite, mfuuid).
///
/// Why MF and not LAME / NAudio:
/// - Zero extra binaries to ship (the project already values its zero-dep posture).
/// - Both MP3 and AAC encoders are built into every Windows install since Vista/7.
/// - Same code path serves both formats; container is inferred from the .mp3/.m4a extension.
///
/// Bitrate clamping: the AAC encoder accepts only a small set of average-bytes-per-
/// second values; anything else fails SetOutputMediaType silently. We map the
/// requested kbps to the closest supported value before configuring the sink.
/// </summary>
internal static class MfAudioEncoder
{
    private const long MaxWavSkipChunkBytes = 64L * 1024 * 1024;
    private static readonly int[] DefaultAacSampleRates = { 44100, 48000 };

    public static void TranscodeWavToOutput(
        string wavPath, string outputPath,
        ExportFormat fmt, int bitrateBps,
        IProgress<string>? log, CancellationToken ct)
    {
        Check(MfApi.MFStartup(MfApi.MF_VERSION, 0), "MFStartup");
        try
        {
            TranscodeCore(wavPath, outputPath, fmt, bitrateBps, log, ct);
        }
        finally
        {
            try { MfApi.MFShutdown(); } catch { }
        }
    }

    internal static WavPcmFormat ReadWavFormat(string wavPath)
    {
        using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ReadWavFormat(fs);
    }

    internal static WavPcmFormat ReadWavFormat(Stream stream)
    {
        Span<byte> riff = stackalloc byte[12];
        if (!ReadExactly(stream, riff)
            || !riff[..4].SequenceEqual("RIFF"u8)
            || !riff[8..12].SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("Source file is not a RIFF/WAVE stream.");
        }

        Span<byte> head = stackalloc byte[8];
        Span<byte> fmt = stackalloc byte[40];
        while (ReadExactly(stream, head))
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(head[4..8]);
            long bodySkip = (long)size + (size & 1L);
            if (bodySkip > MaxWavSkipChunkBytes)
                throw new InvalidDataException($"WAV chunk '{System.Text.Encoding.ASCII.GetString(head[..4])}' exceeds safe size limit.");

            if (head[..4].SequenceEqual("fmt "u8))
            {
                if (size < 16)
                    throw new InvalidDataException($"WAV 'fmt ' chunk too small ({size} bytes).");

                int toRead = (int)Math.Min(size, (uint)fmt.Length);
                if (!ReadExactly(stream, fmt[..toRead]))
                    throw new InvalidDataException("Truncated WAV 'fmt ' chunk.");

                ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[0..2]);
                bool isPcm = formatTag == 1;
                if (!isPcm && formatTag == 0xFFFE && toRead >= 40)
                {
                    // KSDATAFORMAT_SUBTYPE_PCM = {00000001-0000-0010-8000-00AA00389B71}
                    var sub = fmt[24..40];
                    isPcm = BinaryPrimitives.ReadUInt32LittleEndian(sub[0..4]) == 1
                        && BinaryPrimitives.ReadUInt16LittleEndian(sub[4..6]) == 0
                        && BinaryPrimitives.ReadUInt16LittleEndian(sub[6..8]) == 0x0010
                        && sub[8..16].SequenceEqual(new byte[] { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });
                }

                if (!isPcm)
                    throw new InvalidDataException($"Unsupported WAV format tag 0x{formatTag:X4} (expected PCM).");

                int channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..4]);
                int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt[4..8]);
                int bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..16]);

                if (channels is < 1 or > 8 || sampleRate is < 8000 or > 192000 || bitsPerSample is not (8 or 16 or 24 or 32))
                    throw new InvalidDataException($"Invalid PCM WAV parameters: {sampleRate} Hz, {channels} ch, {bitsPerSample}-bit.");

                return new WavPcmFormat(sampleRate, channels, bitsPerSample);
            }

            if (!SkipExactly(stream, bodySkip))
                break;
        }

        throw new InvalidDataException("WAV stream has no 'fmt ' chunk.");
    }

    internal static int SelectEncoderSampleRate(int inputSampleRate, IReadOnlyCollection<int> advertisedRates)
    {
        if (advertisedRates.Count == 0)
            throw new InvalidOperationException("Encoder advertised no sample rates.");

        int? best = null;
        int bestDelta = int.MaxValue;
        foreach (int sr in advertisedRates)
        {
            if (sr <= 0) continue;
            if (sr == inputSampleRate) return sr;

            int delta = Math.Abs(sr - inputSampleRate);
            if (best is null
                || delta < bestDelta
                || (delta == bestDelta && sr >= inputSampleRate && best.Value < inputSampleRate)
                || (delta == bestDelta && sr >= inputSampleRate && best.Value >= inputSampleRate && sr < best.Value))
            {
                best = sr;
                bestDelta = delta;
            }
        }

        return best ?? throw new InvalidOperationException("Encoder advertised no valid positive sample rates.");
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer[read..]);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private static bool SkipExactly(Stream stream, long count)
    {
        if (count <= 0) return true;
        if (stream.CanSeek)
        {
            long target = stream.Position + count;
            if (target > stream.Length) return false;
            stream.Position = target;
            return true;
        }

        Span<byte> scratch = stackalloc byte[512];
        while (count > 0)
        {
            int chunk = (int)Math.Min(count, scratch.Length);
            if (!ReadExactly(stream, scratch[..chunk])) return false;
            count -= chunk;
        }
        return true;
    }

    private static void TranscodeCore(string wavPath, string outputPath,
        ExportFormat fmt, int bitrateBps,
        IProgress<string>? log, CancellationToken ct)
    {
        WavPcmFormat wav = ReadWavFormat(wavPath);
        log?.Report($"Source WAV: {wav.SampleRate} Hz, {wav.Channels} ch, {wav.BitsPerSample}-bit.");

        IMFSourceReader? reader = null;
        IMFSinkWriter? writer = null;
        bool cancelled = false;

        try
        {
            Check(MfApi.MFCreateSourceReaderFromURL(wavPath, IntPtr.Zero, out reader), "MFCreateSourceReaderFromURL");
            Check(MfApi.MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, IntPtr.Zero, out writer), "MFCreateSinkWriterFromURL");

            int streamIndex = ConfigureSink(writer, fmt, wav, bitrateBps, log, out int encoderSampleRate, out int encoderChannels);
            ConfigureSource(reader, encoderSampleRate, encoderChannels);

            Check(writer.BeginWriting(), "SinkWriter.BeginWriting");

            long lastReportTicks = 0;
            // Source-reader stream selection 0 == the first (only) audio stream
            // for a WAV; ReadSample's anyStream output goes ignored.
            while (!ct.IsCancellationRequested)
            {
                int hr = reader.ReadSample(
                    MfApi.MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                    0,
                    out _,
                    out uint flags,
                    out long timestamp,
                    out IntPtr sample);
                Check(hr, "SourceReader.ReadSample");

                if ((flags & MfApi.MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                {
                    log?.Report("Source reader EOS.");
                    break;
                }
                if (sample == IntPtr.Zero) continue; // gap / no buffer yet

                try
                {
                    Check(writer.WriteSample((uint)streamIndex, sample), "SinkWriter.WriteSample");
                }
                finally
                {
                    Marshal.Release(sample);
                }

                long nowTicks = Environment.TickCount64;
                if (nowTicks - lastReportTicks >= 500)
                {
                    lastReportTicks = nowTicks;
                    double sec = timestamp / 1e7; // hns → seconds
                    log?.Report($"Encoded {sec:F1}s of audio…");
                }
            }

            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                log?.Report("Transcode cancelled.");
            }
            else
            {
                Check(writer.Finalize_(), "SinkWriter.Finalize");
                log?.Report("Transcode complete.");
            }
        }
        finally
        {
            if (writer is not null) Marshal.FinalReleaseComObject(writer);
            if (reader is not null) Marshal.FinalReleaseComObject(reader);
        }

        if (cancelled)
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Configures the source reader to deliver 16-bit PCM matching the encoder's
    /// input sample rate and channel count (a no-op passthrough when the codec
    /// accepts the WAV's native rate, or MF Audio Resampler DSP when the codec
    /// only advertises a distinct rate).
    /// </summary>
    private static void ConfigureSource(IMFSourceReader reader, int sampleRate, int channels)
    {
        uint blockAlign = (uint)(channels * 2);
        uint avgBytesPerSec = (uint)sampleRate * blockAlign;

        Check(MfApi.MFCreateMediaType(out var pcmType), "MFCreateMediaType(PCM)");
        try
        {
            SetMajor(pcmType, MfApi.MFMediaType_Audio);
            SetSubtype(pcmType, MfApi.MFAudioFormat_PCM);
            SetU32(pcmType, MfApi.MF_MT_AUDIO_NUM_CHANNELS, (uint)channels);
            SetU32(pcmType, MfApi.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)sampleRate);
            SetU32(pcmType, MfApi.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            SetU32(pcmType, MfApi.MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign);
            SetU32(pcmType, MfApi.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, avgBytesPerSec);
            Check(reader.SetCurrentMediaType(MfApi.MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, pcmType),
                "SourceReader.SetCurrentMediaType(PCM)");
            Check(reader.SetStreamSelection(MfApi.MF_SOURCE_READER_FIRST_AUDIO_STREAM, true), "SetStreamSelection");
        }
        finally { Marshal.FinalReleaseComObject(pcmType); }
    }

    /// <summary>
    /// Output type first (MP3 or AAC at target bitrate and matching sample rate),
    /// then PCM input type. MF docs are strict about this order — SetInputMediaType
    /// validates the encoder pairing against the already-set output type. Returns
    /// the stream index assigned by AddStream (always 0 here; we have one stream).
    /// </summary>
    private static int ConfigureSink(
        IMFSinkWriter writer,
        ExportFormat fmt,
        WavPcmFormat wav,
        int bitrateBps,
        IProgress<string>? log,
        out int chosenSampleRate,
        out int chosenChannels)
    {
        IMFMediaType? outType = null;
        IMFMediaType? inType = null;
        try
        {
            // AAC accepts a hand-built output type; MP3 only accepts one of the
            // encoder's advertised types (else MF_E_INVALIDMEDIATYPE).
            outType = fmt == ExportFormat.Aac
                ? BuildAacOutputType(wav, bitrateBps, log, out chosenSampleRate, out chosenChannels)
                : GetMp3OutputType(wav, bitrateBps, log, out chosenSampleRate, out chosenChannels);
            Check(MfApi.MFCreateMediaType(out inType), "MFCreateMediaType(input PCM)");
            Check(writer.AddStream(outType, out uint streamIdx), "SinkWriter.AddStream");

            uint blockAlign = (uint)(chosenChannels * 2);
            uint avgBytesPerSec = (uint)chosenSampleRate * blockAlign;
            SetMajor(inType, MfApi.MFMediaType_Audio);
            SetSubtype(inType, MfApi.MFAudioFormat_PCM);
            SetU32(inType, MfApi.MF_MT_AUDIO_NUM_CHANNELS, (uint)chosenChannels);
            SetU32(inType, MfApi.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)chosenSampleRate);
            SetU32(inType, MfApi.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            SetU32(inType, MfApi.MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign);
            SetU32(inType, MfApi.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, avgBytesPerSec);
            Check(writer.SetInputMediaType(streamIdx, inType, IntPtr.Zero), "SinkWriter.SetInputMediaType(PCM)");

            return (int)streamIdx;
        }
        finally
        {
            if (outType is not null) Marshal.FinalReleaseComObject(outType);
            if (inType is not null) Marshal.FinalReleaseComObject(inType);
        }
    }

    private static IMFMediaType BuildAacOutputType(
        WavPcmFormat wav,
        int bitrateBps,
        IProgress<string>? log,
        out int chosenSampleRate,
        out int chosenChannels)
    {
        var advertisedRates = QueryAdvertisedSampleRates(MfApi.MFAudioFormat_AAC, wav.Channels);
        if (advertisedRates.Count > 0)
        {
            chosenChannels = wav.Channels;
            chosenSampleRate = SelectEncoderSampleRate(wav.SampleRate, advertisedRates);
        }
        else
        {
            var anyChannelRates = QueryAdvertisedSampleRates(MfApi.MFAudioFormat_AAC, requiredChannels: null);
            chosenChannels = wav.Channels;
            chosenSampleRate = SelectEncoderSampleRate(
                wav.SampleRate,
                anyChannelRates.Count > 0 ? anyChannelRates : DefaultAacSampleRates);
        }

        if (chosenSampleRate != wav.SampleRate)
            log?.Report($"AAC encoder does not advertise {wav.SampleRate} Hz; resampling to {chosenSampleRate} Hz.");

        Check(MfApi.MFCreateMediaType(out var t), "MFCreateMediaType(AAC out)");
        try
        {
            int effectiveBps = ClampAacBitrate(bitrateBps);
            SetMajor(t, MfApi.MFMediaType_Audio);
            SetSubtype(t, MfApi.MFAudioFormat_AAC);
            SetU32(t, MfApi.MF_MT_AUDIO_NUM_CHANNELS, (uint)chosenChannels);
            SetU32(t, MfApi.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)chosenSampleRate);
            SetU32(t, MfApi.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            SetU32(t, MfApi.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(effectiveBps / 8));
            SetU32(t, MfApi.MF_MT_AAC_PAYLOAD_TYPE, 0);                       // raw AAC
            SetU32(t, MfApi.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29);  // AAC LC
            if (effectiveBps != bitrateBps) log?.Report($"Bitrate clamped to {effectiveBps / 1000} kbps for AAC encoder.");
            log?.Report($"AAC encoder output: {effectiveBps / 1000} kbps ({(chosenChannels == 1 ? "mono" : $"{chosenChannels}ch")} {chosenSampleRate / 1000.0:0.##} kHz).");
            return t;
        }
        catch
        {
            Marshal.FinalReleaseComObject(t);
            throw;
        }
    }

    private static List<int> QueryAdvertisedSampleRates(Guid subtype, int? requiredChannels)
    {
        var rates = new HashSet<int>();
        IMFCollection? coll = null;
        try
        {
            if (MfApi.MFTranscodeGetAudioOutputAvailableTypes(
                    in subtype, MfApi.MFT_ENUM_FLAG_ALL, IntPtr.Zero, out coll) < 0 || coll is null)
            {
                return [];
            }

            if (coll.GetElementCount(out uint count) < 0)
                return [];

            for (uint i = 0; i < count; i++)
            {
                if (coll.GetElement(i, out object elem) < 0 || elem is null)
                    continue;
                var mt = (IMFMediaType)elem;
                try
                {
                    if (mt.GetUINT32(MfApi.MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint sr) == 0 && sr > 0
                        && mt.GetUINT32(MfApi.MF_MT_AUDIO_NUM_CHANNELS, out uint ch) == 0
                        && (requiredChannels is null || ch == (uint)requiredChannels.Value))
                    {
                        rates.Add((int)sr);
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(mt);
                }
            }
        }
        catch
        {
            // Fall back cleanly if the MFT does not expose available types.
        }
        finally
        {
            if (coll is not null) Marshal.FinalReleaseComObject(coll);
        }

        return [.. rates];
    }

    /// <summary>
    /// Picks a COMPLETE MP3 output type from the encoder's advertised set —
    /// preferring exact match to the WAV's sample rate and channel count, falling
    /// back to the closest advertised sample rate only when the encoder literally
    /// does not advertise the input rate. Hand-built MP3 types fail
    /// SetInputMediaType with MF_E_INVALIDMEDIATYPE because they lack the
    /// MPEG layer-3 user-data blob.
    /// </summary>
    private static IMFMediaType GetMp3OutputType(
        WavPcmFormat wav,
        int bitrateBps,
        IProgress<string>? log,
        out int chosenSampleRate,
        out int chosenChannels)
    {
        Check(MfApi.MFTranscodeGetAudioOutputAvailableTypes(
                MfApi.MFAudioFormat_MP3, MfApi.MFT_ENUM_FLAG_ALL, IntPtr.Zero, out var coll),
            "MFTranscodeGetAudioOutputAvailableTypes(MP3)");

        var candidates = new List<(IMFMediaType Mt, int SampleRate, int Channels, int Bps)>();
        IMFMediaType? best = null;
        bool returned = false;
        try
        {
            Check(coll.GetElementCount(out uint count), "IMFCollection.GetElementCount");
            for (uint i = 0; i < count; i++)
            {
                Check(coll.GetElement(i, out object elem), "IMFCollection.GetElement");
                var mt = (IMFMediaType)elem;
                bool kept = false;
                try
                {
                    if (mt.GetUINT32(MfApi.MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint sr) == 0 && sr > 0 &&
                        mt.GetUINT32(MfApi.MF_MT_AUDIO_NUM_CHANNELS, out uint ch) == 0 && ch > 0 &&
                        mt.GetUINT32(MfApi.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, out uint abps) == 0)
                    {
                        candidates.Add((mt, (int)sr, (int)ch, (int)abps * 8));
                        kept = true;
                    }
                }
                finally
                {
                    if (!kept) Marshal.FinalReleaseComObject(mt);
                }
            }

            if (candidates.Count == 0)
                throw new InvalidOperationException("MP3 encoder advertised no audio output types.");

            var channelMatches = candidates.Where(c => c.Channels == wav.Channels).ToList();
            var pool = channelMatches.Count > 0 ? channelMatches : candidates;
            int selectedChannels = pool[0].Channels;
            if (channelMatches.Count == 0)
            {
                // Pick closest channel count if exact channel count isn't advertised.
                selectedChannels = candidates.OrderBy(c => Math.Abs(c.Channels - wav.Channels)).First().Channels;
                pool = candidates.Where(c => c.Channels == selectedChannels).ToList();
            }
            chosenChannels = selectedChannels;

            var rates = pool.Select(c => c.SampleRate).Distinct().ToList();
            chosenSampleRate = SelectEncoderSampleRate(wav.SampleRate, rates);
            if (chosenSampleRate != wav.SampleRate)
                log?.Report($"MP3 encoder does not advertise {wav.SampleRate} Hz; resampling to {chosenSampleRate} Hz.");

            int bestDelta = int.MaxValue, chosenBps = 0;
            foreach (var c in pool)
            {
                if (c.SampleRate != chosenSampleRate) continue;
                int d = Math.Abs(c.Bps - bitrateBps);
                if (d < bestDelta)
                {
                    bestDelta = d;
                    chosenBps = c.Bps;
                    best = c.Mt;
                }
            }

            if (best is null)
                throw new InvalidOperationException($"MP3 encoder advertised no {chosenSampleRate} Hz output type.");

            log?.Report($"MP3 encoder output: {chosenBps / 1000} kbps ({(chosenChannels == 1 ? "mono" : $"{chosenChannels}ch")} {chosenSampleRate / 1000.0:0.##} kHz).");
            returned = true;
            return best;
        }
        finally
        {
            foreach (var c in candidates)
            {
                if (!returned || !ReferenceEquals(c.Mt, best))
                    Marshal.FinalReleaseComObject(c.Mt);
            }
            Marshal.FinalReleaseComObject(coll);
        }
    }

    private static int ClampAacBitrate(int bps)
    {
        // The Microsoft AAC encoder accepts exactly four average-bytes-per-second
        // values: 12000, 16000, 20000, 24000 — i.e. 96, 128, 160, 192 kbps.
        int[] supported = { 96_000, 128_000, 160_000, 192_000 };
        return PickClosest(bps, supported);
    }

    private static int PickClosest(int target, int[] choices)
    {
        int best = choices[0];
        int bestDelta = Math.Abs(target - best);
        for (int i = 1; i < choices.Length; i++)
        {
            int d = Math.Abs(target - choices[i]);
            if (d < bestDelta) { best = choices[i]; bestDelta = d; }
        }
        return best;
    }

    private static void SetMajor(IMFMediaType t, Guid g) => Check(t.SetGUID(MfApi.MF_MT_MAJOR_TYPE, g), "SetGUID(MAJOR_TYPE)");
    private static void SetSubtype(IMFMediaType t, Guid g) => Check(t.SetGUID(MfApi.MF_MT_SUBTYPE, g), "SetGUID(SUBTYPE)");
    private static void SetU32(IMFMediaType t, Guid attr, uint v) => Check(t.SetUINT32(attr, v), "SetUINT32");

    private static void Check(int hr, string op)
    {
        if (hr < 0) throw new InvalidOperationException($"{op} failed (HRESULT 0x{hr:X8})");
    }
}
