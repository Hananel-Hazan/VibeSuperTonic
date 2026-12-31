using System.Diagnostics;
using System.Windows.Forms;
using VibeSuperTonic.Launcher.Integrity;
using VibeSuperTonic.Launcher.Ui.Controls;

namespace VibeSuperTonic.Launcher.Ui;

internal sealed class AdvancedTab : UserControl
{
    private readonly GdiResourceTracker _gdi = new();
    private readonly NumericUpDown _maxChunk, _minChunk, _interChunkSilence, _onnxThreads, _onnxInterOpThreads;
    private readonly NumericUpDown _synthSilence, _rateClamp, _tailSilence;
    private readonly NumericUpDown _maxResidentMb, _idleUnloadSec, _maxOptCacheMb;
    private readonly CheckBox _useDirectML;
    private readonly CheckBox _gpuOnBattery;
    private readonly Button _save, _reset;
    private readonly TextBox _dataDirOverride;
    private readonly Label _dataDirResolved;
    private readonly Button _dataDirBrowse, _dataDirReset, _dataDirOpen, _dataDirApply;

    public AdvancedTab()
    {
        AutoScroll = true;

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            Padding = new Padding(8),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        int row = 0;
        _maxChunk          = AddNumeric(grid, row++, "Max chunk chars",          80,  400, 1,
            "Streaming chunk size. Larger = fewer model invocations (less overhead) but higher per-chunk latency.");
        _minChunk          = AddNumeric(grid, row++, "Min chunk chars",          40,  200, 1,
            "Below this, the chunker merges with neighbors so tiny sentences don't trigger their own model run.");
        _interChunkSilence = AddNumeric(grid, row++, "Inter-chunk silence (ms)",  0,  500, 10,
            "Audible pause between streamed chunks. Lower = tighter playback, higher = more breathing room.");
        _synthSilence      = AddNumeric(grid, row++, "Synthesis silence (s)",     0,  10,  1,
            "Silence the model itself inserts where it splits a chunk. It splits only chunks longer " +
            "than 300 characters, so this is heard only with Max chunk chars above 300.");
        _synthSilence.DecimalPlaces = 1; _synthSilence.Increment = 0.1m; _synthSilence.Maximum = 1.0m; _synthSilence.Minimum = 0;
        _rateClamp         = AddNumeric(grid, row++, "Rate clamp ceiling",        11, 15, 1,
            "Hard upper limit on the speed sent to the model; time-stretch does the rest of a fast rate. 1.05 by default: " +
            "above about 1.1 the model loses the first and last words of very short sentences, and above ~1.34× it drops syllables.");
        _rateClamp.DecimalPlaces = 2; _rateClamp.Increment = 0.05m; _rateClamp.Minimum = 1.05m; _rateClamp.Maximum = 1.50m;
        _onnxThreads       = AddNumeric(grid, row++, "ONNX intra-op threads (0 = measured)",   0,  64, 1,
            "Threads ORT uses inside a single op (e.g. inside one matmul).\n\n" +
            "0 means \"use what this machine measured about itself\" — Benchmark → This machine — " +
            "and falls back to ONNX Runtime's own pick if it has never been measured.\n\n" +
            "Any other value is yours and wins over the measurement.\n\n" +
            "Worth knowing before you type one: the cost curve is not monotonic. Measured on a " +
            "20-thread i7-12800H, the RTF ran 0.45 at 1 thread, 0.30 at 2, 0.32 at 3, 0.41 at 4, " +
            "0.22 at 6 and 0.27 at 8 — while ORT's own pick spent 13.2 cores to manage 0.35. " +
            "Six threads won, using a third of the machine. No formula over a core count produces " +
            "that shape, which is why there is a button that measures yours.");
        _onnxInterOpThreads = AddNumeric(grid, row++, "ONNX inter-op threads",   1,  16, 1,
            "Threads ORT uses across ops. We run one model at a time, so 1 is correct for almost everyone. Raising it adds scheduler overhead with no benefit for our pipeline.");
        _tailSilence       = AddNumeric(grid, row++, "Tail silence (ms, -1 = auto)", -1, 2000, 10,
            "Silence written after each utterance so the sound card's buffer finishes in silence " +
            "rather than in the last word.\n\n" +
            "-1 scales it to the utterance: a tenth of its length, between 150 and 700 ms. " +
            "Raise it if a reader clips the end of short items; lower it for snappier key echo.");
        _maxResidentMb     = AddNumeric(grid, row++, "Max resident models (MB)", 256, 16384, 128,
            "RAM budget for keeping multiple engines loaded simultaneously on 64-bit hosts (default 2560 MB). " +
            "32-bit SAPI hosts always enforce single-active-engine eviction under 750 MB.");
        _idleUnloadSec     = AddNumeric(grid, row++, "Idle model unload (sec, 0 = off)", 0, 86400, 30,
            "Unload inactive ONNX engines after this many idle seconds to release RAM (default 300 s; 0 disables).");
        _maxOptCacheMb     = AddNumeric(grid, row++, "Max ORT opt cache (MB, 0 = off)", 0, 4096, 64,
            "On-disk cache budget under models\\.optcache\\ for optimised ONNX graphs (default 1536 MB).");

        // GPU toggle row — adapter picker removed because DirectML's device_id
        // mapping doesn't reliably match any DXGI enumeration on all systems.
        // To control which GPU is used, configure Windows Settings → System →
        // Display → Graphics → "Add an app" → VibeSuperTonic.exe → "High
        // performance" (uses dGPU) or "Power saving" (uses iGPU).
        grid.Controls.Add(new Label { Text = "Use DirectML (GPU)", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, row);
        var gpuPanel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, FlowDirection = FlowDirection.LeftToRight };
        _useDirectML = new CheckBox { Text = "On", AutoSize = true, Margin = new Padding(0, 4, 8, 0) };
        var dmlTip = _gdi.CreateToolTip();
        dmlTip.SetToolTip(_useDirectML, "When checked, the engine offloads inference to the GPU via DirectML (Direct3D 12).\n" +
            "Falls back to CPU automatically if DirectML init fails.\n\n" +
            "To choose between iGPU and dGPU on a laptop, use Windows Settings:\n" +
            "  Settings → System → Display → Graphics → Add VibeSuperTonic.exe →\n" +
            "  pick 'High performance' (uses dGPU) or 'Power saving' (uses iGPU).");
        gpuPanel.Controls.Add(_useDirectML);
        gpuPanel.Controls.Add(new Label
        {
            Text = "Use Windows → Graphics Settings to pick which GPU.",
            AutoSize = true,
            Margin = new Padding(12, 8, 0, 0),
            ForeColor = Color.DimGray,
        });
        grid.Controls.Add(gpuPanel, 1, row);
        row++;

        grid.Controls.Add(new Label { Text = "Keep GPU on battery", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, row);
        _gpuOnBattery = new CheckBox { Text = "On", AutoSize = true, Margin = new Padding(0, 4, 8, 0) };
        dmlTip.SetToolTip(_gpuOnBattery, "Off (the default): when the laptop is unplugged, the engine runs on the CPU instead of DirectML.\n" +
            "The CPU path is several times faster than real time, and a GPU on battery costs far more charge.\n\n" +
            "Checked: keep using DirectML on battery.\n\n" +
            "Read when a speech session starts, not continuously: unplugging during a session takes effect\n" +
            "the next time a program starts speaking. If Windows cannot tell, nothing changes.");
        grid.Controls.Add(_gpuOnBattery, 1, row);
        row++;

        var info = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            MaximumSize = new Size(980, 0),
            Padding = new Padding(8, 6, 8, 6),
            BackColor = Color.FromArgb(255, 247, 220),
            Text = "These knobs affect engine performance. Defaults are tuned for general use; change only if you know what you want. Reset returns everything (Tier A and B) to factory defaults.\n\n" +
                "IMPORTANT: GPU and ONNX-thread changes take effect on the next engine load. To apply, you MUST close every program currently using the engine — every SAPI client (Lingoes, Balabolka, NVDA, …) AND this Control Panel itself if you've used the Benchmark tab. Then re-open them.",
        };

        // ─── Data folder ─────────────────────────────────────────────────────
        // VibeSuperTonic is portable: settings.json, engine.log, and per-PID
        // session telemetry all live under a single data folder. Default sits
        // next to the .exe so a USB-stick install travels with its state. The
        // override accepts env vars (%LOCALAPPDATA%\VibeSuperTonic), absolute
        // paths, and relative paths (anchored at the program directory).
        var dataDirBox = new GroupBox
        {
            Text = "Data folder (logs, sessions, settings)",
            Dock = DockStyle.Top,
            Padding = new Padding(8, 18, 8, 8),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        var dataDirGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(0),
        };
        dataDirGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dataDirGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        dataDirGrid.Controls.Add(new Label { Text = "Override path", AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, 0);
        var overridePanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0),
        };
        overridePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        overridePanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        overridePanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        overridePanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _dataDirOverride = new TextBox
        {
            Dock = DockStyle.Fill,
            PlaceholderText = "(empty = default: <program folder>\\data)",
        };
        var dirTip = _gdi.CreateToolTip();
        dirTip.SetToolTip(_dataDirOverride,
            "Where VibeSuperTonic writes logs, telemetry, and settings.\n\n" +
            "Accepts:\n" +
            "  • A relative path (data, ..\\shared) — resolved against the program folder\n" +
            "  • An absolute path (D:\\portable-data)\n" +
            "  • Environment variables (%LOCALAPPDATA%\\VibeSuperTonic)\n\n" +
            "Leave empty to use the default (<program folder>\\data).\n\n" +
            "After changing, click Apply. Already-loaded engine instances\n" +
            "(SAPI clients) will pick up the new location on their next reload —\n" +
            "easiest is to close them and reopen.");
        _dataDirBrowse = new Button { Text = "Browse…", AutoSize = true, Margin = new Padding(4, 0, 0, 0) };
        _dataDirReset  = new Button { Text = "Default", AutoSize = true, Margin = new Padding(4, 0, 0, 0) };
        _dataDirApply  = new Button { Text = "Apply",   AutoSize = true, Margin = new Padding(4, 0, 0, 0) };
        _dataDirBrowse.Click += (_, _) => OnBrowseDataDir();
        _dataDirReset.Click  += (_, _) => { _dataDirOverride.Text = ""; UpdateResolvedLabel(); };
        _dataDirApply.Click  += (_, _) => OnApplyDataDir();
        _dataDirOverride.TextChanged += (_, _) => UpdateResolvedLabel();
        overridePanel.Controls.Add(_dataDirOverride, 0, 0);
        overridePanel.Controls.Add(_dataDirBrowse, 1, 0);
        overridePanel.Controls.Add(_dataDirReset,  2, 0);
        overridePanel.Controls.Add(_dataDirApply,  3, 0);
        dataDirGrid.Controls.Add(overridePanel, 1, 0);

        dataDirGrid.Controls.Add(new Label { Text = "Resolves to", AutoSize = true, Margin = new Padding(0, 8, 12, 0), ForeColor = Color.Gray }, 0, 1);
        _dataDirResolved = new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            AutoSize = false,
            Margin = new Padding(0, 6, 8, 0),
            Font = _gdi.CreateFont(FontFamily.GenericMonospace, 9f),
        };
        var resolvedPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0),
        };
        resolvedPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        resolvedPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        resolvedPanel.Controls.Add(_dataDirResolved, 0, 0);
        _dataDirOpen = new Button { Text = "Open", AutoSize = true, Dock = DockStyle.Right, Margin = new Padding(8, 2, 0, 2) };
        _dataDirOpen.Click += (_, _) => OnOpenDataDir();
        resolvedPanel.Controls.Add(_dataDirOpen, 1, 0);
        dataDirGrid.Controls.Add(resolvedPanel, 1, 1);

        dataDirBox.Controls.Add(dataDirGrid);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new Padding(8),
        };
        _save  = new Button { Text = "Save", AutoSize = true };
        _reset = new Button { Text = "Reset all to defaults", AutoSize = true };
        _save.Click  += (_, _) => Save();
        _reset.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Reset every engine knob to factory defaults?", "Reset",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
            {
                EngineSettingsRegistry.ResetToDefaults();
                Load();
            }
        };
        buttons.Controls.Add(_save);
        buttons.Controls.Add(_reset);

        // Danger zone — destructive action moved out of About tab.
        var dangerBox = new GroupBox
        {
            Text = "Danger zone",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 16, 8, 8),
            ForeColor = Color.Firebrick,
        };
        var unregister = new Button
        {
            Text = "Unregister VibeSuperTonic (removes all voices, requires UAC)",
            AutoSize = true,
            ForeColor = Color.Firebrick,
            Margin = new Padding(0),
        };
        unregister.Click += async (_, _) =>
        {
            if (MessageBox.Show(this,
                    "Remove all SAPI voices and registry entries?\n\nYou can re-register later by relaunching VibeSuperTonic.exe and clicking Repair on the Status tab.",
                    "Unregister VibeSuperTonic",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            unregister.Enabled = false;
            int rc;
            try { rc = await Task.Run(() => Registration.Unregister()); }
            finally { unregister.Enabled = true; }
            if (rc == 0)
                MessageBox.Show(this, "Unregister complete.", "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else if (rc == 5)
                MessageBox.Show(this, "Unregister cancelled (administrator prompt was declined). HKLM voice tokens remain registered.", "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else
                MessageBox.Show(this, $"Unregister did not complete cleanly (exit code {rc}).", "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        dangerBox.Controls.Add(unregister);

        Controls.Add(dangerBox);
        Controls.Add(buttons);
        Controls.Add(dataDirBox);
        Controls.Add(grid);
        Controls.Add(info);
        SizeChanged += (_, _) =>
        {
            if (Width > 32)
                info.MaximumSize = new Size(Math.Max(320, Width - 24), 0);
        };
        Load();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _gdi.Dispose();
        }
    }

    /// <summary>
    /// Resolve and display the effective data folder for the current override
    /// text — runs every keystroke so the user sees what their entry expands
    /// to before clicking Apply.
    /// </summary>
    private void UpdateResolvedLabel()
    {
        try
        {
            string raw = _dataDirOverride.Text;
            string resolved = DataPaths.ResolveDataDir(raw, DataPaths.BaseDir);
            _dataDirResolved.Text = resolved;
        }
        catch (Exception ex)
        {
            _dataDirResolved.Text = "(invalid path: " + ex.Message + ")";
        }
    }

    private void OnBrowseDataDir()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Pick a folder for VibeSuperTonic logs, sessions, and settings.",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            InitialDirectory = Directory.Exists(DataPaths.DataDir) ? DataPaths.DataDir : DataPaths.BaseDir,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _dataDirOverride.Text = dlg.SelectedPath;
    }

    private void OnApplyDataDir()
    {
        string raw = _dataDirOverride.Text.Trim();
        string targetDir;
        try { targetDir = DataPaths.ResolveDataDir(raw, DataPaths.BaseDir); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"That path can't be resolved:\n\n{ex.Message}",
                "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Try to ensure we can actually write there before committing the override.
        // If we don't probe, a typo'd path silently breaks logging + telemetry.
        try { Directory.CreateDirectory(targetDir); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't create the target folder:\n\n{ex.Message}",
                "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            string probe = Path.Combine(targetDir, ".write-probe");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The target folder isn't writable:\n\n{ex.Message}",
                "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Snapshot the current settings under the OLD location, persist the
        // override, then re-save the settings under the NEW location so the
        // user keeps their tunings when they move the data folder.
        EngineSettings settings;
        try { settings = EngineSettingsRegistry.Load(); } catch { settings = new EngineSettings(); }

        DataPaths.SetDataDirOverride(string.IsNullOrWhiteSpace(raw) ? null : raw);

        try { EngineSettingsRegistry.Save(settings); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Settings saved location updated, but writing settings.json failed:\n\n{ex.Message}",
                "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        MessageBox.Show(this,
            $"Data folder set to:\n  {targetDir}\n\n" +
            "New logs and session telemetry will appear here. Already-loaded SAPI " +
            "engine instances pick up the new location on their next reload — close " +
            "and reopen any SAPI clients to see them in the Monitor tab again.",
            "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OnOpenDataDir()
    {
        string dir = DataPaths.DataDir;
        try { Directory.CreateDirectory(dir); } catch { }
        try { Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true }); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't open the folder:\n\n{ex.Message}",
                "VibeSuperTonic", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private NumericUpDown AddNumeric(TableLayoutPanel grid, int row, string title, int min, int max, int step, string? helpText = null)
    {
        grid.Controls.Add(new Label { Text = title, AutoSize = true, Margin = new Padding(0, 8, 12, 0) }, 0, row);
        var nud = new NumericUpDown { Minimum = min, Maximum = max, Increment = step, Width = 120 };
        if (!string.IsNullOrEmpty(helpText))
        {
            var tip = _gdi.CreateToolTip();
            tip.SetToolTip(nud, helpText);
        }
        grid.Controls.Add(nud, 1, row);
        return nud;
    }

    private new void Load()
    {
        var s = EngineSettingsRegistry.Load();
        _maxChunk.Value          = Clamp(s.MaxChunkChars, _maxChunk);
        _minChunk.Value          = Clamp(s.MinChunkChars, _minChunk);
        _interChunkSilence.Value = Clamp(s.InterChunkSilenceMs, _interChunkSilence);
        _synthSilence.Value      = (decimal)Math.Clamp(s.SynthesisSilenceSec, 0f, 1f);
        _rateClamp.Value         = (decimal)Math.Clamp(s.RateClampCeiling, 1.05f, 1.50f);
        _onnxThreads.Value       = Clamp(s.OnnxThreads, _onnxThreads);
        _onnxInterOpThreads.Value = Clamp(s.OnnxInterOpThreads, _onnxInterOpThreads);
        _tailSilence.Value       = Clamp(s.TailSilenceMs < 0 ? -1 : s.TailSilenceMs, _tailSilence);
        _maxResidentMb.Value     = Clamp(s.MaxResidentModelMb ?? (Environment.Is64BitProcess ? 2560 : 750), _maxResidentMb);
        _idleUnloadSec.Value     = Clamp(s.IdleUnloadSeconds ?? 300, _idleUnloadSec);
        _maxOptCacheMb.Value     = Clamp(s.MaxOptCacheMb ?? 1536, _maxOptCacheMb);
        _useDirectML.Checked     = s.UseDirectML;
        _gpuOnBattery.Checked    = s.GpuOnBattery;
        _dataDirOverride.Text    = DataPaths.RawDataDirOverride ?? "";
        UpdateResolvedLabel();
    }

    private static decimal Clamp(int v, NumericUpDown nud) => Math.Min(nud.Maximum, Math.Max(nud.Minimum, v));

    private void Save()
    {
        var s = EngineSettingsRegistry.Load();
        s.MaxChunkChars       = (int)_maxChunk.Value;
        s.MinChunkChars       = (int)_minChunk.Value;
        s.InterChunkSilenceMs = (int)_interChunkSilence.Value;
        s.SynthesisSilenceSec = (float)_synthSilence.Value;
        s.RateClampCeiling    = (float)_rateClamp.Value;
        s.OnnxThreads         = (int)_onnxThreads.Value;
        s.OnnxInterOpThreads  = (int)_onnxInterOpThreads.Value;
        s.TailSilenceMs       = (int)_tailSilence.Value;
        s.MaxResidentModelMb  = (int)_maxResidentMb.Value;
        s.IdleUnloadSeconds   = (int)_idleUnloadSec.Value;
        s.MaxOptCacheMb       = (int)_maxOptCacheMb.Value;
        s.UseDirectML         = _useDirectML.Checked;
        s.GpuOnBattery        = _gpuOnBattery.Checked;
        // DirectMLDeviceId left as-is in registry; user controls GPU selection
        // via Windows Settings → Graphics now (the in-app picker was unreliable).
        EngineSettingsRegistry.Save(s);
    }
}
