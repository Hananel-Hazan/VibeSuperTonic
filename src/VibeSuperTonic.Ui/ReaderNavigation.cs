using Avalonia.Input;
using VibeSuperTonic.Core.Audio;

namespace VibeSuperTonic.Ui;

internal static class ReaderNavigation
{
    public static int ClampSeekOffset(int offset, int docLength) =>
        docLength <= 0 ? 0 : Math.Clamp(offset, 0, docLength - 1);

    public static int NextOffset(string text, int current, Key key, KeyModifiers modifiers)
    {
        if (text.Length == 0) return 0;
        current = Math.Clamp(current, 0, text.Length);
        bool ctrl = modifiers.HasFlag(KeyModifiers.Control);

        return key switch
        {
            Key.Left => ctrl ? PreviousWordStart(text, current) : Math.Max(0, current - 1),
            Key.Right => ctrl ? NextWordStart(text, current) : Math.Min(text.Length, current + 1),
            Key.Home => ctrl ? 0 : LineStart(text, current),
            Key.End => ctrl ? text.Length : LineEnd(text, current),
            Key.Up => MoveVertical(text, current, -1),
            Key.Down => MoveVertical(text, current, 1),
            _ => current,
        };
    }

    public static int PreviousWordStart(string text, int pos)
    {
        pos = Math.Clamp(pos, 0, text.Length);
        while (pos > 0 && !BoundaryPlanner.IsWordChar(text[pos - 1])) pos--;
        while (pos > 0 && BoundaryPlanner.IsWordChar(text[pos - 1])) pos--;
        return pos;
    }

    public static int NextWordStart(string text, int pos)
    {
        pos = Math.Clamp(pos, 0, text.Length);
        while (pos < text.Length && BoundaryPlanner.IsWordChar(text[pos])) pos++;
        while (pos < text.Length && !BoundaryPlanner.IsWordChar(text[pos])) pos++;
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
            return Math.Min(prevStart + col, prevEnd);
        }

        int curEnd = LineEnd(text, pos);
        int nextStart = curEnd;
        if (nextStart < text.Length && text[nextStart] == '\r') nextStart++;
        if (nextStart < text.Length && text[nextStart] == '\n') nextStart++;
        else return curEnd;

        int nextEnd = LineEnd(text, nextStart);
        return Math.Min(nextStart + col, nextEnd);
    }
}
