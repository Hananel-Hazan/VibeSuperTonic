using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Launcher;

/// <summary>
/// Who can use the voices once registered. Review item 11, decided 2026-11-09:
/// the installer asks, and the default is the user who runs it.
///
/// <para>The voice tokens are in HKLM either way. Measured 2026-11-20 on
/// Windows 10 LTSC 2021: a token copied to HKCU\…\Speech\Voices\Tokens is
/// listed by neither SpVoice (x64, x86) nor System.Speech, so a voice that is
/// visible at all is visible to every account. What the scope decides is where
/// the engine's COM class and BaseDir go: HKCU for this user, HKLM as well for
/// all users — and an account that finds the voice but not the class gets a
/// voice that is listed and silent.</para>
/// </summary>
internal enum RegistrationScope { CurrentUser, AllUsers }

/// <summary>
/// All Windows registry / SAPI registration logic. Extracted from the original
/// Program.cs so both CLI flags (--register, --unregister) and the GUI Status
/// tab's "Repair" button call the same code.
/// </summary>
internal static class Registration
{
    public sealed record State(
        string BaseDir,
        string X64ComHostPath,
        string X86ComHostPath,
        bool X86ComHostExists,
        bool X64RuntimeInstalled,
        bool X86RuntimeInstalled,
        bool X86Available,
        bool TokensComplete,
        bool ClsidX64Correct,
        bool ClsidX86Correct,
        bool BaseDirRecorded,
        bool X86TokensPresent,
        bool ClsidX86Registered,
        int ExpectedVoiceCount = 10)
    {
        public bool Sapi32BitWorks => X86TokensPresent && ClsidX86Registered;
    }

    public static string DefaultBaseDir => AppContext.BaseDirectory.TrimEnd('\\');

    public static string X64ComHostPathFor(string baseDir) =>
        Path.Combine(baseDir, "engine", "x64", "VibeSuperTonic.Engine.comhost.dll");

    public static string X86ComHostPathFor(string baseDir) =>
        Path.Combine(baseDir, "engine", "x86", "VibeSuperTonic.Engine.comhost.dll");

    /// <summary>
    /// Whether a 32-bit SAPI host can load the engine. See <see cref="DotNetRuntime"/>
    /// — this used to test for <c>dotnet.exe</c> under Program Files (x86), which
    /// any .NET install of any version satisfied.
    /// </summary>
    public static bool X86RuntimeInstalled() => DotNetRuntime.IsInstalled(DotNetRuntime.Arch.X86);

    public static bool X64RuntimeInstalled() => DotNetRuntime.IsInstalled(DotNetRuntime.Arch.X64);

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static State Inspect(string? baseDirOverride = null)
    {
        string baseDir = baseDirOverride ?? DefaultBaseDir;
        string x64 = X64ComHostPathFor(baseDir);
        string x86 = X86ComHostPathFor(baseDir);
        bool x86Exists = File.Exists(x86);
        bool x86Rt = X86RuntimeInstalled();
        bool x86Avail = x86Exists && x86Rt;
        var expectedVoices = Voices.ForRegistration(baseDir);
        return new State(
            baseDir,
            x64,
            x86,
            x86Exists,
            X64RuntimeInstalled(),
            x86Rt,
            x86Avail,
            AllVoiceTokensCurrent(includeX86: x86Avail, expectedVoices),
            ClsidPathMatches(RegistryView.Registry64, x64),
            !x86Avail || ClsidPathMatches(RegistryView.Registry32, x86),
            PathsEqual(BaseDirRecorded(), baseDir),
            // Both asked unconditionally, so the Status tab can report what a
            // 32-bit client actually sees rather than what we intended it to see.
            VoiceTokensCurrentInView(RegistryView.Registry32, expectedVoices),
            ClsidPathMatches(RegistryView.Registry32, x86),
            expectedVoices.Count);
    }

    private static bool PathsEqual(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            string na = Path.GetFullPath(a.Trim()).TrimEnd('\\', '/');
            string nb = Path.GetFullPath(b.Trim()).TrimEnd('\\', '/');
            return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a.Trim().TrimEnd('\\', '/'), b.Trim().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// How the window asks "this user or all users". Set by the Control Panel;
    /// null on the command line, where <c>--all-users</c> and <c>--this-user</c>
    /// say it instead. Returns null when the user cancels.
    /// </summary>
    public static Func<RegistrationScope?>? AskScope { get; set; }

    /// <summary>
    /// The scope already on this machine: all users when the engine class is in
    /// HKLM, this user when it is only in HKCU, null when it is in neither.
    /// </summary>
    public static RegistrationScope? RegisteredScope()
    {
        if (HklmClsidExists()) return RegistrationScope.AllUsers;
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var k = baseKey.OpenSubKey($@"SOFTWARE\Classes\CLSID\{Voices.EngineClsid}");
        return k is null ? null : RegistrationScope.CurrentUser;
    }

    private static readonly object _batchGate = new();
    private static int _batchDepth;
    private static bool _batchPendingRegister;
    private static RegistrationScope? _batchScope;
    private static Action<string>? _batchLog;

    internal static Func<Action<string>?, bool, RegistrationScope?, int>? RegisterHandlerForTest { get; set; }

    internal sealed class BatchScope : IDisposable
    {
        private int _completed;

        public int Complete()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
                return 0;
            return EndBatchInternal();
        }

        public void Dispose() => Complete();
    }

    /// <summary>
    /// Begins a registration batch. Any calls to <see cref="Register"/> while a batch
    /// is active are coalesced so HKLM/UAC elevation runs at most once when the
    /// outermost batch completes.
    /// </summary>
    public static BatchScope BeginBatch(Action<string>? log = null)
    {
        lock (_batchGate)
        {
            _batchDepth++;
            if (log is not null) _batchLog = log;
        }
        return new BatchScope();
    }

    public static int RunCoalesced(Action action, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var scope = BeginBatch(log);
        action();
        return scope.Complete();
    }

    public static async Task<int> RunCoalescedAsync(Func<Task> action, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var scope = BeginBatch(log);
        await action().ConfigureAwait(false);
        return scope.Complete();
    }

    private static int EndBatchInternal()
    {
        bool shouldRun = false;
        RegistrationScope? scopeToRun = null;
        Action<string>? logToUse = null;
        lock (_batchGate)
        {
            if (_batchDepth <= 0) return 0;
            _batchDepth--;
            if (_batchDepth == 0)
            {
                shouldRun = _batchPendingRegister;
                scopeToRun = _batchScope;
                logToUse = _batchLog;
                _batchPendingRegister = false;
                _batchScope = null;
                _batchLog = null;
            }
        }
        if (!shouldRun) return 0;
        return ExecuteRegister(logToUse, elevatedChild: false, scopeToRun);
    }

    /// <summary>
    /// Performs a full register pass. Returns 0 on success, 5 when the user
    /// declined the UAC prompt or the scope question.
    ///
    /// <para><paramref name="scope"/> null keeps the scope already registered,
    /// and when there is none asks through <see cref="AskScope"/> — or, with no
    /// one to ask, takes this user. Elevation is needed for the HKLM voice
    /// tokens (either scope) and for the HKLM class (all users); this relaunches
    /// elevated for whichever is out of date.</para>
    /// </summary>
    public static int Register(Action<string>? log = null, bool elevatedChild = false, RegistrationScope? scope = null)
    {
        if (!elevatedChild)
        {
            lock (_batchGate)
            {
                if (_batchDepth > 0)
                {
                    _batchPendingRegister = true;
                    if (scope is not null) _batchScope = scope;
                    if (log is not null) _batchLog = log;
                    return 0;
                }
            }
        }
        return ExecuteRegister(log, elevatedChild, scope);
    }

    private static int ExecuteRegister(Action<string>? log, bool elevatedChild, RegistrationScope? scope)
    {
        if (RegisterHandlerForTest is { } testHandler)
            return testHandler(log, elevatedChild, scope);

        log ??= _ => { };
        var s = Inspect();
        if (!File.Exists(s.X64ComHostPath))
        {
            log($"x64 comhost not found: {s.X64ComHostPath}");
            return 2;
        }

        if (scope is null)
        {
            scope = RegisteredScope();
            if (scope is null && !elevatedChild && AskScope is not null)
            {
                scope = AskScope();
                if (scope is null) { log("Registration cancelled."); return 5; }
            }
            scope ??= RegistrationScope.CurrentUser;
        }
        bool allUsers = scope == RegistrationScope.AllUsers;
        string scopeFlag = allUsers ? "--all-users" : "--this-user";

        bool hklmClassCurrent = HklmClassCurrent(s);
        // HKLM work: the tokens, always; the class, to write it (all users) or to
        // take it away (this user, after an all-users install).
        bool needHklm = !s.TokensComplete || (allUsers ? !hklmClassCurrent : HklmClsidExists());
        bool hklmDoneByChild = false;
        if (needHklm && !IsElevated())
        {
            log(allUsers
                ? "Registering for all users needs administrator rights — relaunching elevated (UAC)..."
                : !s.TokensComplete
                    ? "HKLM voice tokens need refresh — relaunching elevated (UAC)..."
                    : "Removing the all-users registration needs administrator rights — relaunching elevated (UAC)...");
            int rc = RelaunchElevated("--register", scopeFlag, "--elevated");
            if (rc != 0) return rc;
            // The elevated child did the HKLM work. Its HKCU is not necessarily
            // ours: on a standard account the UAC prompt takes an administrator's
            // password, and the child then runs as that administrator, writing
            // the engine class and BaseDir into the administrator's HKCU. Write
            // this account's own below, or a "this user" install leaves the user
            // who ran it with voices that are listed and silent.
            hklmDoneByChild = true;
        }

        var expectedVoices = Voices.ForRegistration(s.BaseDir);

        if (!hklmDoneByChild && !s.TokensComplete)
        {
            CleanLegacyTokens();
            PruneStaleVoiceTokens(expectedVoices, includeX86: s.X86Available);
            WriteAllVoiceTokens(s.BaseDir, expectedVoices, includeX86: s.X86Available);
            log($"Wrote {expectedVoices.Count} voice token(s) to HKLM (SAPI5+OneCore, x86 mirror: {(s.X86Available ? "yes" : "skipped")}).");
        }

        if (hklmDoneByChild)
        {
            // The HKLM class, BaseDir and tokens were the child's; it logged them.
        }
        else if (allUsers)
        {
            WriteClsid(RegistryHive.LocalMachine, RegistryView.Registry64, s.X64ComHostPath);
            if (s.X86Available) WriteClsid(RegistryHive.LocalMachine, RegistryView.Registry32, s.X86ComHostPath);
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var k = baseKey.CreateSubKey(@"SOFTWARE\VibeSuperTonic", writable: true);
                k.SetValue("BaseDir", s.BaseDir, RegistryValueKind.String);
            }
            log($"Engine class and BaseDir written to HKLM: every account on this PC can use the voices.");
        }
        else if (HklmClsidExists())
        {
            RemoveHklmClass();
            log("Removed the all-users engine class from HKLM: only this account can use the voices now.");
        }

        // Emit the user-profile warning in the visible parent process too (not only
        // inside a UAC-elevated child whose console closes immediately, #142).
        if (allUsers && !elevatedChild)
        {
            string profiles = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "";
            if (profiles.Length > 0 && s.BaseDir.StartsWith(profiles + "\\", StringComparison.OrdinalIgnoreCase))
            {
                log($"WARNING: {s.BaseDir} is inside a user profile, which other accounts");
                log("         usually cannot read. Their voices will be listed and silent.");
                log("         Move the folder somewhere every account can read (for example");
                log("         C:\\VibeSuperTonic), run VibeSuperTonic.exe there, and Repair all.");
            }
        }

        WriteClsid(RegistryHive.CurrentUser, RegistryView.Registry64, s.X64ComHostPath);
        if (s.X86Available) WriteClsid(RegistryHive.CurrentUser, RegistryView.Registry32, s.X86ComHostPath);
        WriteHkcuSettings(s.BaseDir);

        log($"VibeSuperTonic registered ({expectedVoices.Count} voice(s)) for {(allUsers ? "all users" : "this user only")}.");
        log($"  HKCU CLSID x64 : {s.X64ComHostPath}");
        log($"  HKCU CLSID x86 : {(s.X86Available ? s.X86ComHostPath : "(skipped)")}");
        log($"  HKCU BaseDir   : {s.BaseDir}");
        if (s.X86ComHostExists && !s.X86RuntimeInstalled)
        {
            log("");
            log($"WARNING: the 32-bit .NET {DotNetRuntime.RequiredMajor} runtime is missing ({DotNetRuntime.Describe(DotNetRuntime.Arch.X86)}).");
            log("         32-bit SAPI clients — Balabolka, Lingoes, NVDA and most older");
            log("         readers — will NOT list the VibeSuperTonic voices at all. This is");
            log("         not a partial degradation: nothing was registered for 32-bit, so");
            log("         those programs show no VibeSuperTonic entries whatsoever.");
            log("         64-bit clients are unaffected.");
            log("");
            log($"         Fix:  {DotNetRuntime.WingetCommand(DotNetRuntime.Arch.X86)}");
            log($"         or:   {DotNetRuntime.DownloadUrl}  (x86 Runtime)");
            log("         Then re-run this program to finish registration.");
        }
        return 0;
    }

    public static int Unregister(Action<string>? log = null, bool elevatedChild = false)
    {
        log ??= _ => { };
        CleanHkcu(RegistryView.Registry64);
        CleanHkcu(RegistryView.Registry32);
        DeleteSubKeyTree(RegistryHive.CurrentUser, RegistryView.Default, @"SOFTWARE\VibeSuperTonic");
        log("Removed HKCU entries.");

        if (AnyHklmTokenExists() || HklmClsidExists())
        {
            if (!IsElevated())
            {
                log("HKLM tokens present; relaunching elevated...");
                return RelaunchElevated("--unregister", "--elevated");
            }
            if (HklmClsidExists())
            {
                RemoveHklmClass();
                log("Removed the all-users engine class and BaseDir from HKLM.");
            }
            int removedTokens = RemoveAllOwnedHklmTokens();
            log($"Removed {removedTokens} HKLM voice token entry(ies) across SAPI5 + OneCore (x64 + x86).");
        }
        return 0;
    }

    public static int RelaunchElevated(params string[] args)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine executable path");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = true,
            Verb = "runas",
            Arguments = string.Join(' ', args.Select(a => $"\"{a}\"")),
        };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return 1;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { return 5; }
    }

    // ---------------------------------------------------------- inspection

    public static bool AllVoiceTokensCurrent(bool includeX86, IReadOnlyList<Voice>? expected = null)
    {
        var voices = expected ?? Voices.ForRegistration(DefaultBaseDir);
        if (!VoiceTokensCurrentInView(RegistryView.Registry64, voices))
            return false;
        return includeX86
            ? VoiceTokensCurrentInView(RegistryView.Registry32, voices)
            : !AnyOwnedTokenInView(RegistryView.Registry32);
    }

    /// <summary>
    /// Are all expected voice tokens present and current in one registry view, with no
    /// stale <c>VibeSuperTonic_*</c> tokens remaining for removed voices?
    /// </summary>
    public static bool VoiceTokensCurrentInView(RegistryView view, IReadOnlyList<Voice>? expected = null)
    {
        var voices = expected ?? Voices.ForRegistration(DefaultBaseDir);
        var expectedNames = new HashSet<string>(voices.Select(v => v.TokenName), StringComparer.OrdinalIgnoreCase);

        foreach (var root in Voices.VoiceTokenRoots)
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var rootKey = baseKey.OpenSubKey(root);
            if (rootKey is null) return false;

            // Check no stale VibeSuperTonic_* tokens remain for uninstalled voices.
            foreach (string sub in rootKey.GetSubKeyNames())
            {
                if (IsOwnedTokenKey(rootKey, sub) && !expectedNames.Contains(sub))
                    return false;
            }

            foreach (var v in voices)
            {
                using var attrs = rootKey.OpenSubKey($@"{v.TokenName}\Attributes");
                if (attrs is null) return false;
                if ((attrs.GetValue("VibeSuperTonicSchemaVersion") as string) != Voices.TokenSchemaVersion) return false;
                if (!string.Equals(attrs.GetValue("VibeSuperTonicVoiceId") as string, v.QualifiedId, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.Equals(attrs.GetValue("Language") as string, v.LanguageSemicolonList, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        return true;
    }

    public static bool AnyHklmTokenExists() =>
        AnyOwnedTokenInView(RegistryView.Registry64) || AnyOwnedTokenInView(RegistryView.Registry32);

    private static bool AnyOwnedTokenInView(RegistryView view)
    {
        foreach (var root in Voices.VoiceTokenRoots)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var rootKey = baseKey.OpenSubKey(root);
                if (rootKey is null) continue;
                foreach (string sub in rootKey.GetSubKeyNames())
                {
                    if (IsOwnedTokenKey(rootKey, sub))
                        return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static bool IsOwnedTokenKey(RegistryKey rootKey, string subKeyName)
    {
        if (subKeyName.StartsWith(Voices.TokenPrefix, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (string legacy in Voices.LegacyTokenNames)
        {
            if (string.Equals(subKeyName, legacy, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        try
        {
            using var k = rootKey.OpenSubKey(subKeyName);
            if (k is null) return false;
            if (string.Equals(k.GetValue("CLSID") as string, Voices.EngineClsid, StringComparison.OrdinalIgnoreCase))
                return true;
            using var attrs = k.OpenSubKey("Attributes");
            return string.Equals(attrs?.GetValue("Vendor") as string, "VibeSuperTonic", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void PruneStaleVoiceTokens(IReadOnlyList<Voice> expected, bool includeX86)
    {
        var keep = new HashSet<string>(expected.Select(v => v.TokenName), StringComparer.OrdinalIgnoreCase);
        foreach (var root in Voices.VoiceTokenRoots)
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                bool pruneAllInView = view == RegistryView.Registry32 && !includeX86;
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var rootKey = baseKey.OpenSubKey(root);
                    if (rootKey is null) continue;
                    foreach (string sub in rootKey.GetSubKeyNames())
                    {
                        if (IsOwnedTokenKey(rootKey, sub) && (pruneAllInView || !keep.Contains(sub)))
                            DeleteSubKeyTree(RegistryHive.LocalMachine, view, $@"{root}\{sub}");
                    }
                }
                catch { }
            }
        }
    }

    private static int RemoveAllOwnedHklmTokens()
    {
        int removed = 0;
        foreach (var root in Voices.VoiceTokenRoots)
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var rootKey = baseKey.OpenSubKey(root);
                    if (rootKey is null) continue;
                    foreach (string sub in rootKey.GetSubKeyNames())
                    {
                        if (IsOwnedTokenKey(rootKey, sub))
                        {
                            DeleteSubKeyTree(RegistryHive.LocalMachine, view, $@"{root}\{sub}");
                            removed++;
                        }
                    }
                }
                catch { }
            }
        }
        return removed;
    }

    public static bool ClsidPathMatches(RegistryView view, string expectedDllPath)
    {
        // Match COM activation order (HKCU overrides HKLM; fall back to HKLM when
        // HKCU has no entry so an all-users install validates on other accounts, #142).
        using (var cuBase = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
        using (var cuKey = cuBase.OpenSubKey($@"SOFTWARE\Classes\CLSID\{Voices.EngineClsid}\InprocServer32"))
        {
            if (cuKey is not null)
            {
                var actual = cuKey.GetValue(null) as string;
                return string.Equals(actual, expectedDllPath, StringComparison.OrdinalIgnoreCase);
            }
        }
        using (var lmBase = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
        using (var lmKey = lmBase.OpenSubKey($@"SOFTWARE\Classes\CLSID\{Voices.EngineClsid}\InprocServer32"))
        {
            if (lmKey is null) return false;
            var actual = lmKey.GetValue(null) as string;
            return string.Equals(actual, expectedDllPath, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static string? BaseDirRecorded()
    {
        using (var cu = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\VibeSuperTonic"))
        {
            if (cu?.GetValue("BaseDir") is string s && !string.IsNullOrWhiteSpace(s))
                return s;
        }
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var lmBase = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var lm = lmBase.OpenSubKey(@"SOFTWARE\VibeSuperTonic");
                if (lm?.GetValue("BaseDir") is string s && !string.IsNullOrWhiteSpace(s))
                    return s;
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// When an all-users registration is present in HKLM, returns a description of
    /// any staleness (e.g. moved folder or missing DLL) or <c>null</c> when HKLM
    /// matches <paramref name="s"/> (#142).
    /// </summary>
    public static string? HklmRegistrationIssue(State s)
    {
        if (!HklmClsidExists()) return null;
        if (HklmClassCurrent(s)) return null;

        string? hklmBase = null;
        try
        {
            using var lmBase = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var lm = lmBase.OpenSubKey(@"SOFTWARE\VibeSuperTonic");
            hklmBase = lm?.GetValue("BaseDir") as string;
        }
        catch { }

        if (string.IsNullOrWhiteSpace(hklmBase))
            return "HKLM all-users registration is missing BaseDir";
        if (!Directory.Exists(hklmBase))
            return $"HKLM all-users registration points to a missing folder ({hklmBase})";
        if (!string.Equals(hklmBase.TrimEnd('\\'), s.BaseDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return $"HKLM all-users registration points to a different folder ({hklmBase})";
        return "HKLM all-users CLSID entries are out of sync with this install";
    }

    // ---------------------------------------------------------- mutation

    private static void CleanLegacyTokens()
    {
        foreach (var t in Voices.LegacyTokenNames)
            foreach (var root in Voices.VoiceTokenRoots)
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    DeleteSubKeyTree(RegistryHive.LocalMachine, view, $@"{root}\{t}");
    }

    private static void WriteAllVoiceTokens(string baseDir, IReadOnlyList<Voice> voices, bool includeX86)
    {
        foreach (var v in voices)
            foreach (var root in Voices.VoiceTokenRoots)
            {
                WriteVoiceToken(baseDir, v, root, RegistryView.Registry64, "x64");
                if (includeX86) WriteVoiceToken(baseDir, v, root, RegistryView.Registry32, "x86");
            }
    }

    private static void WriteVoiceToken(string baseDir, Voice v, string root, RegistryView view, string archSubdir)
    {
        bool isOneCore = root.Contains("Speech_OneCore", StringComparison.OrdinalIgnoreCase);
        string engineDir = Path.Combine(baseDir, "engine", archSubdir);
        string voicePath = engineDir;
        string langDataPath = Path.Combine(engineDir, "VibeSuperTonic.Engine.dll");
        var primaryLang = v.Languages.Count > 0 ? v.Languages[0] : new VoiceLanguage(Voices.LanguageHexLcid, "English (United States)", "en-us");
        string localized = $"{v.DisplayName} - {primaryLang.DisplayName}";
        string tokenName = v.TokenName;

        // Clean existing token before rewriting so removed LCID entries never linger.
        DeleteSubKeyTree(RegistryHive.LocalMachine, view, $@"{root}\{tokenName}");

        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var tokenKey = baseKey.CreateSubKey($@"{root}\{tokenName}", writable: true);
        tokenKey.SetValue(null, localized, RegistryValueKind.String);
        // Per-LCID display names so clients filtering on any advertised language get a display string.
        foreach (var l in v.Languages)
            tokenKey.SetValue(l.HexLcid, $"{v.DisplayName} - {l.DisplayName}", RegistryValueKind.String);
        tokenKey.SetValue("CLSID", Voices.EngineClsid, RegistryValueKind.String);
        tokenKey.SetValue("LangDataPath", langDataPath, RegistryValueKind.ExpandString);
        tokenKey.SetValue("VoicePath", voicePath, RegistryValueKind.ExpandString);

        using var attrs = tokenKey.CreateSubKey("Attributes", writable: true);
        attrs.SetValue("Age", "Adult", RegistryValueKind.String);
        attrs.SetValue("Gender", v.Gender, RegistryValueKind.String);
        attrs.SetValue("Language", v.LanguageSemicolonList, RegistryValueKind.String);
        attrs.SetValue("Name", v.DisplayName, RegistryValueKind.String);
        attrs.SetValue("SharedPronunciation", "", RegistryValueKind.String);
        attrs.SetValue("Vendor", "VibeSuperTonic", RegistryValueKind.String);
        attrs.SetValue("Version", "1.0", RegistryValueKind.String);
        attrs.SetValue("VibeSuperTonicVoiceId", v.QualifiedId, RegistryValueKind.String);
        attrs.SetValue("VibeSuperTonicEngine", Voices.EngineTag(v.Engine), RegistryValueKind.String);
        if (v.Engine == VoiceEngine.Supertonic)
            attrs.SetValue("SupertonicVoiceId", v.Id, RegistryValueKind.String);
        attrs.SetValue("VibeSuperTonicSchemaVersion", Voices.TokenSchemaVersion, RegistryValueKind.String);
        if (isOneCore)
        {
            attrs.SetValue("DataVersion", "1.0.0.0", RegistryValueKind.String);
            attrs.SetValue("SayAsSupport",
                "spell=NativeSupported; cardinal=GlobalSupported; ordinal=NativeSupported; date=GlobalSupported; time=GlobalSupported",
                RegistryValueKind.String);
        }
    }

    public static bool HklmClsidExists()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var k = baseKey.OpenSubKey($@"SOFTWARE\Classes\CLSID\{Voices.EngineClsid}");
            if (k is not null) return true;
        }
        return false;
    }

    /// <summary>The HKLM class points at this folder's engines, and HKLM's BaseDir is this folder.</summary>
    private static bool HklmClassCurrent(State s)
    {
        bool Matches(RegistryView view, string dll)
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var k = baseKey.OpenSubKey($@"SOFTWARE\Classes\CLSID\{Voices.EngineClsid}\InprocServer32");
            return string.Equals(k?.GetValue(null) as string, dll, StringComparison.OrdinalIgnoreCase);
        }
        bool BaseDirMatches(RegistryView view)
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var k = baseKey.OpenSubKey(@"SOFTWARE\VibeSuperTonic");
            return string.Equals(k?.GetValue("BaseDir") as string, s.BaseDir, StringComparison.OrdinalIgnoreCase);
        }
        return Matches(RegistryView.Registry64, s.X64ComHostPath)
            && (!s.X86Available || Matches(RegistryView.Registry32, s.X86ComHostPath))
            && BaseDirMatches(RegistryView.Registry64) && BaseDirMatches(RegistryView.Registry32);
    }

    private static void RemoveHklmClass()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            DeleteSubKeyTree(RegistryHive.LocalMachine, view, $@"SOFTWARE\Classes\CLSID\{Voices.EngineClsid}");
            DeleteSubKeyTree(RegistryHive.LocalMachine, view, @"SOFTWARE\VibeSuperTonic");
        }
    }

    private static void WriteClsid(RegistryHive hive, RegistryView view, string dllPath)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using var clsidKey = baseKey.CreateSubKey($@"SOFTWARE\Classes\CLSID\{Voices.EngineClsid}", writable: true);
        clsidKey.SetValue(null, "VibeSuperTonic SAPI Engine", RegistryValueKind.String);
        using var inprocKey = clsidKey.CreateSubKey("InprocServer32", writable: true);
        inprocKey.SetValue(null, dllPath, RegistryValueKind.String);
        inprocKey.SetValue("ThreadingModel", "Both", RegistryValueKind.String);
    }

    private static void CleanHkcu(RegistryView view) =>
        DeleteSubKeyTree(RegistryHive.CurrentUser, view, $@"SOFTWARE\Classes\CLSID\{Voices.EngineClsid}");

    private static void WriteHkcuSettings(string baseDir)
    {
        using var settingsKey = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\VibeSuperTonic", writable: true);
        settingsKey.SetValue("BaseDir", baseDir, RegistryValueKind.String);
        settingsKey.SetValue("Consent", 1, RegistryValueKind.DWord);
    }

    private static void DeleteSubKeyTree(RegistryHive hive, RegistryView view, string path)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            baseKey.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
        catch { /* swallow — caller logs if needed */ }
    }
}
