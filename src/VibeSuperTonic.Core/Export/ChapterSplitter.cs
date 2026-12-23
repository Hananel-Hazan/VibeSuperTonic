using System.Globalization;
using System.Text;

namespace VibeSuperTonic.Core.Export;

/// <summary>One chapter slice produced by <see cref="ChapterSplitter"/>.</summary>
public sealed record ExportChapter(int Index, string? Title, string Text);

/// <summary>
/// Deterministic long-text chapter splitter for audio export (review item #100).
///
/// <para>Splits very large inputs (e.g. &gt;2 MB books) on natural chapter
/// boundaries — Markdown headings (<c># </c> / <c>## </c>), horizontal rules
/// (<c>---</c>, <c>***</c>, <c>===</c>), and blank-line paragraph breaks — so
/// export produces clean numbered audio files (<c>book-01.mp3</c>,
/// <c>book-02.mp3</c>, …) without overflowing memory or single-file limits.</para>
/// </summary>
public static class ChapterSplitter
{
    /// <summary>Auto-split threshold (2 MB of UTF-16 chars / ~2 MB ASCII text).</summary>
    public const int DefaultAutoSplitThresholdChars = 2_000_000;

    /// <summary>Target maximum size per output chapter when splitting.</summary>
    public const int DefaultMaxChapterChars = 400_000;

    public static bool ShouldAutoSplit(string text, int thresholdChars = DefaultAutoSplitThresholdChars) =>
        !string.IsNullOrEmpty(text) && text.Length > thresholdChars;

    /// <summary>
    /// Split <paramref name="text"/> deterministically into chapters bounded by
    /// <paramref name="maxChapterChars"/>, preferring Markdown headings,
    /// <c>---</c> horizontal dividers, and blank-line paragraph boundaries.
    /// </summary>
    public static IReadOnlyList<ExportChapter> Split(
        string text,
        int maxChapterChars = DefaultMaxChapterChars,
        bool forceSplitOnHeadings = false)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        if (maxChapterChars < 200) maxChapterChars = 200;

        string normalized = text.ReplaceLineEndings("\n");
        if (!forceSplitOnHeadings && normalized.Length <= maxChapterChars)
        {
            string trimmedWhole = normalized.Trim();
            return [new ExportChapter(1, ExtractLeadingHeading(trimmedWhole), trimmedWhole)];
        }

        // 1. First split on top-level chapter boundaries (# heading or --- divider line).
        var rawSections = SplitOnHeadingsAndDividers(normalized);

        // 2. Pack small sections or split oversized sections on blank-line paragraphs.
        var chapters = new List<ExportChapter>();
        var current = new StringBuilder();
        string? currentTitle = null;

        void FlushCurrent()
        {
            string body = current.ToString().Trim();
            if (body.Length > 0)
                chapters.Add(new ExportChapter(chapters.Count + 1, currentTitle ?? ExtractLeadingHeading(body), body));
            current.Clear();
            currentTitle = null;
        }

        foreach (var (title, body) in rawSections)
        {
            string trimmed = body.Trim();
            if (trimmed.Length == 0) continue;

            // If we have an explicit chapter heading and already accumulated content, start a new chapter.
            if (forceSplitOnHeadings && title is not null && current.Length > 0)
                FlushCurrent();

            if (trimmed.Length <= maxChapterChars)
            {
                if (current.Length > 0 && current.Length + 2 + trimmed.Length > maxChapterChars)
                    FlushCurrent();

                if (current.Length == 0) currentTitle = title;
                else current.Append("\n\n");
                current.Append(trimmed);
            }
            else
            {
                FlushCurrent();
                foreach (string piece in SplitLargeBlock(trimmed, maxChapterChars))
                {
                    chapters.Add(new ExportChapter(
                        chapters.Count + 1,
                        title ?? ExtractLeadingHeading(piece),
                        piece));
                }
            }
        }

        FlushCurrent();
        return chapters;
    }

    /// <summary>
    /// Build the numbered output file path for 1-based <paramref name="chapterIndex"/>
    /// out of <paramref name="totalChapters"/>, e.g. <c>/dir/book.mp3</c> →
    /// <c>/dir/book-01.mp3</c>.
    /// </summary>
    public static string BuildChapterPath(string basePath, int chapterIndex, int totalChapters)
    {
        if (totalChapters <= 1) return basePath;
        string dir = Path.GetDirectoryName(basePath) ?? "";
        string stem = Path.GetFileNameWithoutExtension(basePath);
        string ext = Path.GetExtension(basePath);
        int width = Math.Max(2, totalChapters.ToString(CultureInfo.InvariantCulture).Length);
        string num = chapterIndex.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');
        string file = $"{stem}-{num}{ext}";
        return dir.Length > 0 ? Path.Combine(dir, file) : file;
    }

    private static List<(string? Title, string Body)> SplitOnHeadingsAndDividers(string text)
    {
        var sections = new List<(string? Title, string Body)>();
        var buf = new StringBuilder();
        string? title = null;

        using var sr = new StringReader(text);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            bool isHeading = trimmed.StartsWith("# ", StringComparison.Ordinal)
                             || trimmed.StartsWith("## ", StringComparison.Ordinal);
            bool isDivider = IsDividerLine(trimmed);

            if (isHeading)
            {
                if (buf.Length > 0)
                {
                    sections.Add((title, buf.ToString()));
                    buf.Clear();
                }
                title = trimmed.TrimStart('#').Trim();
                buf.Append(line).Append('\n');
            }
            else if (isDivider)
            {
                if (buf.Length > 0)
                {
                    sections.Add((title, buf.ToString()));
                    buf.Clear();
                    title = null;
                }
            }
            else
            {
                buf.Append(line).Append('\n');
            }
        }

        if (buf.Length > 0)
            sections.Add((title, buf.ToString()));

        return sections;
    }

    private static bool IsDividerLine(string trimmed)
    {
        if (trimmed.Length < 3) return false;
        char c = trimmed[0];
        if (c is not ('-' or '*' or '=')) return false;
        int count = 1;
        for (int i = 1; i < trimmed.Length; i++)
        {
            if (trimmed[i] == c) count++;
            else if (trimmed[i] != ' ') return false;
        }
        return count >= 3;
    }

    private static IEnumerable<string> SplitLargeBlock(string block, int maxChars)
    {
        // Split on blank-line paragraphs first.
        var paragraphs = block.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var current = new StringBuilder();

        foreach (string rawPara in paragraphs)
        {
            string para = rawPara.Trim();
            if (para.Length == 0) continue;

            if (para.Length <= maxChars)
            {
                if (current.Length > 0 && current.Length + 2 + para.Length > maxChars)
                {
                    yield return current.ToString().Trim();
                    current.Clear();
                }
                if (current.Length > 0) current.Append("\n\n");
                current.Append(para);
            }
            else
            {
                if (current.Length > 0)
                {
                    yield return current.ToString().Trim();
                    current.Clear();
                }
                foreach (string chunk in HardSplit(para, maxChars))
                    yield return chunk;
            }
        }

        if (current.Length > 0)
            yield return current.ToString().Trim();
    }

    private static IEnumerable<string> HardSplit(string text, int maxChars)
    {
        int pos = 0;
        while (pos < text.Length)
        {
            int remaining = text.Length - pos;
            if (remaining <= maxChars)
            {
                yield return text[pos..].Trim();
                yield break;
            }

            int end = pos + maxChars;
            int cut = text.LastIndexOf('\n', end - 1, Math.Min(maxChars / 2, end - pos));
            if (cut <= pos)
                cut = text.LastIndexOf(' ', end - 1, Math.Min(maxChars / 2, end - pos));
            if (cut <= pos)
                cut = end;
            if (cut > pos && cut < text.Length && char.IsLowSurrogate(text[cut]) && char.IsHighSurrogate(text[cut - 1]))
                cut--;

            string slice = text[pos..cut].Trim();
            if (slice.Length > 0) yield return slice;
            pos = cut;
            while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
        }
    }

    private static string? ExtractLeadingHeading(string text)
    {
        int nl = text.IndexOf('\n');
        string first = (nl >= 0 ? text[..nl] : text).Trim();
        if (first.StartsWith("# ", StringComparison.Ordinal) || first.StartsWith("## ", StringComparison.Ordinal))
            return first.TrimStart('#').Trim();
        return null;
    }
}
