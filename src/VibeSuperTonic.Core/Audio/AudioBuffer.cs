using System.Buffers.Binary;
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
    /// result is a loud click rather than a quiet clip.
    /// </summary>
    public static short[] FloatToPcm16(ReadOnlySpan<float> samples)
    {
        var pcm = new short[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            if (!float.IsFinite(s)) s = 0f;
            else if (s > 1f) s = 1f;
            else if (s < -1f) s = -1f;
            pcm[i] = (short)(s * 32767f);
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
