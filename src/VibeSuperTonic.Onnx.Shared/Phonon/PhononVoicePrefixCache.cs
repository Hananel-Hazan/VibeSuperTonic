using VibeSuperTonic.Core.Synthesis.Phonon;

namespace VibeSuperTonic.Onnx.Shared.Phonon;

/// <summary>
/// Cached 125-frame voice-prompt KV prefix for one Phonon voice and one loaded LM model.
///
/// <para>Because Phonon's transformer is strictly causal with RoPE positions <c>0..124</c>
/// for the voice prompt, the voice's KV tensors in layers <c>0..5</c> (~3.07 MiB total)
/// are invariant across utterances using that voice and can be replayed as
/// <c>past_key_values</c> with empty <c>audio_prompt_latents [1, 0, 512]</c> and
/// <c>position_ids</c> starting at <c>125</c>, cutting first-block prefill latency nearly in half.</para>
/// </summary>
public sealed record PhononVoicePrefixEntry(
    string VoiceKey,
    long FileLength,
    long FileLastWriteTicks,
    string ModelFingerprint,
    int VoiceFrames,
    int VoiceDim,
    int NumLayers,
    int NumHeads,
    int HeadDim,
    float[][] KvTensors)
{
    /// <summary>
    /// Verify that this cached prefix matches the active model shape and voice prompt length.
    /// Any mismatch triggers a clean automatic fallback to full prefill.
    /// </summary>
    public bool Matches(
        long fileLength,
        long fileLastWriteTicks,
        string modelFingerprint,
        int expectedVoiceFrames,
        int expectedVoiceDim,
        int expectedNumLayers,
        int expectedNumHeads,
        int expectedHeadDim)
    {
        if (FileLength != fileLength
            || FileLastWriteTicks != fileLastWriteTicks
            || !string.Equals(ModelFingerprint, modelFingerprint, StringComparison.Ordinal)
            || VoiceFrames != expectedVoiceFrames
            || VoiceDim != expectedVoiceDim
            || NumLayers != expectedNumLayers
            || NumHeads != expectedNumHeads
            || HeadDim != expectedHeadDim
            || VoiceFrames <= 0)
        {
            return false;
        }

        int expectedTensors = expectedNumLayers * 2;
        if (KvTensors is null || KvTensors.Length != expectedTensors)
            return false;

        int expectedElements = checked(expectedNumHeads * expectedVoiceFrames * expectedHeadDim);
        for (int i = 0; i < expectedTensors; i++)
        {
            if (KvTensors[i] is null || KvTensors[i].Length != expectedElements)
                return false;
        }

        return true;
    }
}

/// <summary>
/// Bounded thread-safe LRU cache of <see cref="PhononVoicePrefixEntry"/> records
/// (~3.07 MiB per cached voice; default cap 8 voices &lt;= 25 MiB).
/// </summary>
public sealed class PhononVoicePrefixCache
{
    public const int DefaultMaxEntries = 8;

    private readonly int _maxEntries;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<PhononVoicePrefixEntry>> _byKey =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<PhononVoicePrefixEntry> _lru = new();

    private int _hits;
    private int _fallbacks;

    public int Count
    {
        get { lock (_gate) return _byKey.Count; }
    }

    public int Hits => Volatile.Read(ref _hits);
    public int Fallbacks => Volatile.Read(ref _fallbacks);

    public PhononVoicePrefixCache(int maxEntries = DefaultMaxEntries)
    {
        _maxEntries = Math.Max(1, maxEntries);
    }

    /// <summary>
    /// Try to fetch a validated voice KV prefix. Returns <c>false</c> (and records a fallback
    /// if a stale/mismatched entry was evicted) whenever the entry is absent or fails shape/file validation.
    /// </summary>
    public bool TryGetValid(
        string voiceKey,
        long fileLength,
        long fileLastWriteTicks,
        string modelFingerprint,
        int expectedVoiceFrames,
        int expectedVoiceDim,
        int expectedNumLayers,
        int expectedNumHeads,
        int expectedHeadDim,
        out PhononVoicePrefixEntry? entry)
    {
        lock (_gate)
        {
            if (!_byKey.TryGetValue(voiceKey, out var node))
            {
                entry = null;
                return false;
            }

            if (!node.Value.Matches(
                    fileLength,
                    fileLastWriteTicks,
                    modelFingerprint,
                    expectedVoiceFrames,
                    expectedVoiceDim,
                    expectedNumLayers,
                    expectedNumHeads,
                    expectedHeadDim))
            {
                _lru.Remove(node);
                _byKey.Remove(voiceKey);
                Interlocked.Increment(ref _fallbacks);
                entry = null;
                return false;
            }

            _lru.Remove(node);
            _lru.AddFirst(node);
            Interlocked.Increment(ref _hits);
            entry = node.Value;
            return true;
        }
    }

    /// <summary>Store or refresh a cached voice KV prefix, evicting the least-recently-used entry past capacity.</summary>
    public void Put(PhononVoicePrefixEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            if (_byKey.TryGetValue(entry.VoiceKey, out var existing))
            {
                existing.Value = entry;
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }

            var node = _lru.AddFirst(entry);
            _byKey[entry.VoiceKey] = node;

            while (_byKey.Count > _maxEntries && _lru.Last is { } oldest)
            {
                _lru.RemoveLast();
                _byKey.Remove(oldest.Value.VoiceKey);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _byKey.Clear();
            _lru.Clear();
        }
    }
}
