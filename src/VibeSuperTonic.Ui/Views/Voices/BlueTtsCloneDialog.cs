using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Ui.Services;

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
        var (maxW, maxH) = Controls.Ui.ComputeDialogBounds(anchor);
        var dialog = BuildWindow(clonerInstalled, isAllowedCloneName, res => tcs.TrySetResult(res), maxW, maxH);

        if (TopLevel.GetTopLevel(anchor) is Window owner) await dialog.ShowDialog(owner);
        else dialog.Show();

        return await tcs.Task;
    }

    internal static Window BuildWindow(
        bool clonerInstalled,
        Func<string, bool> isAllowedCloneName,
        Action<(string Name, string WavPath, bool AcceptLicence)?>? onResult = null,
        double maxWidth = 600,
        double maxHeight = 600)
    {
        maxWidth = Math.Clamp(maxWidth, 320, 600);
        maxHeight = Math.Clamp(maxHeight, 200, 600);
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
            Width = Math.Min(560, maxWidth),
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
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

        var scroller = new ScrollViewer
        {
            MaxHeight = maxHeight,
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

        return dialog;
    }

    public static VoiceEntry BuildHebrewPackEntry() => new(
        Id: "bluetts:hebrew",
        Engine: EngineCapabilities.BlueTts.Key,
        Name: "BlueTTS Hebrew G2P (RenikudPlus)",
        Installed: false,
        IsDefault: false,
        LanguageCode: "he",
        Language: "Hebrew",
        SampleRate: BlueTtsAssets.SampleRate,
        Bytes: 311_605_741,
        Licence: "Apache-2.0 (model weights) / CC BY 4.0 (G2P attribution)",
        LicenceClass: "apache",
        LicenceUrl: "https://huggingface.co/notmax123/RenikudPlus",
        EstimatedRamMb: BlueTtsAssets.RenikudEstimatedRamMb);

    public static bool IsAllowedCloneName(VoicesPayload? payload, string bare)
    {
        if (!StorePath.IsSafeVoiceId(bare)) return false;
        string lower = bare.Trim().ToLowerInvariant();
        if (lower is "hebrew" or "renikud" or "cloner" or "reference_encoder"
            or "fp32" or "int8" or "bluetts-hebrew" or "bluetts-cloner" or "bluetts-fp32" or "bluetts-int8")
            return false;
        if (payload is { } p)
        {
            foreach (var v in p.Available)
                if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(VoiceId.Parse(v.Id).Bare, bare, StringComparison.OrdinalIgnoreCase))
                    return false;
            foreach (var v in p.Installed)
                if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(VoiceId.Parse(v.Id).Bare, bare, StringComparison.OrdinalIgnoreCase)
                    && !(v.Name ?? "").Contains("(cloned)", StringComparison.OrdinalIgnoreCase))
                    return false;
        }
        return true;
    }

    public static void UpdateActionStrip(
        VoicesPayload payload,
        VoiceDownloadTracker tracker,
        WrapPanel blueTtsActions,
        Button installBlueTtsHebrew,
        Button cloneBlueTtsVoice,
        TextBlock blueTtsPackStatus)
    {
        bool hasBlueTtsInstalled = payload.Installed.Any(v =>
            string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase));
        bool hasBlueTtsAvailable = payload.Available.Any(v =>
            string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase));
        bool showBlueTtsActions = hasBlueTtsInstalled || hasBlueTtsAvailable
                                  || payload.BlueTtsHebrewInstalled is not null
                                  || payload.BlueTtsClonerInstalled is not null;
        blueTtsActions.IsVisible = showBlueTtsActions;
        if (!showBlueTtsActions) return;

        bool heInstalled = payload.BlueTtsHebrewInstalled == true;
        bool clonerInstalled = payload.BlueTtsClonerInstalled == true;
        installBlueTtsHebrew.IsVisible = !heInstalled;
        installBlueTtsHebrew.IsEnabled = !tracker.IsActive;
        cloneBlueTtsVoice.IsEnabled = hasBlueTtsInstalled && !tracker.IsActive;
        ToolTip.SetTip(cloneBlueTtsVoice, hasBlueTtsInstalled
            ? "Create a local BlueTTS voice from a clean 8-10 s WAV clip"
            : "Download any BlueTTS voice under AVAILABLE below first to enable voice cloning");
        blueTtsPackStatus.Text = !hasBlueTtsInstalled
            ? (heInstalled
                ? "BlueTTS Hebrew add-on (RenikudPlus): installed · Download any BlueTTS voice below to use Hebrew or clone a voice."
                : "BlueTTS Hebrew add-on (RenikudPlus): not installed · Download any BlueTTS voice below to use BlueTTS or clone a voice.")
            : $"BlueTTS Hebrew (RenikudPlus): {(heInstalled ? "installed" : "not installed")} · "
              + $"Voice cloner: {(clonerInstalled ? "ready" : "downloads ~129 MB on first clone")}";
    }
}
