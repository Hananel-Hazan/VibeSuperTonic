using System.Collections;

namespace VibeSuperTonic.Ui;

internal static class ReaderHistory
{
    public static void Push(
        IList<string> texts,
        IList? displayItems,
        string text,
        Func<string, string> summarize,
        int limit = 20)
    {
        if (string.IsNullOrEmpty(text)) return;

        int idx = texts.IndexOf(text);
        if (idx == 0) return;

        if (idx > 0)
        {
            texts.RemoveAt(idx);
            displayItems?.RemoveAt(idx);
        }

        texts.Insert(0, text);
        displayItems?.Insert(0, summarize(text));

        while (texts.Count > limit)
        {
            int last = texts.Count - 1;
            texts.RemoveAt(last);
            displayItems?.RemoveAt(last);
        }
    }
}
