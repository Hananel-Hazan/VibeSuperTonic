using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Voices;

/// <summary>
/// Builds installed and available voice rows (plus live measurement badges)
/// for <see cref="VoicesTab"/>.
/// </summary>
internal static class VoiceRowFactory
{
    public static TextBlock EngineGroupHeader(string engineKey, int count)
    {
        string display = EngineCapabilities.ForOrNull(engineKey)?.DisplayName ?? engineKey;
        return new TextBlock
        {
            Text = $"{display} ({count})",
            FontWeight = FontWeight.SemiBold,
            Opacity = 0.8,
            Margin = new Thickness(0, 6, 0, 2),
        };
    }

    public static TextBlock Cell(string text, FontWeight weight = FontWeight.Normal, double opacity = 1, bool wrap = false)
    {
        var cell = new TextBlock
        {
            Text = text,
            FontWeight = weight,
            Opacity = opacity,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(cell, text);
        return cell;
    }

    public static Grid CreateInstalledRow(
        VoiceEntry v,
        VoiceMeasurementRow? measurement,
        Func<string, Task> onUse,
        Func<VoiceEntry, string, Task> onSample,
        Func<VoiceEntry, Task> onRemove)
    {
        var desc = EngineCapabilities.ForOrNull(v.Engine);
        var bits = new List<string> { desc?.DisplayName ?? v.Engine ?? "unknown" };
        if (v.Quality is { } q) bits.Add(q);
        if (v.Language is { } lang) bits.Add(lang);
        if (v.SampleRate is { } rate) bits.Add($"{rate / 1000} kHz");
        if (v.Bytes is > 0) bits.Add(VoicesViewModel.FormatSize(v.Bytes.Value));
        int ramMb = v.EstimatedRamMb ?? desc?.EstimatedRamMb() ?? 0;
        if (ramMb > 0) bits.Add($"~{ramMb} MB RAM");
        if (v.Licence is { } lic) bits.Add(lic);
        if (v.Speakers is > 1)
            bits.Add($"{v.Speakers} {(desc?.ExpandsStylesAsVoices == true ? "styles" : "speakers")}");
        if (v.Calibrated == false) bits.Add("not yet calibrated");

        string? badge = FormatMeasurementBadge(v, measurement);
        if (!string.IsNullOrEmpty(badge))
            bits.Add(badge);

        var bullet = new TextBlock
        {
            Text = v.IsDefault ? "●" : "○",
            Width = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            [AutomationProperties.NameProperty] = v.IsDefault ? "default voice" : "not the default voice",
        };
        var idCell = Cell(v.Id, v.IsDefault ? FontWeight.Bold : FontWeight.Normal);
        idCell.Margin = new Thickness(0, 0, 8, 0);
        var detailsCell = Cell(string.Join(" · ", bits), opacity: 0.7, wrap: true);
        detailsCell.Margin = new Thickness(0, 0, 8, 0);

        var row = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(2, GridUnitType.Star) { MinWidth = 140 },
                new ColumnDefinition(3, GridUnitType.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        Grid.SetColumn(bullet, 0);
        Grid.SetColumn(idCell, 1);
        Grid.SetColumn(detailsCell, 2);
        row.Children.Add(bullet);
        row.Children.Add(idCell);
        row.Children.Add(detailsCell);

        var buttons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            MaxWidth = 400,
            VerticalAlignment = VerticalAlignment.Center,
        };

        ComboBox? speakers = null;
        if (desc is not null && desc.SupportsSpeakers && v.Speakers is > 1)
        {
            var names = v.SpeakerNames is { Count: > 0 } given
                ? given.Select((n, i) => $"{i}: {n}").ToList()
                : Enumerable.Range(0, v.Speakers.Value).Select(i => i.ToString()).ToList();

            speakers = new ComboBox
            {
                ItemsSource = names,
                Width = 160,
                Margin = new Thickness(0, 0, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                ItemTemplate = new FuncDataTemplate<string>((s, _) => new TextBlock
                {
                    Text = s ?? "",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                }),
            };
            AutomationProperties.SetName(speakers, $"Speaker for {v.Id}");
            speakers.SelectedIndex = VoicePicker.SpeakerIndex(v);
            buttons.Children.Add(speakers);
        }

        string Chosen() => speakers is null
            ? v.Id
            : VoiceId.Parse(v.Id)
                .WithSpeaker(speakers.SelectedIndex >= 0 ? speakers.SelectedIndex : null)
                .ToString();

        var use = new Button
        {
            Content = "Use",
            Margin = new Thickness(0, 0, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(use, $"Use {v.Id}");
        use.Click += async (_, _) => await onUse(Chosen());
        buttons.Children.Add(use);

        var sample = new Button
        {
            Content = "Sample",
            Margin = new Thickness(0, 0, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(sample, $"Sample {v.Id}");
        sample.Click += async (_, _) => await onSample(v, Chosen());
        buttons.Children.Add(sample);

        var remove = new Button
        {
            Content = "Remove",
            Margin = new Thickness(0, 0, 0, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(remove, $"Remove {v.Id}");
        remove.Click += async (_, _) => await onRemove(v);
        buttons.Children.Add(remove);

        Grid.SetColumn(buttons, 3);
        row.Children.Add(buttons);
        return row;
    }

    public static Grid CreateAvailableRow(
        VoiceEntry v,
        VoiceDownloadTracker tracker,
        Action<string, Button, ProgressBar, TextBlock> onActiveRowBound,
        Func<VoiceEntry, Task> onInstall)
    {
        var licence = new TextBlock
        {
            Text = v.LicenceClass == "nc" ? "NON-COMMERCIAL use only" : v.Licence ?? "",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2),
            Opacity = 0.7,
        };
        if (v.LicenceClass == "nc") licence.Foreground = Brushes.OrangeRed;
        if (!string.IsNullOrEmpty(v.Licence)) ToolTip.SetTip(licence, v.Licence);

        var progress = new ProgressBar
        {
            Width = 160,
            Minimum = 0,
            Maximum = 1,
            IsVisible = false,
            Margin = new Thickness(0, 0, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(progress, $"Download progress for {v.Id}");
        var progressText = Controls.Ui.Label("");
        progressText.Margin = new Thickness(0, 0, 8, 2);

        var install = new Button
        {
            Content = "Download",
            Margin = new Thickness(0, 0, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(install, $"Download {v.Id}");
        install.Click += async (_, _) => await onInstall(v);

        if (tracker.IsDownloading(v.Id))
        {
            install.IsEnabled = false;
            install.Content = "Downloading…";
            progress.IsVisible = true;
            progress.Value = tracker.ProgressFraction;
            progressText.Text = tracker.StatusText;
            onActiveRowBound(v.Id, install, progress, progressText);
        }

        var detailBits = new List<string>();
        var availDesc = EngineCapabilities.ForOrNull(v.Engine);
        if (!string.IsNullOrWhiteSpace(v.Quality)) detailBits.Add(v.Quality);
        if (v.SampleRate is > 0) detailBits.Add($"{v.SampleRate.Value / 1000} kHz");
        if (v.Bytes is > 0) detailBits.Add(VoicesViewModel.FormatSize(v.Bytes.Value));
        int availRam = v.EstimatedRamMb ?? availDesc?.EstimatedRamMb() ?? 0;
        if (availRam > 0) detailBits.Add($"~{availRam} MB RAM");
        var details = string.Join(" · ", detailBits);

        var idCell = Cell(v.Id);
        idCell.Margin = new Thickness(0, 0, 8, 0);
        var detailsCell = Cell(details, opacity: 0.7, wrap: true);
        detailsCell.Margin = new Thickness(0, 0, 8, 0);
        var actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { install, progress, progressText, licence },
        };

        var row = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 2),
            ColumnDefinitions =
            {
                new ColumnDefinition(2, GridUnitType.Star) { MinWidth = 140 },
                new ColumnDefinition(2, GridUnitType.Star),
                new ColumnDefinition(3, GridUnitType.Star),
            },
        };
        Grid.SetColumn(idCell, 0);
        Grid.SetColumn(detailsCell, 1);
        Grid.SetColumn(actions, 2);
        row.Children.Add(idCell);
        row.Children.Add(detailsCell);
        row.Children.Add(actions);
        return row;
    }

    private static string? FormatMeasurementBadge(VoiceEntry v, VoiceMeasurementRow? live)
    {
        MeasurementStatus? status = live?.Status;
        string? summary = live?.Summary ?? v.MeasurementSummary;
        if (status is null && MeasurementStatusExtensions.TryParse(v.MeasurementStatus, out var wire))
            status = wire;

        return status switch
        {
            MeasurementStatus.InProgress => "Measuring…",
            MeasurementStatus.Measured => string.IsNullOrWhiteSpace(summary) ? "Measured" : $"Measured ({summary})",
            MeasurementStatus.Cancelled => "Cancelled (needs measurement)",
            MeasurementStatus.Failed => "Measurement failed",
            MeasurementStatus.NeedsMeasurement => "Needs measurement",
            _ => null,
        };
    }

    public static ComboBox StringCombo(double minWidth, IEnumerable<string> items, int selectedIndex) => new()
    {
        MinWidth = minWidth,
        MaxWidth = 240,
        ItemsSource = items,
        SelectedIndex = selectedIndex,
        ItemTemplate = new FuncDataTemplate<string>((s, _) => new TextBlock
        {
            Text = s ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        }),
    };

    public static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontWeight = FontWeight.Bold,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static ItemsControl CreateAvailableList(
        VoiceDownloadTracker tracker,
        Action<string, Button, ProgressBar, TextBlock> onActiveRowBound,
        Func<VoiceEntry, Task> onInstall) => new()
    {
        MaxHeight = 440,
        ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
        Template = new FuncControlTemplate<ItemsControl>((owner, ns) =>
        {
            var presenter = new ItemsPresenter { Name = "PART_ItemsPresenter" }.RegisterInNameScope(ns);
            presenter[~ItemsPresenter.ItemsPanelProperty] = owner[~ItemsControl.ItemsPanelProperty];
            return new ScrollViewer
            {
                MaxHeight = 440,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = presenter,
            };
        }),
        ItemTemplate = new FuncDataTemplate<AvailableListItem>((item, _) =>
        {
            if (item is null) return new Panel();
            if (item.IsHeader)
                return EngineGroupHeader(item.EngineKey ?? "piper", item.GroupCount);
            return CreateAvailableRow(item.Voice!, tracker, onActiveRowBound, onInstall);
        }),
    };

    public static Control BuildPageContent(
        Button refresh,
        TextBlock status,
        StackPanel installed,
        WrapPanel blueTtsActions,
        LanguageRoutingPanel languageRouting,
        TextBox search,
        ComboBox engineFilter,
        ComboBox language,
        ComboBox quality,
        ItemsControl availableList,
        TextBlock availableEmptyLabel,
        TextBlock notes)
    {
        refresh.SetValue(DockPanel.DockProperty, Dock.Left);
        refresh.Margin = new Thickness(0, 0, 8, 0);

        var availableHeading = Heading("AVAILABLE");
        availableHeading.Margin = new Thickness(0, 0, 8, 4);
        search.Margin = new Thickness(0, 0, 8, 4);
        engineFilter.Margin = new Thickness(0, 0, 8, 4);
        language.Margin = new Thickness(0, 0, 8, 4);
        quality.Margin = new Thickness(0, 0, 8, 4);

        return new ScrollViewer
        {
            Content = Controls.Ui.Page(
                new DockPanel { Children = { refresh, status } },
                Heading("INSTALLED"),
                installed,
                blueTtsActions,
                languageRouting,
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 12, 0, 0),
                    Children = { availableHeading, search, engineFilter, language, quality },
                },
                availableList,
                availableEmptyLabel,
                notes),
        };
    }

    public static void UpdateAvailableFilterChoices(
        VoicesPayload payload,
        ComboBox engineFilter,
        ComboBox language,
        ComboBox quality)
    {
        string selectedEngine = engineFilter.SelectedItem as string ?? "all engines";
        var engineVoices = payload.Available
            .Where(v => selectedEngine == "all engines"
                        || string.Equals(v.Engine, selectedEngine, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var languages = engineVoices
            .Select(v => v.Language)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.CurrentCulture)
            .OrderBy(l => l, StringComparer.CurrentCulture)
            .ToList();
        languages.Insert(0, "all languages");

        var standardTiers = new[] { "high", "medium", "low", "x_low" };
        var availableTiers = engineVoices
            .Select(v => v.Quality)
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Select(q => q!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var tiers = new List<string> { "any tier" };
        foreach (string t in standardTiers)
            if (availableTiers.Contains(t, StringComparer.OrdinalIgnoreCase))
                tiers.Add(t);
        foreach (string t in availableTiers
            .Where(q => !standardTiers.Contains(q, StringComparer.OrdinalIgnoreCase))
            .OrderBy(q => q, StringComparer.OrdinalIgnoreCase))
            tiers.Add(t);

        string? chosen = language.SelectedItem as string;
        language.ItemsSource = languages;
        language.SelectedItem = chosen is not null && languages.Contains(chosen) ? chosen : languages[0];
        language.IsEnabled = languages.Count > 1;

        string? chosenTier = quality.SelectedItem as string;
        quality.ItemsSource = tiers;
        quality.SelectedItem = chosenTier is not null
            ? tiers.FirstOrDefault(t => string.Equals(t, chosenTier, StringComparison.OrdinalIgnoreCase)) ?? tiers[0]
            : tiers[0];
        quality.IsEnabled = tiers.Count > 1;
    }

    public static string RenderInstalledRows(
        StackPanel installed,
        VoicesPayload payload,
        string selectedEngine,
        MeasurementCoordinator measurements,
        Func<string, Task> onUse,
        Func<VoiceEntry, string, Task> onSample,
        Func<VoiceEntry, Task> onRemove)
    {
        var filtered = payload.Installed
            .Where(v => selectedEngine == "all engines"
                        || string.Equals(v.Engine, selectedEngine, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var groups = filtered
            .GroupBy(v => v.Engine ?? "supertonic", StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => VoicesViewModel.EngineOrder(g.Key))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in groups)
        {
            if (groups.Count > 1)
                installed.Children.Add(EngineGroupHeader(group.Key, group.Count()));
            foreach (var v in group)
                installed.Children.Add(CreateInstalledRow(
                    v, measurements.FindInstalled(v.Id), onUse, onSample, onRemove));
        }

        if (filtered.Count == 0 && payload.Installed.Count > 0 && selectedEngine != "all engines")
        {
            string engineName = EngineCapabilities.ForOrNull(selectedEngine)?.DisplayName ?? selectedEngine;
            installed.Children.Add(Controls.Ui.Label(
                $"No {engineName} voices installed yet — download one under AVAILABLE below."));
        }

        return string.Join("\n", (payload.Notes ?? Array.Empty<string>()).Prepend($"store: {payload.StoreRoot}"));
    }
}
