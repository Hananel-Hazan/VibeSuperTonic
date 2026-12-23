using System.Buffers;
using System.Buffers.Binary;
using VibeSuperTonic.Core.Audio;

namespace VibeSuperTonic.Core.Ipc;

/// <summary>
/// Turns a <see cref="RequestVerb.Render"/> reply stream into a WAV.
///
/// <para><b>Why this is in Core and not in vst-ctl, where it runs.</b> It is the
/// half of the Speech Dispatcher feature that decides whether a screen reader
/// hears anything, and every rule it enforces fails silently: a truncated render
/// that exits 0 is a sentence the user never hears and nothing logs. In
/// <c>Program.cs</c> as a static local function it could only be tested by
/// starting a daemon and a client; here it is a loop over a line source, and the
/// suite can hand it a truncated stream, an error reply, a chunk of unreadable
/// base64 and a render that produces no samples. docs/TESTING-PLAN.md, "where a
/// check belongs": it is about logic and needs no model, network or device.</para>
///
/// <para><b>The one rule everything here serves: never report success having
/// produced no audio.</b> That is trap 14, it is the same failure a missing
/// espeak dictionary has, and here the person on the other end of it is
/// navigating by ear.</para>
/// </summary>
public static class RenderWav
{
    /// <summary>A canonical PCM WAV header is 44 bytes.</summary>
    public const int HeaderBytes = 44;

    /// <summary>
    /// Read replies until one is final, writing audio to <paramref name="output"/>.
    /// Returns the process exit code the caller should use.
    /// </summary>
    /// <param name="readLine">One reply line, or null when the peer went away.</param>
    /// <param name="output">Where the WAV goes. Not seeked — see <see cref="WriteHeader"/>.</param>
    /// <param name="error">Diagnostics. Speech Dispatcher logs a module's stderr,
    /// so this is the only place a failure becomes visible to anyone.</param>
    /// <param name="stopped">
    /// True when the caller has been asked to stop — a SIGTERM from speechd, which
    /// under route B is what a <c>STOP</c> command becomes. <b>A stop is not a
    /// failure</b>: Orca sends one on nearly every keystroke, and reporting each as
    /// an error would fill the user's log with the sound of the product working.
    /// </param>
    /// <param name="progress">
    /// Called with the running sample count after each chunk is written, on the
    /// calling thread. The Export tab's progress line; nothing else passes it.
    /// </param>
    /// <param name="onMark">
    /// Called for each SSML bookmark, in order, BEFORE the samples of the reply
    /// that carried it are written — so a reader that sees the audio past a mark's
    /// position has already been told about the mark, as far as two pipes allow.
    /// Null ignores marks, which is every caller that did not ask for them.
    /// </param>
    public static int Read(
        Func<string?> readLine,
        Stream output,
        TextWriter error,
        Func<bool>? stopped = null,
        Action<long>? progress = null,
        Action<RenderMark>? onMark = null)
    {
        bool wroteHeader = false;
        int headerRate = 0;
        int headerChannels = 0;
        long samples = 0;

        while (true)
        {
            if (stopped?.Invoke() == true) return StopHere(output, wroteHeader);

            string? line = readLine();
            if (line is null)
            {
                if (stopped?.Invoke() == true) return StopHere(output, wroteHeader);

                // A TRUNCATED RENDER IS A FAILURE EVEN IF AUDIO WAS ALREADY
                // WRITTEN. Half an utterance is the shape of a daemon that died
                // mid-sentence, and a screen reader that hears half a sentence
                // and no error has no way to know it was cut off.
                error.WriteLine("the daemon closed the connection mid-render");
                return 1;
            }

            var reply = Protocol.TryDecode<Response>(line);
            if (reply is null)
            {
                error.WriteLine($"unparseable reply: {line}");
                return 1;
            }

            if (!reply.Ok)
            {
                error.WriteLine(reply.Error ?? "render failed");
                return 1;
            }

            if (reply.Audio is not { } audio)
            {
                error.WriteLine("a render reply carried no audio field");
                return 1;
            }

            if (!wroteHeader)
            {
                if (audio.SampleRate <= 0)
                {
                    // The empty-text case: the daemon rendered nothing and said
                    // so. Not an error, and not a WAV either — a zero-byte
                    // stdout is what a player handles best, and speechd's
                    // server-side audio treats it as an utterance with no
                    // samples rather than as a broken one.
                    return 0;
                }

                if (audio.Channels <= 0 || audio.Channels > 64)
                {
                    error.WriteLine($"a render reply carried an invalid channel count ({audio.Channels})");
                    return 1;
                }

                try
                {
                    WriteHeader(output, audio.SampleRate, audio.Channels);
                }
                catch (IOException)
                {
                    return 0;
                }

                wroteHeader = true;
                headerRate = audio.SampleRate;
                headerChannels = audio.Channels;
            }
            else if (audio.SampleRate != headerRate)
            {
                error.WriteLine(
                    $"the render changed sample rate mid-stream ({headerRate} -> {audio.SampleRate})");
                return 1;
            }
            else if (audio.Channels != headerChannels)
            {
                error.WriteLine(
                    $"the render changed channel count mid-stream ({headerChannels} -> {audio.Channels})");
                return 1;
            }

            if (audio.Marks is { } marks && onMark is not null)
            {
                foreach (var mark in marks) onMark(mark);
            }

            if (audio.Pcm is { Length: > 0 } encoded)
            {
                int maxDecoded = (encoded.Length / 4 + 1) * 3;
                byte[] rented = ArrayPool<byte>.Shared.Rent(maxDecoded);
                try
                {
                    if (!Convert.TryFromBase64String(encoded, rented, out int pcmLen))
                    {
                        error.WriteLine("a render reply carried unreadable audio");
                        return 1;
                    }

                    int frameBytes = headerChannels * sizeof(short);
                    if (pcmLen % frameBytes != 0)
                    {
                        error.WriteLine($"a render reply carried unreadable audio ({pcmLen} bytes is not whole samples)");
                        return 1;
                    }

                    try
                    {
                        output.Write(rented, 0, pcmLen);
                        samples += pcmLen / frameBytes;
                        progress?.Invoke(samples);
                    }
                    catch (IOException)
                    {
                        // The reader went away. For a speechd module this IS the
                        // stop, and it is how most utterances a screen reader starts
                        // actually end.
                        return 0;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            if (audio.Final)
            {
                try { output.Flush(); }
                catch (IOException) { return 0; }

                if (samples == 0)
                {
                    error.WriteLine("the render produced no audio");
                    return 1;
                }

                return 0;
            }
        }
    }

    /// <summary>
    /// A stop, mid-stream. Flush what was written and succeed: the audio so far
    /// is real, and the utterance was cancelled rather than lost.
    /// </summary>
    private static int StopHere(Stream output, bool wroteHeader)
    {
        if (wroteHeader)
        {
            try { output.Flush(); } catch (IOException) { /* the peer went first */ }
        }

        return 0;
    }

    /// <summary>
    /// Replace the two 0xFFFFFFFF size fields of a finished, seekable WAV with
    /// the real ones. A file, unlike a pipe, can be fixed up at the end, and a
    /// player that opens an exported file should not have to guess its length.
    /// Returns false (and touches nothing) when the stream is not a WAV this
    /// class wrote.
    /// </summary>
    public static bool PatchSizes(Stream file)
    {
        if (!file.CanSeek || !file.CanWrite || !file.CanRead || file.Length < HeaderBytes) return false;

        Span<byte> header = stackalloc byte[HeaderBytes];
        file.Position = 0;
        file.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[36..40].SequenceEqual("data"u8)) return false;

        long data = file.Length - HeaderBytes;
        if (data > uint.MaxValue - 36) return false;               // beyond what RIFF can say

        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], (uint)(data + 36));
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], (uint)data);
        file.Position = 0;
        file.Write(header);
        file.Flush();
        return true;
    }

    public static void WriteHeader(Stream output, int sampleRate, int channels) =>
        WavWriter.WritePcm16Header(output, sampleRate, channels, uint.MaxValue);
}
