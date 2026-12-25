using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace VibeSuperTonic.Core.Audio;

/// <summary>
/// PCM conversion and a minimal WAV writer. Both hosts need these and neither
/// needs a dependency for them: the engine's native output is 44100 Hz mono
/// s16le, which is also what SAPI wants and what the PulseAudio sink will be
/// opened with, so nothing in the chain resamples.
/// </summary>
public static class AudioBuffer
{
    /// <summary>
    /// Float samples to 16-bit PCM, clamped. Values outside ±1 are produced by
    /// the vocoder often enough to matter; without the clamp they wrap and the
    /// result is a loud click rather than a quiet clip. Non-finite samples
    /// (NaN, ±Infinity) become 0.
    /// </summary>
    public static short[] FloatToPcm16(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return [];

        var pcm = new short[samples.Length];
        int i = 0;

        int fCount = Vector<float>.Count;
        int sCount = Vector<short>.Count;
        if (Vector.IsHardwareAccelerated && sCount == fCount * 2 && samples.Length >= sCount)
        {
            var expMask = new Vector<int>(0x7F800000);
            var negOne = new Vector<float>(-1f);
            var posOne = new Vector<float>(1f);
            var scale = new Vector<float>(32767f);
            var pcmSpan = pcm.AsSpan();

            int limit = samples.Length - sCount;
            for (; i <= limit; i += sCount)
            {
                var v0 = new Vector<float>(samples.Slice(i, fCount));
                var v1 = new Vector<float>(samples.Slice(i + fCount, fCount));

                var fin0 = Vector.AsVectorSingle(Vector.OnesComplement(
                    Vector.Equals(Vector.BitwiseAnd(Vector.AsVectorInt32(v0), expMask), expMask)));
                var fin1 = Vector.AsVectorSingle(Vector.OnesComplement(
                    Vector.Equals(Vector.BitwiseAnd(Vector.AsVectorInt32(v1), expMask), expMask)));

                v0 = Vector.ConditionalSelect(fin0, v0, Vector<float>.Zero);
                v1 = Vector.ConditionalSelect(fin1, v1, Vector<float>.Zero);

                v0 = Vector.Min(Vector.Max(v0, negOne), posOne) * scale;
                v1 = Vector.Min(Vector.Max(v1, negOne), posOne) * scale;

                Vector.Narrow(Vector.ConvertToInt32(v0), Vector.ConvertToInt32(v1))
                    .CopyTo(pcmSpan.Slice(i, sCount));
            }
        }

        for (; i < samples.Length; i++)
        {
            float s = samples[i];
            if (!float.IsFinite(s)) s = 0f;
            else if (s > 1f) s = 1f;
            else if (s < -1f) s = -1f;
            pcm[i] = (short)(s * 32767f);
        }
        return pcm;
    }

    /// <summary>
    /// Peak-normalise float audio to full scale and convert to clamped 16-bit PCM
    /// (matching upstream Piper VITS normalisation). Non-finite samples are ignored
    /// during peak detection and emitted as 0.
    /// </summary>
    public static short[] NormalizeFloatToPcm16(ReadOnlySpan<float> audio)
    {
        if (audio.IsEmpty) return [];

        float peak = 0f;
        int i = 0;
        int fCount = Vector<float>.Count;
        int sCount = Vector<short>.Count;
        var expMask = new Vector<int>(0x7F800000);

        if (Vector.IsHardwareAccelerated && audio.Length >= fCount)
        {
            var peakVec = Vector<float>.Zero;
            int limit = audio.Length - fCount;
            for (; i <= limit; i += fCount)
            {
                var v = new Vector<float>(audio.Slice(i, fCount));
                var fin = Vector.AsVectorSingle(Vector.OnesComplement(
                    Vector.Equals(Vector.BitwiseAnd(Vector.AsVectorInt32(v), expMask), expMask)));
                v = Vector.ConditionalSelect(fin, Vector.Abs(v), Vector<float>.Zero);
                peakVec = Vector.Max(peakVec, v);
            }
            for (int lane = 0; lane < fCount; lane++)
            {
                if (peakVec[lane] > peak) peak = peakVec[lane];
            }
        }

        for (; i < audio.Length; i++)
        {
            float s = audio[i];
            if (!float.IsFinite(s)) continue;
            float abs = Math.Abs(s);
            if (abs > peak) peak = abs;
        }

        var pcm = new short[audio.Length];
        if (peak < 1e-8f) return pcm;

        float gain = 1f / peak;
        i = 0;
        if (Vector.IsHardwareAccelerated && sCount == fCount * 2 && audio.Length >= sCount)
        {
            var gainVec = new Vector<float>(gain);
            var scaleVec = new Vector<float>(32767f);
            var minVec = new Vector<float>(-32767f);
            var maxVec = new Vector<float>(32767f);
            var pcmSpan = pcm.AsSpan();

            int limit = audio.Length - sCount;
            for (; i <= limit; i += sCount)
            {
                var v0 = new Vector<float>(audio.Slice(i, fCount));
                var v1 = new Vector<float>(audio.Slice(i + fCount, fCount));

                var fin0 = Vector.AsVectorSingle(Vector.OnesComplement(
                    Vector.Equals(Vector.BitwiseAnd(Vector.AsVectorInt32(v0), expMask), expMask)));
                var fin1 = Vector.AsVectorSingle(Vector.OnesComplement(
                    Vector.Equals(Vector.BitwiseAnd(Vector.AsVectorInt32(v1), expMask), expMask)));

                v0 = Vector.ConditionalSelect(fin0, v0, Vector<float>.Zero);
                v1 = Vector.ConditionalSelect(fin1, v1, Vector<float>.Zero);

                v0 = Vector.Min(Vector.Max((v0 * gainVec) * scaleVec, minVec), maxVec);
                v1 = Vector.Min(Vector.Max((v1 * gainVec) * scaleVec, minVec), maxVec);

                Vector.Narrow(Vector.ConvertToInt32(v0), Vector.ConvertToInt32(v1))
                    .CopyTo(pcmSpan.Slice(i, sCount));
            }
        }

        for (; i < pcm.Length; i++)
        {
            float s = audio[i];
            pcm[i] = float.IsFinite(s)
                ? (short)Math.Clamp(s * gain * 32767f, -32767f, 32767f)
                : (short)0;
        }
        return pcm;
    }

    /// <summary>Number of whole samples in a byte count of 16-bit PCM.</summary>
    public static int BytesToSamples(long bytes) => (int)(bytes / sizeof(short));

    /// <summary>Duration of a 16-bit mono PCM buffer.</summary>
    public static TimeSpan Duration(int sampleCount, int sampleRate) =>
        sampleRate <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)sampleCount / sampleRate);
}

/// <summary>
/// 44-byte canonical RIFF/WAVE header plus samples. Enough for mono 16-bit PCM
/// and deliberately nothing more — the moment this needs formats, it should
/// become a real encoder rather than grow options.
/// </summary>
public static class WavWriter
{
    /// <summary>
    /// Write a canonical 44-byte RIFF/WAVE PCM16 header. Pass
    /// <see cref="uint.MaxValue"/> for <paramref name="dataBytes"/> when
    /// streaming to an unseekable pipe.
    /// </summary>
    public static void WritePcm16Header(Stream stream, int sampleRate, int channels, uint dataBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0 || channels > 64) throw new ArgumentOutOfRangeException(nameof(channels));

        short blockAlign = (short)(channels * sizeof(short));
        int byteRate = checked(sampleRate * blockAlign);
        uint riffSize = dataBytes == uint.MaxValue ? uint.MaxValue : checked(36u + dataBytes);

        Span<byte> header = stackalloc byte[44];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], riffSize);
        "WAVE"u8.CopyTo(header[8..]);
        "fmt "u8.CopyTo(header[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], dataBytes);

        stream.Write(header);
    }

    public static void WriteMono16(Stream stream, ReadOnlySpan<short> samples, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

        long dataBytesLong = (long)samples.Length * sizeof(short);
        if (dataBytesLong > uint.MaxValue - 36)
            throw new ArgumentOutOfRangeException(nameof(samples), "WAV data exceeds 4 GiB RIFF limit");

        WritePcm16Header(stream, sampleRate, channels: 1, (uint)dataBytesLong);

        if (samples.IsEmpty) return;
        if (BitConverter.IsLittleEndian)
        {
            stream.Write(MemoryMarshal.AsBytes(samples));
            return;
        }

        var bytes = new byte[dataBytesLong];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
        stream.Write(bytes);
    }

    public static void WriteMono16(string path, ReadOnlySpan<short> samples, int sampleRate)
    {
        using var fs = File.Create(path);
        WriteMono16(fs, samples, sampleRate);
    }
}
