using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform.Storage;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Reader;

/// <summary>
/// Pure visual-line navigation, selection-range calculation, state formatting, and
/// bounded file-drop reading helpers for <see cref="ReaderTab"/>.
/// </summary>
internal static class ReaderTextLayoutHelper
{
    public static string FormatStateLabel(SpeechState state, bool paused) => state switch
    {
        SpeechState.Idle => "idle",
        SpeechState.Preparing when paused => "paused",
        SpeechState.Speaking when paused => "paused",
        SpeechState.Preparing => "preparing…",
        SpeechState.Speaking => "speaking",
        SpeechState.Stopping => "stopping…",
        _ => state.ToString().ToLowerInvariant(),
    };

    public static (int Start, int End) ComputeSliceSelection(string sliceText, int localOffset, int clampedLen)
    {
        int sliceLength = sliceText.Length;
        int start = Math.Clamp(localOffset, 0, sliceLength);
        if (start > 0 && start < sliceLength
            && char.IsLowSurrogate(sliceText[start])
            && char.IsHighSurrogate(sliceText[start - 1]))
        {
            start--;
        }
        int minWidth = (start + 1 < sliceLength
            && char.IsHighSurrogate(sliceText[start])
            && char.IsLowSurrogate(sliceText[start + 1])) ? 2 : 1;
        return (start, Math.Clamp(start + Math.Max(clampedLen, minWidth), 0, sliceLength));
    }

    public static (int Start, int End) ComputeCaretSelection(
        string sliceText,
        int caretAnchor,
        int caretActive,
        int sliceStart)
    {
        int sliceLen = sliceText.Length;
        int localAnchor = Math.Clamp(caretAnchor - sliceStart, 0, sliceLen);
        int localActive = Math.Clamp(caretActive - sliceStart, 0, sliceLen);

        if (caretAnchor == caretActive)
        {
            int start = ReaderNavigation.SnapOffLowSurrogate(sliceText, Math.Clamp(localActive, 0, Math.Max(0, sliceLen - 1)));
            int width = (start + 1 < sliceLen
                && char.IsHighSurrogate(sliceText[start])
                && char.IsLowSurrogate(sliceText[start + 1])) ? 2 : 1;
            return (start, Math.Min(start + width, sliceLen));
        }

        return (Math.Min(localAnchor, localActive), Math.Max(localAnchor, localActive));
    }

    public static int VisualLineMaxIndex(IReadOnlyList<TextLine> lines, int lineIndex, string sliceText)
    {
        var line = lines[lineIndex];
        int end = line.NewLineLength == 0 && lineIndex + 1 < lines.Count
            ? Math.Max(line.FirstTextSourceIndex, lines[lineIndex + 1].FirstTextSourceIndex - 1)
            : line.FirstTextSourceIndex + Math.Max(0, line.Length - line.NewLineLength);

        if (end > line.FirstTextSourceIndex && end < sliceText.Length
            && char.IsLowSurrogate(sliceText[end])
            && char.IsHighSurrogate(sliceText[end - 1]))
        {
            end--;
        }
        return end;
    }

    public static bool TryVisualLineMove(
        SelectableTextBlock textControl,
        ScrollViewer scroller,
        string document,
        int sliceStart,
        int caretActive,
        Key key,
        out int wholeOffset)
    {
        wholeOffset = caretActive;
        string sliceText = textControl.Text ?? "";
        int sliceLen = sliceText.Length;
        if (sliceLen == 0) return false;

        if (textControl.TextLayout.TextLines.Count == 0)
        {
            double width = scroller.Viewport.Width > 0 ? scroller.Viewport.Width : 800;
            textControl.Measure(new Size(width, double.PositiveInfinity));
        }

        var lines = textControl.TextLayout.TextLines;
        if (lines.Count == 0) return false;

        int local = Math.Clamp(caretActive - sliceStart, 0, sliceLen);
        int lineIndex = textControl.TextLayout.GetLineIndexFromCharacterIndex(local, trailingEdge: false);
        if (lineIndex < 0 || lineIndex >= lines.Count) return false;

        switch (key)
        {
            case Key.Home:
                wholeOffset = sliceStart + lines[lineIndex].FirstTextSourceIndex;
                return true;
            case Key.End:
                wholeOffset = sliceStart + VisualLineMaxIndex(lines, lineIndex, sliceText);
                return true;
            case Key.Up:
                if (lineIndex == 0) { if (sliceStart > 0) return false; wholeOffset = 0; return true; }
                return MoveToLine(lines, lineIndex, lineIndex - 1, local, sliceStart, sliceText, out wholeOffset);
            case Key.Down:
                if (lineIndex == lines.Count - 1) { if (sliceStart + sliceLen < document.Length) return false; wholeOffset = document.Length; return true; }
                return MoveToLine(lines, lineIndex, lineIndex + 1, local, sliceStart, sliceText, out wholeOffset);
            default:
                return false;
        }
    }

    private static bool MoveToLine(
        IReadOnlyList<TextLine> lines,
        int currentLine,
        int targetLine,
        int local,
        int sliceStart,
        string sliceText,
        out int wholeOffset)
    {
        double x = lines[currentLine].GetDistanceFromCharacterHit(new CharacterHit(local));
        var hit = lines[targetLine].GetCharacterHitFromDistance(x);
        int targetLocal = Math.Clamp(
            hit.FirstCharacterIndex + hit.TrailingLength,
            lines[targetLine].FirstTextSourceIndex,
            VisualLineMaxIndex(lines, targetLine, sliceText));
        targetLocal = ReaderNavigation.SnapOffLowSurrogate(sliceText, targetLocal);
        wholeOffset = sliceStart + targetLocal;
        return true;
    }

    public static async Task<(string? Text, string? Error)> ReadDroppedFileAsync(
        IStorageFile file,
        Func<bool> isStillCurrent)
    {
        if (file.TryGetLocalPath() is { } localPath)
        {
            string? grantErr = await SnapDocumentGrant.EnsureAccessibleAsync(localPath, write: false);
            if (!isStillCurrent()) return (null, null);
            if (grantErr is not null) return (null, grantErr);
        }

        await using var stream = await file.OpenReadAsync();
        if (!isStillCurrent()) return (null, null);
        if (stream.CanSeek && stream.Length > ReaderViewModel.MaxDroppedFileBytes)
            return (null, "That file is larger than 2 MB; split it first.");

        string? text = await ReaderViewModel.ReadBoundedTextAsync(stream, ReaderViewModel.MaxDroppedFileBytes);
        if (!isStillCurrent()) return (null, null);
        if (text is null) return (null, "That file is larger than 2 MB; split it first.");

        text = text.Trim();
        return text.Length == 0
            ? (null, "Nothing to read, the text is empty.")
            : (text, null);
    }
}
