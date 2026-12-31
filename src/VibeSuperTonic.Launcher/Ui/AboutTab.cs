using System.Diagnostics;
using System.Windows.Forms;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Launcher.Ui.Controls;

namespace VibeSuperTonic.Launcher.Ui;

/// <summary>
/// What this install is, component by component, plus GitHub update checks,
/// update preferences, and on-demand file hygiene.
///
/// <para><b>Why more than one version number.</b> A release is four binaries that
/// ship together and are extracted separately: the Control Panel is a
/// self-contained single file at the root, the engine is a framework-dependent
/// pair under <c>engine\</c>, and the render helper is a third under
/// <c>render\</c>. Extracting a new ZIP over an old folder replaces all of them;
/// extracting it beside one, or copying just the exe, replaces some. The result
/// is a Control Panel reporting the new version while SAPI keeps loading last
/// month's engine — and the symptom is a bug that was fixed weeks ago still
/// reproducing. Reading the versions back off the files on disk is the only way
/// this window can tell, so it reads them and says when they disagree.</para>
///
/// <para>All of them come from <c>&lt;VstVersion&gt;</c> in
/// <c>Directory.Build.props</c>, so agreeing is the normal case and a mismatch
/// is always worth acting on. Before 2026-08-19 the Windows projects stamped no
/// version at all and this tab reported the .NET default, <c>1.0.0.0</c>, for
/// every release up to and including 0.2.8.</para>
///
/// <para><b>The prose is kept in step with the Linux window's About tab</b>,
/// deliberately: two products out of one repository, and a user who reads one of
/// them should not learn something different from the other. What differs
/// between the two screens is only what is genuinely different — how the engine
/// is hosted, and which GPU providers exist on that platform.</para>
/// </summary>
internal sealed class AboutTab : UserControl
{
    private readonly GdiResourceTracker _gdi = new();
    private readonly WindowsUpdateService _updates;
    private readonly Label _updateStatus;
    private readonly Button _checkBtn;
    private readonly Button _downloadBtn;
    private readonly Button _openReleaseBtn;
    private readonly Button _openFolderBtn;
    private readonly ComboBox _modeBox;
    private readonly ComboBox _intervalBox;
    private readonly CheckBox _prereleaseBox;
    private readonly CheckBox _autoCleanBox;
    private readonly Label _saveNote;
    private readonly Label _hygieneStatus;
    private readonly Button _previewHygieneBtn;
    private readonly Button _runHygieneBtn;

    private UpdateCheckResult? _lastUpdate;
    private string? _downloadedZipPath;
    private string _preservedAutoMode = UpdateModes.Notify;
    private bool _loadingOptions;

    private static readonly (string Mode, string Label)[] ModeChoices =
    [
        (UpdateModes.Notify, "Check automatically and notify"),
        (UpdateModes.Off, "Off (manual checks only)"),
    ];

    private static readonly (int Hours, string Label)[] IntervalChoices =
    [
        (24, "Every day"),
        (72, "Every 3 days"),
        (168, "Every week"),
    ];

    public event Action<UpdateCheckResult>? UpdateChecked;

    public AboutTab(WindowsUpdateService? updates = null)
    {
        _updates = updates ?? new WindowsUpdateService();
        AutoScroll = true;

        string baseDir = Registration.DefaultBaseDir;
        string appVersion = VersionInfo.Own();

        // Relative to the shipped layout that build/pack-zip.ps1 composes. A dev
        // run from bin\ finds none of them and says so, which is correct: those
        // components genuinely are not beside this exe.
        var components = VersionInfo.Components(baseDir);
        string provider = TryReadProvider();

        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            Padding = new Padding(16),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        stack.Controls.Add(new Label
        {
            Text = "VibeSuperTonic Control Panel",
            Font = _gdi.CreateFont(SystemFonts.DefaultFont.FontFamily, 14, FontStyle.Bold),
            AutoSize = true,
        });
        stack.Controls.Add(new Label
        {
            Text = "Reads what you select, out loud, in a neural voice that runs entirely on\r\n"
                 + "this machine. Nothing is sent anywhere.\r\n\r\n"
                 + "It is a SAPI 5 voice, so it speaks through whatever already knows how to\r\n"
                 + "ask Windows for speech — Narrator, a reader, a script. This panel is where\r\n"
                 + "it is configured; it does not have to be open for the voice to work.",
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 12),
        });

        // ---- Updates & File Hygiene group
        _updateStatus = new Label { AutoSize = true, MaximumSize = new Size(760, 0), Text = "Not checked yet." };
        _checkBtn = new Button { Text = "Check for updates", AutoSize = true };
        _downloadBtn = new Button { Text = "Download verified ZIP", AutoSize = true, Visible = false };
        _openReleaseBtn = new Button { Text = "Open release page", AutoSize = true, Visible = false };
        _openFolderBtn = new Button { Text = "Open folder", AutoSize = true, Visible = false };

        _modeBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
        foreach (var (_, label) in ModeChoices) _modeBox.Items.Add(label);

        _intervalBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
        foreach (var (_, label) in IntervalChoices) _intervalBox.Items.Add(label);

        _prereleaseBox = new CheckBox { Text = "Include pre-release builds", AutoSize = true };
        _autoCleanBox = new CheckBox
        {
            Text = "Clean up leftover caches, stale backups, and old update ZIPs automatically after updates",
            AutoSize = true,
        };
        _saveNote = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };

        _hygieneStatus = new Label { AutoSize = true, MaximumSize = new Size(760, 0), Text = "" };
        _previewHygieneBtn = new Button { Text = "Preview cleanup", AutoSize = true };
        _runHygieneBtn = new Button { Text = "Clean up old files", AutoSize = true };

        _checkBtn.Click += async (_, _) => await CheckNowAsync();
        _downloadBtn.Click += async (_, _) => await DownloadNowAsync();
        _openReleaseBtn.Click += (_, _) =>
        {
            if (_lastUpdate?.ReleaseUrl is { Length: > 0 } url)
                UpdateBanner.OpenGitHubUrl(url);
        };
        _openFolderBtn.Click += (_, _) => OpenDownloadedFolder();
        _previewHygieneBtn.Click += (_, _) => RunHygieneUi(dryRun: true);
        _runHygieneBtn.Click += (_, _) => RunHygieneUi(dryRun: false);

        _modeBox.SelectedIndexChanged += (_, _) => SaveUpdateOptions();
        _intervalBox.SelectedIndexChanged += (_, _) => SaveUpdateOptions();
        _prereleaseBox.CheckedChanged += (_, _) => SaveUpdateOptions();
        _autoCleanBox.CheckedChanged += (_, _) => SaveUpdateOptions();

        var updatePanel = BuildUpdatesGroup();
        stack.Controls.Add(updatePanel);

        LoadUpdateOptions();
        if (_updates.CachedSnapshot() is { } cached)
            ShowUpdateResult(cached);

        stack.Controls.Add(new Label { Text = $"Control Panel: {appVersion}", AutoSize = true, Margin = new Padding(0, 10, 0, 0) });

        var mismatched = new List<string>();
        foreach (var (label, path) in components)
        {
            string? version = VersionInfo.OfFile(path);
            stack.Controls.Add(new Label
            {
                Text = $"{label}: {version ?? "(not installed here)"}",
                AutoSize = true,
                // Only a version we could read and that disagrees is a problem. A
                // component that is absent is a different fault, and the Status
                // tab is the place that already diagnoses it properly.
                ForeColor = version is not null && version != appVersion
                    ? Color.FromArgb(176, 0, 0)
                    : SystemColors.ControlText,
            });
            if (version is not null && version != appVersion) mismatched.Add($"{label} is {version}");
        }

        if (mismatched.Count > 0)
        {
            stack.Controls.Add(new Label
            {
                Text = $"These do not match this Control Panel ({appVersion}): {string.Join(", ", mismatched)}.\r\n"
                     + "Your SAPI clients load the engine, not this window — so what you hear comes from the "
                     + "version above, not this one. Extract the release ZIP over this whole folder, then press "
                     + "\"Repair all\" on the Status tab and restart your reader.",
                AutoSize = true,
                MaximumSize = new Size(680, 0),
                ForeColor = Color.FromArgb(176, 0, 0),
                Margin = new Padding(0, 8, 0, 8),
            });
        }

        stack.Controls.Add(new Label { Text = $"BaseDir: {baseDir}", AutoSize = true, Margin = new Padding(0, 8, 0, 0) });
        stack.Controls.Add(new Label { Text = $".NET runtime: {Environment.Version}", AutoSize = true });
        stack.Controls.Add(new Label { Text = $"ONNX runtime: {VersionInfo.OnnxRuntime(AppContext.BaseDirectory)}", AutoSize = true });
        stack.Controls.Add(new Label { Text = $"Execution provider: {provider}", AutoSize = true });
        stack.Controls.Add(new Label
        {
            Text = "\r\nLicences. The program is MIT and ships with polyg2p (Apache-2.0) — zero GPL\r\n"
                 + "dependencies and zero bundled weights. Voice models are downloaded on demand:\r\n"
                 + "Kokoro 82M & Phonon 31M (Apache-2.0), BlueTTS V3 (MIT + Apache-2.0 RenikudPlus),\r\n"
                 + "Phonikud Hebrew (MIT + per-voice dataset licence), and Supertonic 3 (OpenRAIL-M).\r\n"
                 + "See LICENSE-MODELS.txt and LICENSE-POLYG2P.txt beside the program.",
            AutoSize = true,
            UseMnemonic = false,
            Margin = new Padding(0, 4, 0, 4),
        });

        const string ProjectUrl = "https://github.com/Hananel-Hazan/VibeSuperTonic";
        var link = new LinkLabel { Text = ProjectUrl, AutoSize = true, Margin = new Padding(0, 8, 0, 8) };
        link.LinkClicked += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(ProjectUrl) { UseShellExecute = true }); } catch { }
        };
        stack.Controls.Add(link);

        Controls.Add(stack);
    }

    private GroupBox BuildUpdatesGroup()
    {
        var box = new GroupBox
        {
            Text = "Updates & File Hygiene",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(800, 0),
            Padding = new Padding(12, 8, 12, 10),
            Margin = new Padding(0, 0, 0, 8),
        };

        var inner = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };

        inner.Controls.Add(_updateStatus);

        var updButtons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 6, 0, 6),
        };
        updButtons.Controls.Add(_checkBtn);
        updButtons.Controls.Add(_downloadBtn);
        updButtons.Controls.Add(_openReleaseBtn);
        updButtons.Controls.Add(_openFolderBtn);
        inner.Controls.Add(updButtons);

        var optsRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 2, 0, 4),
        };
        optsRow.Controls.Add(new Label { Text = "Updates:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 5, 4, 0) });
        optsRow.Controls.Add(_modeBox);
        optsRow.Controls.Add(new Label { Text = "Frequency:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(12, 5, 4, 0) });
        optsRow.Controls.Add(_intervalBox);
        inner.Controls.Add(optsRow);

        inner.Controls.Add(_prereleaseBox);
        inner.Controls.Add(_autoCleanBox);
        inner.Controls.Add(_saveNote);

        inner.Controls.Add(new Label
        {
            Text = "Storage cleanup",
            Font = _gdi.CreateFont(SystemFonts.DefaultFont, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 2),
        });
        inner.Controls.Add(_hygieneStatus);

        var hygieneButtons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 4, 0, 0),
        };
        hygieneButtons.Controls.Add(_previewHygieneBtn);
        hygieneButtons.Controls.Add(_runHygieneBtn);
        inner.Controls.Add(hygieneButtons);

        box.Controls.Add(inner);
        return box;
    }

    public void ShowUpdateResult(UpdateCheckResult result)
    {
        _lastUpdate = result;
        _updateStatus.Text = result.Ok
            ? (result.StatusMessage ?? $"Running {result.CurrentVersion}.")
            : $"Update check failed: {result.Error}";
        _downloadBtn.Visible = result.Ok && result.UpdateAvailable && result.Asset is { Sha256: { Length: > 0 } };
        _openReleaseBtn.Visible = result.Ok && !string.IsNullOrWhiteSpace(result.ReleaseUrl);
    }

    private void LoadUpdateOptions()
    {
        _loadingOptions = true;
        try
        {
            var opts = EngineSettingsRegistry.Load().Updates ?? new UpdateOptions();
            string mode = opts.EffectiveMode;
            // Preserve "auto" from a Linux-shared portable settings.json when displaying as automatic-notify on Windows.
            _preservedAutoMode = mode == UpdateModes.Auto ? UpdateModes.Auto : UpdateModes.Notify;
            _modeBox.SelectedIndex = mode == UpdateModes.Off ? 1 : 0;

            int intIdx = Array.FindIndex(IntervalChoices, c => c.Hours == opts.EffectiveIntervalHours);
            _intervalBox.SelectedIndex = intIdx >= 0 ? intIdx : 0;

            _prereleaseBox.Checked = opts.IncludePrereleases;
            _autoCleanBox.Checked = opts.AutoCleanupAfterUpdate;
        }
        catch
        {
            _modeBox.SelectedIndex = 0;
            _intervalBox.SelectedIndex = 0;
            _autoCleanBox.Checked = true;
        }
        finally
        {
            _loadingOptions = false;
        }
    }

    private void SaveUpdateOptions()
    {
        if (_loadingOptions) return;
        try
        {
            if (!EngineSettingsRegistry.TryLoadStrict(out var s, out var loadErr) || s is null)
            {
                _saveNote.Text = $"Could not save update preferences: settings.json is invalid ({loadErr}).";
                return;
            }
            var upd = s.Updates?.Clone() ?? new UpdateOptions();
            int mIdx = Math.Clamp(_modeBox.SelectedIndex, 0, ModeChoices.Length - 1);
            int iIdx = Math.Clamp(_intervalBox.SelectedIndex, 0, IntervalChoices.Length - 1);

            string chosenMode = ModeChoices[mIdx].Mode;
            upd.Mode = chosenMode == UpdateModes.Off ? UpdateModes.Off : _preservedAutoMode;
            upd.CheckIntervalHours = IntervalChoices[iIdx].Hours;
            upd.IncludePrereleases = _prereleaseBox.Checked;
            upd.AutoCleanupAfterUpdate = _autoCleanBox.Checked;
            s.Updates = upd;

            EngineSettingsRegistry.Save(s);
            _saveNote.Text = "Update preferences saved.";
        }
        catch (Exception ex)
        {
            _saveNote.Text = $"Could not save update preferences: {ex.Message}";
        }
    }

    private async Task CheckNowAsync()
    {
        _checkBtn.Enabled = false;
        _updateStatus.Text = "Checking GitHub for updates...";
        try
        {
            var result = await Task.Run(() => _updates.CheckAsync(force: true));
            if (IsDisposed) return;
            ShowUpdateResult(result);
            UpdateChecked?.Invoke(result);
        }
        catch (Exception ex)
        {
            if (!IsDisposed) _updateStatus.Text = $"Update check failed: {ex.Message}";
        }
        finally
        {
            if (!IsDisposed) _checkBtn.Enabled = true;
        }
    }

    private async Task DownloadNowAsync()
    {
        if (_lastUpdate?.Asset is not { } asset) return;
        _downloadBtn.Enabled = false;
        _checkBtn.Enabled = false;
        _updateStatus.Text = $"Downloading {asset.Name}...";
        try
        {
            var progress = new Progress<UpdateProgress>(p =>
            {
                if (IsDisposed) return;
                if (p.Message is { Length: > 0 } msg) _updateStatus.Text = msg;
                else if (p.BytesTotal > 0)
                {
                    double pct = 100.0 * p.BytesReceived / p.BytesTotal;
                    _updateStatus.Text = $"Downloading {asset.Name}: {p.BytesReceived / (1024.0 * 1024.0):F1} / {p.BytesTotal / (1024.0 * 1024.0):F1} MB ({pct:F0}%)";
                }
            });

            var (ok, zipPath, error) = await Task.Run(() => _updates.DownloadVerifiedZipAsync(asset, progress));
            if (IsDisposed) return;
            if (ok && !string.IsNullOrWhiteSpace(zipPath))
            {
                _downloadedZipPath = zipPath;
                _updateStatus.Text = $"Verified and saved to {zipPath}. Close any SAPI readers, extract over this folder, and press \"Repair all\" if needed.";
                _openFolderBtn.Visible = true;
            }
            else
            {
                _updateStatus.Text = $"Download failed: {error ?? "unknown error"}";
            }
        }
        finally
        {
            if (!IsDisposed)
            {
                _downloadBtn.Enabled = true;
                _checkBtn.Enabled = true;
            }
        }
    }

    private void RunHygieneUi(bool dryRun)
    {
        try
        {
            HygieneReport r = _updates.RunHygiene(dryRun);
            _hygieneStatus.Text = r.Items.Count == 0
                ? r.Summary
                : r.Summary + Environment.NewLine
                  + string.Join(Environment.NewLine, r.Items.Take(8).Select(i => $"• {Path.GetFileName(i.Path)} ({i.Reason})"))
                  + (r.Items.Count > 8 ? $"{Environment.NewLine}• …and {r.Items.Count - 8} more" : "");
        }
        catch (Exception ex)
        {
            _hygieneStatus.Text = $"Cleanup failed: {ex.Message}";
        }
    }

    private void OpenDownloadedFolder() => UpdateBanner.OpenFolderSelecting(_downloadedZipPath);

    /// <summary>
    /// What the ENGINE will ask ONNX Runtime for on its next load, from the same
    /// registry the Advanced tab writes.
    ///
    /// <para>Deliberately phrased as a setting rather than as an outcome: a SAPI
    /// engine is loaded by its host, this panel is a different process, and
    /// DirectML can fail over to the CPU at load time without anything here
    /// knowing. Reporting "DirectML" as though it were a live fact would be a
    /// panel claiming something it cannot see — the engine's own log is where
    /// the outcome is recorded.</para>
    /// </summary>
    private static string TryReadProvider()
    {
        try
        {
            var s = EngineSettingsRegistry.Load();
            return s.UseDirectML
                ? $"DirectML (device {s.DirectMLDeviceId}) when available, CPU otherwise"
                : "CPU";
        }
        catch
        {
            return "(settings unreadable)";
        }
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
