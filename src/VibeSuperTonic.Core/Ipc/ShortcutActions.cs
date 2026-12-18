namespace VibeSuperTonic.Core.Ipc;

/// <summary>
/// One global desktop shortcut action in VibeSuperTonic's canonical 8-action set.
/// </summary>
/// <param name="Id">Action identifier matching <c>VST_KB_KDE_ACTIONS</c> and XDG <c>GlobalShortcuts</c> ids.</param>
/// <param name="Label">Short human label (<c>VST_KB_KDE_ACTION_NAMES</c>).</param>
/// <param name="FullName">System Settings custom-shortcut title (<c>VST_KB_NAMES</c>).</param>
/// <param name="CtlCommandArgs">Arguments passed to <c>vst-ctl</c> (<c>VST_KB_VERBS</c>).</param>
/// <param name="DefaultDisplayShortcut">Human-facing default accelerator shown in docs and UI.</param>
/// <param name="DefaultKdeAccel">Default <c>QKeySequence</c> written to KDE <c>kglobalshortcutsrc</c> (<c>VST_KB_KDE_ACCELS</c>).</param>
/// <param name="DefaultKdeAltAccel">Optional alternate physical-key spelling for non-Latin layouts (<c>VST_KB_KDE_ALT_ACCELS</c>).</param>
/// <param name="DefaultGtkAccel">Default GTK/GSettings accelerator (<c>VST_KB_ACCELS</c>).</param>
/// <param name="DefaultPortalTrigger">Default XDG <c>org.freedesktop.portal.GlobalShortcuts</c> <c>preferred_trigger</c>.</param>
public sealed record ShortcutAction(
    string Id,
    string Label,
    string FullName,
    string CtlCommandArgs,
    string DefaultDisplayShortcut,
    string DefaultKdeAccel,
    string? DefaultKdeAltAccel,
    string DefaultGtkAccel,
    string DefaultPortalTrigger)
{
    /// <summary>
    /// Construct the daemon IPC <see cref="Request"/> equivalent to invoking
    /// <c>vst-ctl</c> with <see cref="CtlCommandArgs"/>.
    /// </summary>
    public Request BuildRequest() => Id switch
    {
        ShortcutActions.ReadId => new Request { Verb = RequestVerb.Read },
        ShortcutActions.StopId => new Request { Verb = RequestVerb.Stop },
        ShortcutActions.PauseToggleId => new Request { Verb = RequestVerb.PauseToggle },
        ShortcutActions.FasterId => new Request { Verb = RequestVerb.Rate, RateSteps = +1, RateAbsolute = false },
        ShortcutActions.SlowerId => new Request { Verb = RequestVerb.Rate, RateSteps = -1, RateAbsolute = false },
        ShortcutActions.NextSentenceId => new Request { Verb = RequestVerb.Seek, Sentences = +1 },
        ShortcutActions.PreviousSentenceId => new Request { Verb = RequestVerb.Seek, Sentences = -1 },
        ShortcutActions.ReadClipboardId => new Request { Verb = RequestVerb.Read, Clipboard = true },
        _ => throw new InvalidOperationException($"Unknown shortcut action '{Id}'."),
    };
}

/// <summary>
/// Canonical 8-action global shortcut table shared by the daemon's XDG
/// <c>GlobalShortcuts</c> portal integration, the Shortcuts UI, and
/// <c>build/keybindings.sh</c> (verified 1-for-1 in <c>ShortcutActionsTests</c>).
/// </summary>
public static class ShortcutActions
{
    public const string ReadId = "Read";
    public const string StopId = "Stop";
    public const string PauseToggleId = "PauseToggle";
    public const string FasterId = "Faster";
    public const string SlowerId = "Slower";
    public const string NextSentenceId = "NextSentence";
    public const string PreviousSentenceId = "PreviousSentence";
    public const string ReadClipboardId = "ReadClipboard";

    /// <summary>All eight global shortcut actions, in canonical display and registration order.</summary>
    public static IReadOnlyList<ShortcutAction> All { get; } =
    [
        new(
            Id: ReadId,
            Label: "Speak selection",
            FullName: "VibeSuperTonic: Speak selection",
            CtlCommandArgs: "read",
            DefaultDisplayShortcut: "Ctrl+`",
            DefaultKdeAccel: "Ctrl+`",
            DefaultKdeAltAccel: "Ctrl+;",
            DefaultGtkAccel: "<Control>grave",
            DefaultPortalTrigger: "CTRL+grave"),
        new(
            Id: StopId,
            Label: "Stop speaking",
            FullName: "VibeSuperTonic: Stop speaking",
            CtlCommandArgs: "stop",
            DefaultDisplayShortcut: "Ctrl+~",
            DefaultKdeAccel: "Ctrl+~",
            DefaultKdeAltAccel: null,
            DefaultGtkAccel: "<Control><Shift>grave",
            DefaultPortalTrigger: "CTRL+SHIFT+grave"),
        new(
            Id: PauseToggleId,
            Label: "Pause or resume",
            FullName: "VibeSuperTonic: Pause or resume",
            CtlCommandArgs: "pausetoggle",
            DefaultDisplayShortcut: "Ctrl+Alt+`",
            DefaultKdeAccel: "Ctrl+Alt+`",
            DefaultKdeAltAccel: "Ctrl+Alt+;",
            DefaultGtkAccel: "<Control><Alt>grave",
            DefaultPortalTrigger: "CTRL+ALT+grave"),
        new(
            Id: FasterId,
            Label: "Faster",
            FullName: "VibeSuperTonic: Faster",
            CtlCommandArgs: "rate +1",
            DefaultDisplayShortcut: "Ctrl+Alt+=",
            DefaultKdeAccel: "Ctrl+Alt+=",
            DefaultKdeAltAccel: null,
            DefaultGtkAccel: "<Control><Alt>equal",
            DefaultPortalTrigger: "CTRL+ALT+equal"),
        new(
            Id: SlowerId,
            Label: "Slower",
            FullName: "VibeSuperTonic: Slower",
            CtlCommandArgs: "rate -1",
            DefaultDisplayShortcut: "Ctrl+Alt+-",
            DefaultKdeAccel: "Ctrl+Alt+-",
            DefaultKdeAltAccel: null,
            DefaultGtkAccel: "<Control><Alt>minus",
            DefaultPortalTrigger: "CTRL+ALT+minus"),
        new(
            Id: NextSentenceId,
            Label: "Next sentence",
            FullName: "VibeSuperTonic: Next sentence",
            CtlCommandArgs: "seek --sentence +1",
            DefaultDisplayShortcut: "Ctrl+Alt+PgDn",
            DefaultKdeAccel: "Ctrl+Alt+PgDown",
            DefaultKdeAltAccel: null,
            DefaultGtkAccel: "<Control><Alt>Page_Down",
            DefaultPortalTrigger: "CTRL+ALT+Page_Down"),
        new(
            Id: PreviousSentenceId,
            Label: "Previous sentence",
            FullName: "VibeSuperTonic: Previous sentence",
            CtlCommandArgs: "seek --sentence -1",
            DefaultDisplayShortcut: "Ctrl+Alt+PgUp",
            DefaultKdeAccel: "Ctrl+Alt+PgUp",
            DefaultKdeAltAccel: null,
            DefaultGtkAccel: "<Control><Alt>Page_Up",
            DefaultPortalTrigger: "CTRL+ALT+Page_Up"),
        new(
            Id: ReadClipboardId,
            Label: "Read the clipboard",
            FullName: "VibeSuperTonic: Read the clipboard",
            CtlCommandArgs: "read --clipboard",
            DefaultDisplayShortcut: "Ctrl+Alt+~",
            DefaultKdeAccel: "Ctrl+Alt+~",
            DefaultKdeAltAccel: null,
            DefaultGtkAccel: "<Control><Alt><Shift>grave",
            DefaultPortalTrigger: "CTRL+ALT+SHIFT+grave"),
    ];

    /// <summary>Find a shortcut action by <see cref="ShortcutAction.Id"/> (case-insensitive), or null if unknown.</summary>
    public static ShortcutAction? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string trimmed = id.Trim();
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
                return All[i];
        }
        return null;
    }
}
