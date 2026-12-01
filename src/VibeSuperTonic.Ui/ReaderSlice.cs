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
        int offset,
        int docLength,
        int windowChars = WindowChars)
    {
        if (docLength <= windowChars) return (0, Math.Max(0, docLength));
        int start = Math.Clamp(offset - windowChars / 2, 0, docLength - windowChars);
        return (start, windowChars);
    }
}
