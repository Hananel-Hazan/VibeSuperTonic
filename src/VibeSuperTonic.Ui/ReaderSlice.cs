namespace VibeSuperTonic.Ui;

internal static class ReaderSlice
{
    public const int WindowChars = 12_000;
    public const int ResliceMargin = 3_000;

    public static bool NeedsReslice(
        int sliceStart,
        int offset,
        int docLength,
        int windowChars = WindowChars,
        int margin = ResliceMargin)
    {
        if (docLength <= 0) return false;
        if (sliceStart < 0) return true;
        if (sliceStart > 0 && offset < sliceStart + margin) return true;
        if (sliceStart + windowChars < docLength && offset > sliceStart + windowChars - margin) return true;
        return false;
    }

    public static (int Start, int Length) ComputeSlice(
        string document,
        int offset,
        int windowChars = WindowChars)
    {
        ArgumentNullException.ThrowIfNull(document);
        var (start, length) = ComputeSlice(offset, document.Length, windowChars);
        if (length == 0 || (start == 0 && length == document.Length))
            return (start, length);

        if (start > 0 && start < document.Length
            && char.IsLowSurrogate(document[start])
            && char.IsHighSurrogate(document[start - 1]))
        {
            start--;
        }

        length = Math.Min(windowChars, document.Length - start);
        int end = start + length;
        if (end > start && end < document.Length
            && char.IsHighSurrogate(document[end - 1])
            && char.IsLowSurrogate(document[end]))
        {
            length--;
        }

        return (start, length);
    }

    public static (int Start, int Length) ComputeSlice(
        int offset,
        int docLength,
        int windowChars = WindowChars)
    {
        if (docLength <= windowChars) return (0, Math.Max(0, docLength));
        int start = Math.Clamp(offset - windowChars / 2, 0, docLength - windowChars);
        return (start, windowChars);
    }
}
