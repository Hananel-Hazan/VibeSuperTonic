using VibeSuperTonic.Core.Audio;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Phase 2 Milestone 2 verification &amp; LOH-allocation guardrail tests for
/// <see cref="StreamingChunkPostProcessor"/>'s pooled <c>PcmRingBuffer</c>.
/// </summary>
public sealed class RingBufferPostProcessorTests
{
    private static short[] MakeTone(int sampleRate, double seconds, double hz = 180.0)
    {
        int n = (int)(sampleRate * seconds);
        var buf = new short[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / sampleRate;
            buf[i] = (short)(Math.Sin(2.0 * Math.PI * hz * t) * 12000.0);
        }
        return buf;
    }

    [Fact]
    public void StreamingChunkPostProcessor_matches_reference_resampled_and_trimmed_output_bit_for_bit()
    {
        const int srcRate = 24000;
        const int dstRate = 44100;
        short[] tone = MakeTone(srcRate, 2.0, hz: 210.0);

        // 1. Resample + gain parity against batch ChunkPostProcessor across irregular block splits
        //    that exercise ring-buffer wraparound.
        short[] expectedResampled = ChunkPostProcessor.Process(
            tone, srcRate, dstRate,
            stretchFactor: 1.0, pitchSemitones: 0.0, gain: 0.85f,
            keepLeadMs: -1, keepTrailMs: -1);

        using var proc = new StreamingChunkPostProcessor(
            srcRate, dstRate,
            stretchFactor: 1.0, pitchSemitones: 0.0, gain: 0.85f,
            keepLeadMs: -1, keepTrailMs: -1);

        int[] pattern = [17, 509, 2048, 3, 4096, 777, 15360];
        var actual = new List<short>(expectedResampled.Length);
        int off = 0, p = 0;
        while (off < tone.Length)
        {
            int take = Math.Min(pattern[p++ % pattern.Length], tone.Length - off);
            actual.AddRange(proc.ProcessBlock(tone.AsSpan(off, take)));
            off += take;
        }
        actual.AddRange(proc.Flush());

        Assert.Equal(expectedResampled, actual.ToArray());
        Assert.Equal(tone.Length, proc.TotalInputSamples);
        Assert.Equal(expectedResampled.Length, proc.TotalOutputSamples);

        // 2. Stretch + pitch + resample + lead/trail trim parity across different block partitions
        //    (verifies ring-buffer wraparound preserves exact Sonic + Catmull-Rom state).
        int s300 = 300 * srcRate / 1000;
        int s400 = 400 * srcRate / 1000;
        short[] speech = MakeTone(srcRate, 0.8, hz: 165.0);
        var utterance = new short[s300 + speech.Length + s400 + speech.Length + s300];
        Array.Copy(speech, 0, utterance, s300, speech.Length);
        Array.Copy(speech, 0, utterance, s300 + speech.Length + s400, speech.Length);

        short[] RunPartition(int blockSize)
        {
            using var s = new StreamingChunkPostProcessor(
                srcRate, dstRate,
                stretchFactor: 1.25, pitchSemitones: 1.5, gain: 0.9f,
                keepLeadMs: 25, keepTrailMs: 120);
            var outPcm = new List<short>();
            for (int i = 0; i < utterance.Length; i += blockSize)
            {
                int take = Math.Min(blockSize, utterance.Length - i);
                outPcm.AddRange(s.ProcessBlock(utterance.AsSpan(i, take)));
            }
            outPcm.AddRange(s.Flush());
            Assert.Equal((300 - 25) * srcRate / 1000, s.TrimmedLeadSamples);
            return outPcm.ToArray();
        }

        short[] by15360 = RunPartition(15360);
        short[] by1023 = RunPartition(1023);
        Assert.NotEmpty(by15360);
        Assert.Equal(by15360, by1023);
    }

    [Fact]
    public void StreamingChunkPostProcessor_five_minute_stream_has_zero_LOH_allocations_and_clean_Reset_Dispose()
    {
        const int srcRate = 24000;
        const int dstRate = 44100;
        const int blockSamples = 15360; // 640 ms Phonon block
        const int totalSamples = 300 * srcRate; // 5 minutes (7,200,000 samples)
        const int lohThresholdBytes = 85_000;

        // Reusable non-quiet block (speech-like waveform so lead/trail buffers stay active).
        short[] block = MakeTone(srcRate, (double)blockSamples / srcRate, hz: 190.0);

        // Warmup run to settle JIT and ArrayPool buckets before measuring.
        using (var warm = new StreamingChunkPostProcessor(
            srcRate, dstRate, stretchFactor: 1.25, pitchSemitones: 1.5, gain: 0.95f,
            keepLeadMs: 25, keepTrailMs: 150))
        {
            for (int i = 0; i < 4; i++) _ = warm.ProcessBlock(block);
            _ = warm.Flush();
        }

        using var proc = new StreamingChunkPostProcessor(
            srcRate, dstRate, stretchFactor: 1.25, pitchSemitones: 1.5, gain: 0.95f,
            keepLeadMs: 25, keepTrailMs: 150);

        // Prime past Sonic's MinGripSamples and one-time internal work-buffer setup
        // before measuring steady-state 5-minute ring-buffer allocation overhead.
        long emittedSamples = 0;
        const int warmupBlocks = 2;
        for (int w = 0; w < warmupBlocks; w++)
        {
            short[] wb = proc.ProcessBlock(block);
            emittedSamples += wb.Length;
        }

        long outputArrayBytes = 0;
        int maxBlockBytes = 0;

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int remaining = totalSamples;
        while (remaining > 0)
        {
            int take = Math.Min(blockSamples, remaining);
            short[] outBlock = proc.ProcessBlock(block.AsSpan(0, take));
            if (outBlock.Length > 0)
            {
                int pcmBytes = outBlock.Length * sizeof(short);
                if (pcmBytes > maxBlockBytes) maxBlockBytes = pcmBytes;
                outputArrayBytes += 24L + ((pcmBytes + 7L) & ~7L);
                emittedSamples += outBlock.Length;
            }
            remaining -= take;
        }
        short[] tail = proc.Flush();
        if (tail.Length > 0)
        {
            int pcmBytes = tail.Length * sizeof(short);
            if (pcmBytes > maxBlockBytes) maxBlockBytes = pcmBytes;
            outputArrayBytes += 24L + ((pcmBytes + 7L) & ~7L);
            emittedSamples += tail.Length;
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        long nonOutputOverhead = (allocAfter - allocBefore) - outputArrayBytes;
        Assert.Equal((long)warmupBlocks * blockSamples + totalSamples, proc.TotalInputSamples);
        Assert.Equal(emittedSamples, proc.TotalOutputSamples);
        Assert.True(
            maxBlockBytes < lohThresholdBytes,
            $"Output block size {maxBlockBytes} bytes hit LOH threshold {lohThresholdBytes}.");
        Assert.True(
            nonOutputOverhead < lohThresholdBytes,
            $"5-minute stream incurred {nonOutputOverhead} bytes of non-output overhead (budget < {lohThresholdBytes} bytes / zero LOH).");

        // Reset returns pooled buffers and allows bit-exact reuse.
        proc.Reset();
        Assert.Equal(0, proc.TotalInputSamples);
        Assert.Equal(0, proc.TotalOutputSamples);
        Assert.Equal(0, proc.TrimmedLeadSamples);

        var runA = new List<short>();
        runA.AddRange(proc.ProcessBlock(block));
        runA.AddRange(proc.ProcessBlock(block));
        runA.AddRange(proc.Flush());

        proc.Reset();
        var runB = new List<short>();
        runB.AddRange(proc.ProcessBlock(block));
        runB.AddRange(proc.ProcessBlock(block));
        runB.AddRange(proc.Flush());

        Assert.NotEmpty(runA);
        Assert.Equal(runA, runB);

        // Dispose releases pooled buffers cleanly even mid-stream and guards further use.
        proc.Reset();
        _ = proc.ProcessBlock(block.AsSpan(0, 4096));
        proc.Dispose();
        Assert.Empty(proc.Flush());
        Assert.Throws<ObjectDisposedException>(() => proc.ProcessBlock(block.AsSpan(0, 128)));
        Assert.Throws<ObjectDisposedException>(() => proc.Reset());
    }
}
