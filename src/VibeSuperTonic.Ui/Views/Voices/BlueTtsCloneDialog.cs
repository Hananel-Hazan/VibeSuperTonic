using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui.Views.Voices;

/// <summary>
/// Offline BlueTTS voice cloning modal, wrapped in a bounded <see cref="ScrollViewer"/>
/// with responsive <c>*</c>-Grid and <see cref="WrapPanel"/> layout.
/// </summary>
internal static class BlueTtsCloneDialog
{
    public static async Task<(string Name, string WavPath, bool AcceptLicence)?> PromptAsync(
        Visual anchor,
        bool clonerInstalled,
        Func<string, bool> isAllowedCloneName)
    {
        var tcs = new TaskCompletionSource<(string Name, string WavPath, bool AcceptLicence)?>();
        var dialog = BuildWindow(clonerInstalled, isAllowedCloneName, res => tcs.TrySetResult(res));

        if (TopLevel.GetTopLevel(anchor) is Window owner) await dialog.ShowDialog(owner);
        else dialog.Show();

        return await tcs.Task;
    }

    internal static Window BuildWindow(
        bool clonerInstalled,
        Func<string, bool> isAllowedCloneName,
        Action<(string Name, string WavPath, bool AcceptLicence)?>? onResult = null)
    {
        var nameBox = new TextBox { Watermark = "e.g. my_voice" };
        var wavBox = new TextBox { Watermark = "Path to local clean 8–10 s WAV file", HorizontalAlignment = HorizontalAlignment.Stretch };
        var browse = new Button { Content = "Browse…" };
        var agree = Controls.Ui.CheckBox(
            "I accept the MIT licence to download reference_encoder.onnx (~129 MB) once",
            isChecked: clonerInstalled);
        agree.IsVisible = !clonerInstalled;
        var errLabel = new TextBlock { Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var cloneBtn = new Button { Content = "Clone voice", IsEnabled = false, Margin = new Thickness(0, 2, 0, 2) };
        var cancelBtn = new Button { Content = "Cancel", Margin = new Thickness(0, 2, 8, 2) };

        void UpdateEnabled()
        {
            bool nameOk = isAllowedCloneName(VoiceId.Parse(nameBox.Text ?? "").Bare);
            bool wavOk = !string.IsNullOrWhiteSpace(wavBox.Text);
            bool licOk = clonerInstalled || agree.IsChecked == true;
            cloneBtn.IsEnabled = nameOk && wavOk && licOk;
        }

        nameBox.TextChanged += (_, _) => UpdateEnabled();
        wavBox.TextChanged += (_, _) => UpdateEnabled();
        agree.IsCheckedChanged += (_, _) => UpdateEnabled();

        var dialog = new Window
        {
            Title = "Clone Voice (BlueTTS V3 — offline)",
            Width = 560,
            MaxWidth = 600,
            MaxHeight = 600,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        browse.Click += async (_, _) =>
        {
            try
            {
                var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Select reference WAV clip (8–10 s clean speech)",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("WAV audio") { Patterns = ["*.wav", "*.WAV"] },
                    ],
                });
                if (files.Count > 0)
                    wavBox.Text = files[0].TryGetLocalPath() ?? files[0].Path.LocalPath;
            }
            catch (Exception ex)
            {
                errLabel.Text = ex.Message;
                errLabel.IsVisible = true;
            }
        };

        cloneBtn.Click += (_, _) =>
        {
            string bare = VoiceId.Parse(nameBox.Text ?? "").Bare.Trim();
            string wav = wavBox.Text?.Trim() ?? "";
            if (!File.Exists(wav))
            {
                errLabel.Text = $"WAV file not found: {wav}";
                errLabel.IsVisible = true;
                return;
            }
            onResult?.Invoke((bare, wav, clonerInstalled || agree.IsChecked == true));
            dialog.Close();
        };
        cancelBtn.Click += (_, _) => { onResult?.Invoke(null); dialog.Close(); };
        dialog.Closed += (_, _) => onResult?.Invoke(null);

        var wavRow = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions =
            {
                new ColumnDefinition(1, GridUnitType.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        Grid.SetColumn(wavBox, 0);
        Grid.SetColumn(browse, 1);
        wavRow.Children.Add(wavBox);
        wavRow.Children.Add(browse);

        var actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelBtn, cloneBtn },
        };

        dialog.Content = new ScrollViewer
        {
            MaxHeight = 600,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Create a local BlueTTS voice style from a clean 8–10 second WAV recording. "
                               + "Everything runs offline on this machine and writes models/bluetts/voices/<name>.json.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock { Text = "Voice name (letters, digits, hyphens, underscores):", TextWrapping = TextWrapping.Wrap },
                    nameBox,
                    new TextBlock { Text = "Reference WAV file:", TextWrapping = TextWrapping.Wrap },
                    wavRow,
                    agree,
                    errLabel,
                    actions,
                },
            },
        };

        return dialog;
    }
}
