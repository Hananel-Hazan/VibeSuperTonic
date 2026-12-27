namespace VibeSuperTonic.Core.Synthesis.Phonon;

/// <summary>
/// Pure-C# sampling, deterministic flow-noise generation, and EOS stopping tracker
/// for Phonon 31M.
///
/// <para>Phonon's continuous LSD flow head takes Gaussian noise of variance
/// <c>temperature</c> (<c>std = sqrt(temperature)</c>, shape <c>[1, block_size, 32]</c>):
/// at <c>Temperature &lt;= 0</c>, noise is exact zeros (deterministic greedy flow decode);
/// at <c>Temperature &gt; 0</c>, seeded Box-Muller Gaussian samples drive stochastic
/// naturalness.</para>
/// </summary>
public static class PhononSampler
{
    /// <summary>
    /// Fill <paramref name="destination"/> with flow-matching noise for one block.
    /// Zero-fills deterministically when <paramref name="temperature"/> &lt;= 0 (or non-finite).
    /// When <paramref name="temperature"/> &gt; 0, draws Gaussian samples scaled by
    /// <c>sqrt(temperature)</c> from <paramref name="rng"/>.
    /// </summary>
    public static void FillFlowNoise(Span<float> destination, float temperature, Random? rng)
    {
        if (destination.IsEmpty)
            return;

        if (!float.IsFinite(temperature) || temperature <= 0f)
        {
            destination.Clear();
            return;
        }

        Random source = rng ?? Random.Shared;
        double scale = Math.Sqrt(temperature);

        int i = 0;
        while (i < destination.Length)
        {
            // Box-Muller transform avoiding log(0).
            double u1 = 1.0 - source.NextDouble();
            double u2 = source.NextDouble();
            double mag = Math.Sqrt(-2.0 * Math.Log(u1)) * scale;
            double angle = 2.0 * Math.PI * u2;

            destination[i++] = (float)(mag * Math.Cos(angle));
            if (i < destination.Length)
                destination[i++] = (float)(mag * Math.Sin(angle));
        }
    }

    /// <summary>
    /// Create a seeded <see cref="Random"/> when <paramref name="seed"/> is provided,
    /// or return <see cref="Random.Shared"/> for unseeded sampling.
    /// </summary>
    public static Random CreateRng(int? seed) =>
        seed is { } s ? new Random(s) : Random.Shared;

    /// <summary>
    /// Greedy argmax at <paramref name="temperature"/> &lt;= 0 or seeded Top-K softmax
    /// sampling at <paramref name="temperature"/> &gt; 0 over a discrete logit vector.
    /// Provided as a reusable pure-C# sampler utility alongside continuous flow noise.
    /// </summary>
    public static int SampleTopK(ReadOnlySpan<float> logits, float temperature, int topK, Random? rng = null)
    {
        if (logits.IsEmpty)
            throw new ArgumentException("Logits cannot be empty.", nameof(logits));

        if (!float.IsFinite(temperature) || temperature <= 0f)
            return ArgMax(logits);

        int k = topK > 0 ? Math.Min(topK, logits.Length) : logits.Length;
        float[] values = logits.ToArray();
        var indices = new int[values.Length];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = i;

        // Partial selection of top-K highest logits (deterministic tie-break by lower index).
        Array.Sort(indices, (a, b) =>
        {
            int cmp = values[b].CompareTo(values[a]);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        float maxLogit = values[indices[0]];
        double invTemp = 1.0 / temperature;
        var probs = new double[k];
        double sum = 0.0;
        for (int i = 0; i < k; i++)
        {
            float v = values[indices[i]];
            double p = float.IsFinite(v) ? Math.Exp((v - maxLogit) * invTemp) : 0.0;
            probs[i] = p;
            sum += p;
        }

        if (!(sum > 0.0) || !double.IsFinite(sum))
            return indices[0];

        double draw = (rng ?? Random.Shared).NextDouble() * sum;
        double acc = 0.0;
        for (int i = 0; i < k; i++)
        {
            acc += probs[i];
            if (draw <= acc)
                return indices[i];
        }

        return indices[k - 1];
    }

    private static int ArgMax(ReadOnlySpan<float> values)
    {
        int best = 0;
        float bestVal = values[0];
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] > bestVal)
            {
                bestVal = values[i];
                best = i;
            }
        }
        return best;
    }
}

/// <summary>
/// Pure-C# end-of-speech and frame-budget tracker matching Phonon's exact stopping rule:
/// the first frame at or after <see cref="MinFramesBeforeEos"/> whose logit strictly exceeds
/// <see cref="EosThreshold"/> sets <c>stopFrame = frame + FramesAfterEos + 1</c>, capped by
/// <see cref="MaxFrames"/>.
/// </summary>
public sealed class PhononEosTracker
{
    public float EosThreshold { get; }
    public int FramesAfterEos { get; }
    public int MinFramesBeforeEos { get; }
    public int MaxFrames { get; }

    /// <summary>Zero-based frame index where EOS first crossed <see cref="EosThreshold"/>, or null.</summary>
    public int? FirstEosFrame { get; private set; }

    /// <summary>Total frames to retain once EOS fired (including tail frames), or null before EOS.</summary>
    public int? StopFrame { get; private set; }

    /// <summary>Total frames generated across completed blocks so far.</summary>
    public int GeneratedFrames { get; private set; }

    /// <summary>Current effective upper bound on generated frames (<c>min(StopFrame ?? MaxFrames, MaxFrames)</c>).</summary>
    public int TargetFrames => StopFrame is { } s ? Math.Min(s, MaxFrames) : MaxFrames;

    /// <summary>True once enough frames have been generated to satisfy EOS + tail or <see cref="MaxFrames"/>.</summary>
    public bool IsComplete => GeneratedFrames >= TargetFrames;

    /// <summary>Final valid frame count clamped to <see cref="TargetFrames"/>.</summary>
    public int FinalFrameCount => Math.Min(GeneratedFrames, TargetFrames);

    public PhononEosTracker(
        float eosThreshold = PhononConstants.DefaultEosThreshold,
        int framesAfterEos = PhononConstants.FramesAfterEosDefault,
        int maxFrames = PhononConstants.DefaultMaxFrames,
        int minFramesBeforeEos = 0)
    {
        if (!float.IsFinite(eosThreshold))
            throw new ArgumentOutOfRangeException(nameof(eosThreshold), eosThreshold, "EosThreshold must be finite.");
        if (framesAfterEos < 0)
            throw new ArgumentOutOfRangeException(nameof(framesAfterEos), framesAfterEos, "FramesAfterEos must be >= 0.");
        if (maxFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(maxFrames), maxFrames, "MaxFrames must be >= 1.");
        if (minFramesBeforeEos < 0)
            throw new ArgumentOutOfRangeException(nameof(minFramesBeforeEos), minFramesBeforeEos, "MinFramesBeforeEos must be >= 0.");

        EosThreshold = eosThreshold;
        FramesAfterEos = framesAfterEos;
        MaxFrames = maxFrames;
        MinFramesBeforeEos = minFramesBeforeEos;
    }

    /// <summary>
    /// Record one generated block's <paramref name="eosLogits"/> (typically 8 frames) and return
    /// the number of valid frames in this block to emit (<c>0..eosLogits.Length</c>) together with
    /// whether this block terminates generation.
    /// </summary>
    public (int ValidFramesInBlock, bool IsFinalBlock) ObserveBlock(ReadOnlySpan<float> eosLogits)
    {
        int blockStart = GeneratedFrames;
        int blockLen = eosLogits.Length;

        if (StopFrame is null)
        {
            for (int i = 0; i < blockLen; i++)
            {
                int frameIdx = blockStart + i;
                if (frameIdx >= MinFramesBeforeEos && eosLogits[i] > EosThreshold)
                {
                    FirstEosFrame = frameIdx;
                    StopFrame = frameIdx + FramesAfterEos + 1;
                    break;
                }
            }
        }

        GeneratedFrames = blockStart + blockLen;
        int target = TargetFrames;
        int validEnd = Math.Min(GeneratedFrames, target);
        int validInBlock = Math.Max(0, validEnd - blockStart);
        bool isFinal = GeneratedFrames >= target;
        return (validInBlock, isFinal);
    }
}
