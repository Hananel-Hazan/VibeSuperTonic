using System.Globalization;
using Avalonia.Input;
using VibeSuperTonic.Core.Audio;

namespace VibeSuperTonic.Ui;

internal static class ReaderNavigation
{
    public static int ClampSeekOffset(int offset, int docLength) =>
        docLength <= 0 ? 0 : Math.Clamp(offset, 0, docLength - 1);

    public static int ClampSeekOffset(string text, int offset)
    {
        if (text.Length == 0) return 0;
        return SnapOffLowSurrogate(text, ClampSeekOffset(offset, text.Length));
    }

    public static int SnapOffLowSurrogate(string text, int pos)
    {
        if (pos > 0 && pos < text.Length
            && char.IsLowSurrogate(text[pos])
            && char.IsHighSurrogate(text[pos - 1]))
        {
            return pos - 1;
        }
        return pos;
    }

    /// <summary>
    /// Determine whether <paramref name="text"/> is primarily right-to-left using
    /// the UAX #9 first-strong-character rule (Hebrew, Arabic, Syriac, Thaana, NKo),
    /// ignoring non-spacing combining marks and format characters such as BOM (<c>U+FEFF</c>).
    /// </summary>
    public static bool IsRtlDocument(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)
                continue;
            if (IsStrongRtl(c)) return true;
            if (IsStrongLtr(c)) return false;
        }
        return false;
    }

    private static bool IsStrongRtl(char c) =>
        c is (>= '\u0590' and <= '\u05FF')      // Hebrew
          or (>= '\u0600' and <= '\u06FF')      // Arabic
          or (>= '\u0700' and <= '\u074F')      // Syriac
          or (>= '\u0750' and <= '\u077F')      // Arabic Supplement
          or (>= '\u0780' and <= '\u07BF')      // Thaana
          or (>= '\u07C0' and <= '\u07FF')      // NKo
          or (>= '\u08A0' and <= '\u08FF')      // Arabic Extended-A
          or (>= '\uFB1D' and <= '\uFB4F')      // Hebrew Presentation Forms
          or (>= '\uFB50' and <= '\uFDFF')      // Arabic Presentation Forms-A
          or (>= '\uFE70' and <= '\uFEFE');     // Arabic Presentation Forms-B (excluding U+FEFF BOM)

    private static bool IsStrongLtr(char c) =>
        char.IsLetter(c) && !IsStrongRtl(c);

    public static int NextOffset(string text, int current, Key key, KeyModifiers modifiers, bool rtl = false)
    {
        if (text.Length == 0) return 0;
        current = Math.Clamp(current, 0, text.Length);
        bool ctrl = modifiers.HasFlag(KeyModifiers.Control);

        Key logicalKey = rtl
            ? key switch
            {
                Key.Left => Key.Right,
                Key.Right => Key.Left,
                _ => key,
            }
            : key;

        return logicalKey switch
        {
            Key.Left => ctrl ? PreviousWordStart(text, current) : StepLeft(text, current),
            Key.Right => ctrl ? NextWordStart(text, current) : StepRight(text, current),
            Key.Home => ctrl ? 0 : LineStart(text, current),
            Key.End => ctrl ? text.Length : LineEnd(text, current),
            Key.Up => MoveVertical(text, current, -1),
            Key.Down => MoveVertical(text, current, 1),
            _ => current,
        };
    }

    private static int StepLeft(string text, int current)
    {
        if (current <= 0) return 0;
        return SnapOffLowSurrogate(text, current - 1);
    }

    private static int StepRight(string text, int current)
    {
        if (current >= text.Length) return text.Length;
        if (current + 1 < text.Length
            && char.IsHighSurrogate(text[current])
            && char.IsLowSurrogate(text[current + 1]))
        {
            return current + 2;
        }
        return current + 1;
    }

    public static int PreviousWordStart(string text, int pos)
    {
        pos = Math.Clamp(pos, 0, text.Length);
        while (pos > 0 && !BoundaryPlanner.IsWordCharAt(text, pos - 1)) pos--;
        while (pos > 0 && BoundaryPlanner.IsWordCharAt(text, pos - 1)) pos--;
        return pos;
    }

    public static int NextWordStart(string text, int pos)
    {
        pos = Math.Clamp(pos, 0, text.Length);
        while (pos < text.Length && BoundaryPlanner.IsWordCharAt(text, pos)) pos++;
        while (pos < text.Length && !BoundaryPlanner.IsWordCharAt(text, pos)) pos++;
        return pos;
    }

    public static int LineStart(string text, int pos)
    {
        pos = Math.Clamp(pos, 0, text.Length);
        while (pos > 0 && text[pos - 1] != '\n') pos--;
        return pos;
    }

    public static int LineEnd(string text, int pos)
    {
        pos = Math.Clamp(pos, 0, text.Length);
        while (pos < text.Length && text[pos] is not ('\r' or '\n')) pos++;
        return pos;
    }

    private static int MoveVertical(string text, int pos, int delta)
    {
        int curStart = LineStart(text, pos);
        int col = pos - curStart;

        if (delta < 0)
        {
            if (curStart == 0) return 0;
            int prevEnd = curStart - 1;
            if (prevEnd > 0 && text[prevEnd - 1] == '\r') prevEnd--;
            int prevStart = LineStart(text, prevEnd);
            return SnapOffLowSurrogate(text, Math.Min(prevStart + col, prevEnd));
        }

        int curEnd = LineEnd(text, pos);
        int nextStart = curEnd;
        if (nextStart < text.Length && text[nextStart] == '\r') nextStart++;
        if (nextStart < text.Length && text[nextStart] == '\n') nextStart++;
        else return curEnd;

        int nextEnd = LineEnd(text, nextStart);
        return SnapOffLowSurrogate(text, Math.Min(nextStart + col, nextEnd));
    }
}
