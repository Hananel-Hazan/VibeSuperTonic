using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// ViewModel helpers for <see cref="ReaderTab"/>: sentence/word indexing, progress
/// formatting, and bounded dropped-file reading.
/// </summary>
public sealed class ReaderViewModel : ViewModelBase
{
    public const long MaxDroppedFileBytes = 2 * 1024 * 1024;

    public static List<int> ComputeSentenceStarts(string text)
    {
        var starts = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) return starts;
        int cursor = 0;
        foreach (string sentence in SentenceChunker.SplitSentences(text, maxLength: 1))
        {
            int start = -1;
            foreach (char ch in sentence)
            {
                if (char.IsWhiteSpace(ch)) continue;
                while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
                if (cursor >= text.Length || text[cursor] != ch) return starts;
                if (start < 0) start = cursor;
                cursor++;
            }
            if (start >= 0) starts.Add(start);
        }
        return starts;
    }

    public static List<int> ComputeWordStarts(string text)
    {
        var starts = new List<int>();
        bool inWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (BoundaryPlanner.IsWordCharAt(text, i))
            {
                if (!inWord) { starts.Add(i); inWord = true; }
            }
            else
            {
                inWord = false;
            }
        }
        return starts;
    }

    public static string FormatProgress(
        string document,
        IReadOnlyList<int> sentenceStarts,
        int offset,
        SpeechState state,
        bool paused,
        double wordsPerMinute = 165.0,
        List<int>? wordStarts = null)
    {
        if (string.IsNullOrWhiteSpace(document) || sentenceStarts.Count == 0)
            return "";

        int clamped = Math.Clamp(offset, 0, document.Length);
        int current = FindSentenceNumber(sentenceStarts, clamped);

        int wordsLeft = wordStarts is not null
            ? CountWordsFromPrecomputed(wordStarts, clamped)
            : CountWords(document.AsSpan(clamped));
        int secondsLeft = wordsLeft == 0
            ? 0
            : Math.Max(1, (int)Math.Round(wordsLeft / (wordsPerMinute / 60.0)));

        string eta = secondsLeft >= 60
            ? $"~{secondsLeft / 60}m {secondsLeft % 60:00}s left"
            : $"~{secondsLeft}s left";

        string suffix = state == SpeechState.Idle
            ? $" ({sentenceStarts.Count} {(sentenceStarts.Count == 1 ? "sentence" : "sentences")})"
            : paused
                ? $" · {eta} · paused"
                : $" · {eta}";

        return $"Sentence {current}/{sentenceStarts.Count}{suffix}";
    }

    public static string Summarize(string text)
    {
        string one = text.ReplaceLineEndings(" ").Trim();
        if (one.Length <= 90) return one;
        int cut = 90;
        if (char.IsHighSurrogate(one[cut - 1]) && char.IsLowSurrogate(one[cut]))
            cut--;
        return one[..cut] + "…";
    }

    public static async Task<string?> ReadBoundedTextAsync(Stream stream, long maxBytes = MaxDroppedFileBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[65536];
        long total = 0;

        while (true)
        {
            int n = await stream.ReadAsync(buffer, 0, buffer.Length);
            if (n == 0) break;
            total += n;
            if (total > maxBytes) return null;
            ms.Write(buffer, 0, n);
        }

        ms.Position = 0;
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync();
    }

    private static int FindSentenceNumber(IReadOnlyList<int> starts, int offset)
    {
        int lo = 0, hi = starts.Count - 1, ans = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (starts[mid] <= offset) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return ans + 1;
    }

    private static int CountWordsFromPrecomputed(List<int> wordStarts, int offset)
    {
        int idx = wordStarts.BinarySearch(offset);
        if (idx < 0) idx = ~idx;
        return wordStarts.Count - idx;
    }

    private static int CountWords(ReadOnlySpan<char> span)
    {
        string text = span.ToString();
        int count = 0;
        bool inWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (BoundaryPlanner.IsWordCharAt(text, i))
            {
                if (!inWord) { count++; inWord = true; }
            }
            else
            {
                inWord = false;
            }
        }
        return count;
    }
}
