using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Across the top of the window, on every tab, while the engine is not running.
///
/// <para><b>Reported 2026-09-27.</b> Stopped from the tray or with
/// <c>vst-ctl shutdown</c>, the daemon goes and the window stays. All that said
/// so was the header's grey "not connected" and a line on the Reader tab, and
/// on any other tab the window looked as if it worked. This says it where it
/// cannot be missed, and offers the one thing to do about it.</para>
/// </summary>
internal sealed class EngineOfflineBar : Border
{
    private readonly TextBlock _message = new()
    {
        Text = "The engine is not running. The next hotkey press starts it again.",
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
    };

    private readonly Button _start = new() { Content = "Start it now" };
    private DispatcherTimer? _startTimer;

    internal EngineOfflineBar(Func<string?> start)
    {
        AutomationProperties.SetName(_message, "Engine offline notice");
        AutomationProperties.SetName(_start, "Start engine now");
        _start.Click += (_, _) =>
        {
            StopTimer();
            // The window reconnects by itself once the socket answers, and then
            // hides this. Only a failure to start is worth saying here.
            if (start() is { } error) _message.Text = $"The engine is not running, and starting it failed: {error}";
            else
            {
                _message.Text = "Starting the engine…";
                _start.IsEnabled = false;
                _startTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
                _startTimer.Tick += (_, _) =>
                {
                    StopTimer();
                    if (!IsVisible) return;
                    _message.Text = "The engine did not answer yet. You can try starting it again.";
                    _start.IsEnabled = true;
                };
                _startTimer.Start();
            }
        };

        Controls.Ui.ApplyBanner(
            this,
            Color.FromArgb(38, 220, 150, 0),
            Color.FromArgb(110, 220, 150, 0),
            _message,
            _start);

        DetachedFromVisualTree += (_, _) => StopTimer();
    }

    internal bool HasStartTimer => _startTimer is not null;
    internal bool HasActiveStartTimer => _startTimer is { IsEnabled: true };
    internal TextBlock MessageLabelForTest => _message;
    internal Button StartButtonForTest => _start;

    internal void Show(bool offline)
    {
        StopTimer();
        IsVisible = offline;
        if (!offline) return;
        _message.Text = "The engine is not running. The next hotkey press starts it again.";
        _start.IsEnabled = true;
    }

    private void StopTimer()
    {
        if (_startTimer is null) return;
        _startTimer.Stop();
        _startTimer = null;
    }
}
