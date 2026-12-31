using System.Diagnostics;
using System.Windows.Forms;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Launcher.Ui.Controls;

namespace VibeSuperTonic.Launcher.Ui;

/// <summary>
/// Top notification strip in <see cref="MainForm"/> shown when a newer non-skipped
/// GitHub release is available. Hidden when up to date, skipped, or dismissed.
/// </summary>
internal sealed class UpdateBanner : Panel
{
    private readonly GdiResourceTracker _gdi = new();
    private readonly Label _headline;
    private readonly Label _detail;
    private readonly Button _downloadBtn;
    private readonly Button _openFolderBtn;
    private readonly Button _openReleaseBtn;
    private readonly Button _skipBtn;
    private readonly Button _laterBtn;

    private UpdateCheckResult? _current;
    private string? _downloadedZipPath;

    public event Func<UpdateCheckResult, IProgress<UpdateProgress>, Task<(bool Ok, string? ZipPath, string? Error)>>? DownloadRequested;
    public event Action<string>? SkipRequested;

    public UpdateBanner()
    {
        Dock = DockStyle.Top;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Color.FromArgb(232, 244, 253);
        Padding = new Padding(12, 8, 12, 8);
        Visible = false;

        _headline = new Label
        {
            AutoSize = true,
            Font = _gdi.CreateFont(SystemFonts.DefaultFont, FontStyle.Bold),
            ForeColor = Color.FromArgb(16, 62, 102),
        };
        _detail = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(760, 0),
            ForeColor = Color.FromArgb(30, 68, 100),
            Margin = new Padding(0, 2, 0, 0),
        };

        _downloadBtn = new Button { Text = "Download verified ZIP", AutoSize = true, Visible = false };
        _openFolderBtn = new Button { Text = "Open folder", AutoSize = true, Visible = false };
        _openReleaseBtn = new Button { Text = "Open release page", AutoSize = true, Visible = false };
        _skipBtn = new Button { Text = "Skip version", AutoSize = true };
        _laterBtn = new Button { Text = "Later", AutoSize = true };

        _downloadBtn.Click += async (_, _) => await HandleDownloadAsync();
        _openFolderBtn.Click += (_, _) => OpenDownloadedFolder();
        _openReleaseBtn.Click += (_, _) =>
        {
            if (_current?.ReleaseUrl is { Length: > 0 } url)
                OpenGitHubUrl(url);
        };
        _skipBtn.Click += (_, _) =>
        {
            if (_current?.LatestVersion is { Length: > 0 } ver)
                SkipRequested?.Invoke(ver);
            Visible = false;
        };
        _laterBtn.Click += (_, _) => Visible = false;

        var textStack = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0),
        };
        textStack.Controls.Add(_headline);
        textStack.Controls.Add(_detail);

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(8, 0, 0, 0),
        };
        buttons.Controls.Add(_downloadBtn);
        buttons.Controls.Add(_openFolderBtn);
        buttons.Controls.Add(_openReleaseBtn);
        buttons.Controls.Add(_skipBtn);
        buttons.Controls.Add(_laterBtn);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.Controls.Add(textStack, 0, 0);
        layout.Controls.Add(buttons, 1, 0);

        Controls.Add(layout);
    }

    public void ShowResult(UpdateCheckResult? result)
    {
        if (result is null || !result.Ok || !result.UpdateAvailable || result.Skipped)
        {
            _current = null;
            Visible = false;
            return;
        }

        _current = result;
        _downloadedZipPath = null;
        _headline.Text = $"VibeSuperTonic {result.LatestVersion} is available (running {result.CurrentVersion})";
        _detail.Text = result.Asset is { Sha256: { Length: > 0 } }
            ? "Download the SHA-256 verified Windows ZIP, close any speaking readers, and extract over this folder. Old update ZIPs clean up automatically after upgrading."
            : result.StatusMessage ?? "A new release is available on GitHub.";

        _downloadBtn.Visible = result.Asset is { Sha256: { Length: > 0 } };
        _downloadBtn.Enabled = true;
        _openFolderBtn.Visible = false;
        _openReleaseBtn.Visible = !string.IsNullOrWhiteSpace(result.ReleaseUrl);
        Visible = true;
    }

    private async Task HandleDownloadAsync()
    {
        if (_current is null || DownloadRequested is null) return;
        _downloadBtn.Enabled = false;
        _skipBtn.Enabled = false;
        _detail.Text = $"Downloading {_current.Asset?.Name}...";
        try
        {
            var progress = new Progress<UpdateProgress>(p =>
            {
                if (IsDisposed) return;
                if (p.Message is { Length: > 0 } msg) _detail.Text = msg;
                else if (p.BytesTotal > 0)
                {
                    double pct = 100.0 * p.BytesReceived / p.BytesTotal;
                    _detail.Text = $"Downloading update: {p.BytesReceived / (1024.0 * 1024.0):F1} / {p.BytesTotal / (1024.0 * 1024.0):F1} MB ({pct:F0}%)";
                }
            });

            var (ok, zipPath, error) = await DownloadRequested(_current, progress);
            if (IsDisposed) return;
            if (ok && !string.IsNullOrWhiteSpace(zipPath))
            {
                _downloadedZipPath = zipPath;
                _detail.Text = $"Verified and saved to {zipPath}. Close any SAPI readers, extract over this folder, then run \"Repair all\" if needed.";
                _downloadBtn.Visible = false;
                _openFolderBtn.Visible = true;
            }
            else
            {
                _detail.Text = $"Download failed: {error ?? "unknown error"}";
                _downloadBtn.Enabled = true;
            }
        }
        finally
        {
            if (!IsDisposed) _skipBtn.Enabled = true;
        }
    }

    private void OpenDownloadedFolder() => OpenFolderSelecting(_downloadedZipPath);

    internal static void OpenFolderSelecting(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            string full = Path.GetFullPath(filePath);
            if (full.Contains('"') || !File.Exists(full)) return;
            // explorer.exe parses /select,"<path>" directly; ArgumentList escapes embedded quotes.
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"")
            {
                UseShellExecute = false,
            });
        }
        catch { }
    }

    internal static void OpenGitHubUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _gdi.Dispose();
        }
    }
}
