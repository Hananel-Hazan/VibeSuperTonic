using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Ui;

/// <summary>
/// After a snap update the user chose, until the screen reader speaks through
/// VibeSuperTonic again: say that it is on its fallback voice, and how to bring
/// ours back without logging out. See <see cref="SnapUpdateMarker"/>.
///
/// <para>The command is selectable, because the person reading this may be about
/// to paste it into a terminal, and retyping it is where a mistake gets in.</para>
/// </summary>
internal sealed class ScreenReaderBar : Border
{
    internal ScreenReaderBar()
    {
        var dismiss = new Button { Content = "Dismiss" };
        dismiss.Click += (_, _) => IsVisible = false;

        Controls.Ui.ApplyBanner(
            this,
            Color.FromArgb(38, 220, 150, 0),
            Color.FromArgb(110, 220, 150, 0),
            new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = SnapUpdateMarker.SteppedAsideNotice, TextWrapping = TextWrapping.Wrap },
                    new SelectableTextBlock { Text = SnapUpdateMarker.RestoreCommand, FontFamily = new FontFamily("monospace"), TextWrapping = TextWrapping.Wrap },
                },
            },
            dismiss);
    }

    internal void Show(bool steppedAside) => IsVisible = steppedAside;
}
