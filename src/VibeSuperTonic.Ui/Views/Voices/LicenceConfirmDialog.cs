using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Voices;

/// <summary>
/// Licence consent modal for catalog voice downloads, wrapped in a bounded
/// <see cref="ScrollViewer"/> so long terms remain readable on small screens.
/// </summary>
internal static class LicenceConfirmDialog
{
    public static async Task<bool> ShowAsync(Visual anchor, VoiceEntry v)
    {
        var accepted = new TaskCompletionSource<bool>();
        var (maxW, maxH) = Controls.Ui.ComputeDialogBounds(anchor);
        var dialog = BuildWindow(v, result => accepted.TrySetResult(result), maxW, maxH);

        if (TopLevel.GetTopLevel(anchor) is Window owner) await dialog.ShowDialog(owner);
        else dialog.Show();

        return await accepted.Task;
    }

    internal static Window BuildWindow(
        VoiceEntry v,
        Action<bool>? onDecision = null,
        double maxWidth = 600,
        double maxHeight = 600)
    {
        maxWidth = Math.Clamp(maxWidth, 320, 600);
        maxHeight = Math.Clamp(maxHeight, 200, 600);
        var agree = Controls.Ui.CheckBox("I accept these terms");
        var download = new Button { Content = "Download", IsEnabled = false, Margin = new Thickness(0, 2, 0, 2) };
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(0, 2, 8, 2) };

        agree.IsCheckedChanged += (_, _) => download.IsEnabled = agree.IsChecked == true;

        var dialog = new Window
        {
            Title = $"{v.Id} — licence",
            Width = Math.Min(560, maxWidth),
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var licenceNote = new TextBlock
        {
            Text = v.LicenceClass == "nc"
                ? "This voice is licensed for NON-COMMERCIAL use only. That is a term on "
                  + "what you may do with the audio it produces, not on this program."
                : "The voice's terms are its own, and separate from this program's licence.",
            TextWrapping = TextWrapping.Wrap,
        };
        if (v.LicenceClass == "nc") licenceNote.Foreground = Brushes.OrangeRed;

        var summaryBits = new List<string>();
        if (!string.IsNullOrWhiteSpace(v.Language)) summaryBits.Add(v.Language);
        if (!string.IsNullOrWhiteSpace(v.Quality)) summaryBits.Add(v.Quality);
        if (v.Bytes is > 0) summaryBits.Add(VoicesViewModel.FormatSize(v.Bytes.Value));
        int confirmRam = v.EstimatedRamMb ?? EngineCapabilities.ForOrNull(v.Engine)?.EstimatedRamMb() ?? 0;
        if (confirmRam > 0) summaryBits.Add($"~{confirmRam} MB RAM");
        if (v.SampleRate is > 0) summaryBits.Add($"at {v.SampleRate.Value / 1000} kHz");
        string headerSummary = summaryBits.Count > 0 ? $"{v.Id} — {string.Join(", ", summaryBits)}" : v.Id;

        var actionBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, download },
        };

        var body = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = headerSummary, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = v.Licence ?? "", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.Bold },
                new TextBlock { Text = v.LicenceUrl ?? "", TextWrapping = TextWrapping.Wrap, Opacity = 0.7 },
                licenceNote,
                agree,
                actionBar,
            },
        };

        var scroller = new ScrollViewer
        {
            MaxHeight = maxHeight,
            Content = body,
        };
        dialog.Content = scroller;
        dialog.Opened += (_, _) =>
        {
            if (dialog.Owner is Window ownerWindow)
            {
                var (w, h) = Controls.Ui.ComputeDialogBounds(ownerWindow);
                dialog.MaxWidth = Math.Min(dialog.MaxWidth, w);
                dialog.MaxHeight = Math.Min(dialog.MaxHeight, h);
                dialog.Width = Math.Min(dialog.Width, dialog.MaxWidth);
                scroller.MaxHeight = dialog.MaxHeight;
            }
        };
        download.Click += (_, _) => { onDecision?.Invoke(true); dialog.Close(); };
        cancel.Click += (_, _) => { onDecision?.Invoke(false); dialog.Close(); };
        dialog.Closed += (_, _) => onDecision?.Invoke(false);
        return dialog;
    }
}
