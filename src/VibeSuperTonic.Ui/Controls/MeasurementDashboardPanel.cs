using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Controls;

/// <summary>
/// Live measurement and tuning visibility panel embedded inside <see cref="TuneTab"/>.
///
/// <para>Displays what is currently running (active voice, engine, stage, step progress,
/// and live row timings), what downloaded voices have already been measured, and which
/// downloaded voices are still pending measurement (<c>NeedsMeasurement</c>,
/// <c>Cancelled</c>, or <c>Failed</c>). Backed by <see cref="MeasurementCoordinator"/>
/// so state persists across tab switches.</para>
/// </summary>
public sealed class MeasurementDashboardPanel : UserControl
{
    private readonly MeasurementDashboardViewModel _vm;
    private readonly TextBlock _activeHeadline = Ui.Label("Idle — ready to measure downloaded voices.");
    private readonly ProgressBar _progressBar = new()
    {
        Minimum = 0,
        Maximum = 1,
        IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly StackPanel _activeStepsList = new() { Spacing = 2 };
    private readonly Button _measurePendingBtn = new() { Content = "Measure Pending (0)" };
    private readonly ComboBox _voiceSelector = new() { MinWidth = 180, MaxWidth = 320 };
    private readonly Button _remeasureSelectedBtn = new() { Content = "Re-measure Selected" };
    private readonly Button _remeasureAllBtn = new() { Content = "Re-measure All Downloaded" };
    private readonly Button _cancelBtn = new() { Content = "Cancel", IsEnabled = false };
    private readonly Button _forceBtn = new() { Content = "Measure anyway (force)", IsVisible = false };
    private readonly StackPanel _measuredList = new() { Spacing = 3 };
    private readonly StackPanel _pendingList = new() { Spacing = 3 };
    private bool _subscribed;

    public MeasurementDashboardPanel(DaemonClient client)
    {
        _vm = new MeasurementDashboardViewModel(client);

        AutomationProperties.SetName(_activeHeadline, "Active measurement status");
        AutomationProperties.SetName(_measurePendingBtn, "Measure pending downloaded voices");
        AutomationProperties.SetName(_voiceSelector, "Downloaded voice to re-measure");
        AutomationProperties.SetName(_remeasureSelectedBtn, "Re-measure selected downloaded voice");
        AutomationProperties.SetName(_remeasureAllBtn, "Re-measure all downloaded voices");
        AutomationProperties.SetName(_cancelBtn, "Cancel active measurement");
        AutomationProperties.SetName(_forceBtn, "Measure anyway ignoring machine load");

        _voiceSelector.ItemTemplate = new FuncDataTemplate<string>((id, _) => new TextBlock
        {
            Text = id ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        _measurePendingBtn.Click += async (_, _) => await _vm.Coordinator.MeasurePendingAsync(force: false);
        _remeasureSelectedBtn.Click += async (_, _) =>
        {
            if (_voiceSelector.SelectedItem is string id)
                await _vm.Coordinator.RemeasureSelectedAsync(id, force: false);
        };
        _remeasureAllBtn.Click += async (_, _) => await _vm.Coordinator.RemeasureAllDownloadedAsync(force: false);
        _cancelBtn.Click += (_, _) => _vm.Coordinator.Cancel();
        _forceBtn.Click += async (_, _) => await _vm.Coordinator.MeasureAnywayForceAsync();

        foreach (var ctrl in new Control[]
                 {
                     _measurePendingBtn,
                     _voiceSelector,
                     _remeasureSelectedBtn,
                     _remeasureAllBtn,
                     _cancelBtn,
                     _forceBtn,
                 })
        {
            ctrl.Margin = new Thickness(0, 2, 8, 2);
        }

        var actionBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                _measurePendingBtn,
                _voiceSelector,
                _remeasureSelectedBtn,
                _remeasureAllBtn,
                _cancelBtn,
                _forceBtn,
            },
        };

        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Downloaded Voice Measurement Queue", FontWeight = FontWeight.SemiBold },
                    Ui.Label("Only voices you have downloaded are measured. Newly installed voices are queued here automatically."),
                    actionBar,
                    _activeHeadline,
                    _progressBar,
                    _activeStepsList,
                    new Separator(),
                    new TextBlock { Text = "Measured voices", FontWeight = FontWeight.SemiBold },
                    _measuredList,
                    new TextBlock { Text = "Pending measurement", FontWeight = FontWeight.SemiBold },
                    _pendingList,
                },
            },
        };

        AttachedToVisualTree += (_, _) =>
        {
            EnsureSubscribed();
            SyncFromCoordinator();
        };
        DetachedFromVisualTree += (_, _) => Unsubscribe();

        EnsureSubscribed();
        SyncFromCoordinator();
    }

    public MeasurementCoordinator Coordinator => _vm.Coordinator;

    internal TextBlock ActiveHeadlineForTest => _activeHeadline;
    internal ProgressBar ProgressBarForTest => _progressBar;
    internal StackPanel ActiveStepsListForTest => _activeStepsList;
    internal StackPanel MeasuredListForTest => _measuredList;
    internal StackPanel PendingListForTest => _pendingList;
    internal ComboBox VoiceSelectorForTest => _voiceSelector;
    internal Button MeasurePendingButtonForTest => _measurePendingBtn;
    internal Button CancelButtonForTest => _cancelBtn;

    internal void RefreshView() => SyncFromCoordinator();

    private void EnsureSubscribed()
    {
        if (_subscribed) return;
        _subscribed = true;
        _vm.Coordinator.StateChanged += SyncFromCoordinator;
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _vm.Coordinator.StateChanged -= SyncFromCoordinator;
    }

    private void SyncFromCoordinator()
    {
        _activeHeadline.Text = _vm.ActiveHeadline;
        _progressBar.IsVisible = _vm.IsRunning;
        _progressBar.IsIndeterminate = _vm.IsIndeterminate;
        _progressBar.Value = _vm.ProgressFraction;

        var installedIds = _vm.AllInstalled.Select(r => r.VoiceId).ToList();
        string? prevSelected = _voiceSelector.SelectedItem as string;
        _voiceSelector.ItemsSource = installedIds;
        if (prevSelected is not null && installedIds.Contains(prevSelected, StringComparer.OrdinalIgnoreCase))
            _voiceSelector.SelectedItem = installedIds.First(x => string.Equals(x, prevSelected, StringComparison.OrdinalIgnoreCase));
        else if (installedIds.Count > 0)
            _voiceSelector.SelectedItem = installedIds[0];

        _measurePendingBtn.Content = _vm.MeasurePendingLabel;
        _measurePendingBtn.IsEnabled = _vm.CanMeasurePending;
        _remeasureSelectedBtn.IsEnabled = _vm.CanRemeasureSelected(_voiceSelector.SelectedItem as string);
        _remeasureAllBtn.IsEnabled = _vm.CanRemeasureAll;
        _cancelBtn.IsEnabled = _vm.CanCancel;
        _forceBtn.IsVisible = _vm.ShowForceOverride && !_vm.IsRunning;

        _activeStepsList.Children.Clear();
        foreach (var row in _vm.ActiveRows)
        {
            _activeStepsList.Children.Add(new TextBlock
            {
                Text = MeasurementDashboardViewModel.FormatActiveRowLine(row),
                FontFamily = new FontFamily("monospace"),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.85,
            });
        }

        _measuredList.Children.Clear();
        var measured = _vm.MeasuredVoices;
        if (measured.Count == 0)
        {
            _measuredList.Children.Add(Ui.Label("No downloaded voices measured yet."));
        }
        else
        {
            foreach (var r in measured)
            {
                _measuredList.Children.Add(new TextBlock
                {
                    Text = MeasurementDashboardViewModel.FormatMeasuredLine(r),
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }

        _pendingList.Children.Clear();
        var pending = _vm.PendingVoices;
        if (pending.Count == 0)
        {
            _pendingList.Children.Add(Ui.Label(
                _vm.AllInstalled.Count == 0
                    ? "No downloaded voices detected yet."
                    : "All downloaded voices are measured."));
        }
        else
        {
            foreach (var r in pending)
            {
                _pendingList.Children.Add(new TextBlock
                {
                    Text = MeasurementDashboardViewModel.FormatPendingLine(r),
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }
    }
}
