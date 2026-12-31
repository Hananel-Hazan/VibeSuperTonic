using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Updates;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Top strip shown when a newer non-skipped GitHub release is available.
/// Hidden whenever up to date, skipped, store-managed, or dismissed.
/// </summary>
internal sealed class UpdateBanner : Border
{
    private readonly TextBlock _headline = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detail = new() { Opacity = 0.85, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 12, 0) };
    private readonly Button _apply = new() { Content = "Update & restart" };
    private readonly Button _open = new() { Content = "Open release page" };
    private readonly Button _skip = new() { Content = "Skip version" };
    private readonly Button _later = new() { Content = "Later" };

    private UpdateCheckResult? _current;

    internal event Func<Task>? ApplyRequested;
    internal event Func<string, Task>? SkipRequested;

    internal UpdateBanner()
    {
        _apply.Click += async (_, _) =>
        {
            if (ApplyRequested is null) return;
            _apply.IsEnabled = false;
            _skip.IsEnabled = false;
            try { await ApplyRequested(); }
            finally
            {
                _apply.IsEnabled = true;
                _skip.IsEnabled = true;
            }
        };

        _open.Click += (_, _) =>
        {
            if (_current?.ReleaseUrl is { Length: > 0 } url)
                OpenExternalUrl(url);
        };

        _skip.Click += async (_, _) =>
        {
            if (_current?.LatestVersion is { Length: > 0 } ver && SkipRequested is not null)
                await SkipRequested(ver);
            IsVisible = false;
        };

        _later.Click += (_, _) => IsVisible = false;

        Background = new SolidColorBrush(Color.FromArgb(38, 40, 140, 220));
        BorderBrush = new SolidColorBrush(Color.FromArgb(110, 40, 140, 220));
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(12, 9);
        IsVisible = false;
        SetValue(DockPanel.DockProperty, Dock.Top);

        Child = new DockPanel
        {
            Children =
            {
                new StackPanel
                {
                    [DockPanel.DockProperty] = Dock.Right,
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { _apply, _open, _skip, _later },
                },
                new StackPanel
                {
                    Spacing = 2,
                    Children = { _headline, _detail },
                },
            },
        };
    }

    internal void Show(UpdateCheckResult? result)
    {
        if (result is null || !result.Ok || !result.UpdateAvailable || result.Skipped || result.ManagedExternally)
        {
            _current = null;
            IsVisible = false;
            return;
        }

        _current = result;
        _headline.Text = $"VibeSuperTonic {result.LatestVersion} is available (running {result.CurrentVersion})";
        _detail.Text = result.CanSelfUpdate
            ? "Downloads the verified AppImage from GitHub, keeps a temporary rollback copy, and cleans up automatically after restarting."
            : result.StatusMessage ?? "A new release is available on GitHub.";

        _apply.IsVisible = result.CanSelfUpdate;
        _open.IsVisible = !string.IsNullOrWhiteSpace(result.ReleaseUrl);
        IsVisible = true;
    }

    internal void ShowProgress(UpdateProgress progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (progress.Message is { Length: > 0 } msg)
            {
                _detail.Text = msg;
            }
            else if (progress.BytesTotal > 0)
            {
                double pct = 100.0 * progress.BytesReceived / progress.BytesTotal;
                _detail.Text = $"Downloading update: {progress.BytesReceived / (1024.0 * 1024.0):F1} / {progress.BytesTotal / (1024.0 * 1024.0):F1} MB ({pct:F0}%)";
            }
        });
    }

    internal void ShowError(string message)
    {
        Dispatcher.UIThread.Post(() => _detail.Text = $"Update failed: {message}");
    }

    internal static void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo("xdg-open")
            {
                ArgumentList = { uri.AbsoluteUri },
                UseShellExecute = false,
            });
        }
        catch { /* desktop without xdg-open */ }
    }
}
