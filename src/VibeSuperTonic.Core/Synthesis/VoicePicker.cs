using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Core.Synthesis;

/// <summary>One row of a picker level: what is stored, and what is shown.</summary>
/// <param name="Value">The stable key — an engine name, a language code, a voice id, a speaker index.</param>
/// <param name="Label">What the control shows.</param>
public sealed record PickerRow(string Value, string Label)
{
    /// <summary>
    /// The label, because <b>this is what a control displays when nothing tells
    /// it otherwise</b> — and a record's compiler-generated ToString does not
    /// display a label, it displays its own source code.
    ///
    /// <para>Reported 2026-08-30: the Tune tab's dropdowns read
    /// <c>PickerRow { Value = All, Label = All voices }</c>. Avalonia's ComboBox
    /// renders an item through ToString unless it is given a template, so every
    /// picker on that tab — scope, engine, language, voice, speaker — showed the
    /// debugger's view of the object to the user. The Label was correct the
    /// whole time and nothing was reading it.</para>
    ///
    /// <para>Fixed here rather than with a template on each control, because a
    /// template fixes the five pickers that exist and this fixes the sixth.</para>
    /// </summary>
    public override string ToString() => Label;
}

/// <summary>
/// Where the picker stands: the engine, language, voice and speaker chosen.
/// </summary>
public sealed record VoiceSelection(string Engine, string Language, string Voice, int? Speaker);

/// <summary>
/// The voice control, as a CASCADE rather than a list.
///
/// <para><b>A flat list of every installed voice does not survive contact with
/// the catalog.</b> The Voices tab lists what is on disk and what could be
/// downloaded, so the daemon reports Supertonic as one row — ten styles over one
/// shared 383 MB model set is one download and one licence. But the Tune tab's
/// control CHOOSES, and there a single row means nine styles that cannot be
/// selected at all. Expanding everything is no better: with every English Piper
/// voice installed, <c>en_US-libritts</c> and <c>libritts_r</c> contribute
/// <b>904 speakers each</b> and <c>en_GB-vctk</c> another 109, so the flat list
/// runs past eighteen hundred rows and the ten Supertonic styles are lost inside
/// it.</para>
///
/// <para>So the choice is made in steps — <b>engine, then language, then voice,
/// then speaker</b> — and each step only offers what the one before it left
/// standing. Nothing shows a list of everything, at any point.</para>
///
/// <para>Two asymmetries are deliberate and neither can be smoothed away.
/// Supertonic has no language level: it is one model set that takes its language
/// per utterance, which is the separate Language field on this same tab, and its
/// "speakers" are style NAMES that are part of the voice id. A Piper voice IS a
/// language, and its speakers are INDICES whose names are labels.</para>
/// </summary>
public static class VoicePicker
{
    /// <summary>The engines with something installed, in a stable order.</summary>
    public static IReadOnlyList<PickerRow> Engines(IReadOnlyList<VoiceEntry>? installed)
    {
        var seen = new List<PickerRow>();
        foreach (var entry in installed ?? [])
        {
            string engine = EngineOf(entry);
            if (seen.All(r => r.Value != engine)) seen.Add(new PickerRow(engine, Pretty(engine)));
        }
        return seen;
    }

    /// <summary>
    /// The languages that engine offers. Empty for engines without a language level
    /// (Supertonic, Phonon, BlueTTS) — an emptiness the UI reads as "no language
    /// level here" rather than "no languages".
    /// </summary>
    public static IReadOnlyList<PickerRow> Languages(IReadOnlyList<VoiceEntry>? installed, string engine)
    {
        if (!EngineCapabilities.TryGet(engine, out var desc) || !desc.HasLanguageLevel) return [];

        var rows = new List<PickerRow>();
        foreach (var entry in installed ?? [])
        {
            if (!string.Equals(EngineOf(entry), desc.Key, StringComparison.OrdinalIgnoreCase)) continue;
            string code = entry.LanguageCode ?? LanguageFromId(entry.Id);
            if (code.Length == 0 || rows.Any(r => r.Value == code)) continue;
            rows.Add(new PickerRow(code, entry.Language is { Length: > 0 } l ? l : code));
        }
        rows.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));
        return rows;
    }

    /// <summary>
    /// The voices inside one engine and language. For engines with
    /// <see cref="EngineDescriptor.ExpandsStylesAsVoices"/> (Supertonic), style names
    /// are expanded from <c>SpeakerNames</c>; <paramref name="language"/> is ignored
    /// for any engine without a language level.
    /// </summary>
    public static IReadOnlyList<PickerRow> Voices(
        IReadOnlyList<VoiceEntry>? installed, string engine, string language)
    {
        if (!EngineCapabilities.TryGet(engine, out var desc)) return [];
        var rows = new List<PickerRow>();

        foreach (var entry in installed ?? [])
        {
            if (!string.Equals(EngineOf(entry), desc.Key, StringComparison.OrdinalIgnoreCase)) continue;

            if (desc.ExpandsStylesAsVoices)
            {
                foreach (string style in entry.SpeakerNames ?? [])
                    rows.Add(new PickerRow(VoiceId.For(desc.Engine, style).ToString(), style));
                continue;
            }

            if (desc.HasLanguageLevel)
            {
                string code = entry.LanguageCode ?? LanguageFromId(entry.Id);
                if (language.Length > 0 && code != language) continue;
            }

            // The id WITHOUT a speaker: the speaker is the next level down, and a
            // voice that carries one here would be listed once per speaker again.
            rows.Add(new PickerRow(
                VoiceId.Parse(entry.Id).WithSpeaker(null).ToString(),
                Describe(entry, desc)));
        }

        return rows;
    }

    /// <summary>
    /// The speakers of one voice, or empty when it has one — which is most of
    /// them. Index N is speaker id N; the name is a label and may repeat.
    /// </summary>
    public static IReadOnlyList<PickerRow> Speakers(IReadOnlyList<VoiceEntry>? installed, string? voice)
    {
        if (string.IsNullOrWhiteSpace(voice)) return [];

        var wanted = VoiceId.Parse(voice);
        foreach (var entry in installed ?? [])
        {
            string entryEngine = EngineOf(entry);
            if (!EngineCapabilities.TryGet(entryEngine, out var desc) || !desc.SupportsSpeakers) continue;
            if (!MatchesVoice(entry, entryEngine, wanted)) continue;
            if (entry.SpeakerNames is not { Count: > 1 } names) return [];

            var rows = new List<PickerRow>(names.Count);
            for (int sid = 0; sid < names.Count; sid++)
                rows.Add(new PickerRow(sid.ToString(), $"{sid} — {names[sid]}"));
            return rows;
        }
        return [];
    }

    /// <summary>
    /// Try to resolve where the cascade should stand for <paramref name="inForce"/>
    /// against <paramref name="installed"/>. Returns <c>false</c> (<paramref name="selection"/>
    /// is <c>null</c>) when <paramref name="installed"/> is empty or <paramref name="inForce"/>
    /// is blank or unmatched — with zero silent engine fallback.
    /// </summary>
    public static bool TryLocate(
        IReadOnlyList<VoiceEntry>? installed,
        string? inForce,
        out VoiceSelection? selection)
    {
        selection = null;
        if (installed is not { Count: > 0 } || string.IsNullOrWhiteSpace(inForce))
            return false;

        var wanted = VoiceId.Parse(inForce);
        EngineDescriptor? desc;
        if (wanted.Engine != VoiceEngine.Unspecified)
        {
            desc = EngineCapabilities.ForOrNull(wanted.Engine);
        }
        else
        {
            string? guessed = GuessEngine(installed, wanted);
            desc = guessed is not null ? EngineCapabilities.ForOrNull(guessed) : null;
        }

        if (desc is null)
            return false;

        VoiceEntry? matched = null;
        foreach (var entry in installed)
        {
            string entryEngine = EngineOf(entry);
            if (!string.Equals(entryEngine, desc.Key, StringComparison.OrdinalIgnoreCase))
                continue;

            if (desc.ExpandsStylesAsVoices
                && (entry.SpeakerNames ?? []).Contains(wanted.Bare, StringComparer.OrdinalIgnoreCase))
            {
                matched = entry;
                break;
            }

            if (string.Equals(VoiceId.Parse(entry.Id).Bare, wanted.Bare, StringComparison.OrdinalIgnoreCase))
            {
                matched = entry;
                break;
            }
        }

        if (matched is null)
            return false;

        string voice = new VoiceId(desc.Engine, wanted.Bare).ToString();
        string language = "";
        if (desc.HasLanguageLevel)
        {
            language = matched.LanguageCode ?? LanguageFromId(matched.Id);
            if (language.Length == 0) language = LanguageFromId(voice);
        }

        int? speaker = desc.SupportsSpeakers ? wanted.Speaker : null;
        selection = new VoiceSelection(desc.Key, language, voice, speaker);
        return true;
    }

    /// <summary>
    /// Which speaker a row should show: the one its id carries, clamped to what
    /// the voice actually has.
    ///
    /// <para><b>The id is the only honest source.</b> The Voices tab builds a
    /// speaker dropdown per row and used to seed it from the row's id — which
    /// carried no speaker, so a voice configured with speaker 6 displayed 0, and
    /// pressing Use appeared to reset the choice. The daemon now puts the
    /// configured speaker on the row it is configured for; this is the reading
    /// half of that, and the clamp is what stops a settings file naming speaker
    /// 950 of a 904-speaker voice from selecting nothing at all.</para>
    /// </summary>
    public static int SpeakerIndex(VoiceEntry? entry)
    {
        if (entry is null) return 0;
        int count = entry.SpeakerNames?.Count ?? entry.Speakers ?? 1;
        int wanted = VoiceId.Parse(entry.Id).Speaker ?? 0;
        return count <= 0 ? 0 : Math.Clamp(wanted, 0, count - 1);
    }

    /// <summary>The id to save, from where the cascade stands.</summary>
    public static string Compose(string? voice, int? speaker)
    {
        if (string.IsNullOrWhiteSpace(voice)) return "";
        var id = VoiceId.Parse(voice);
        bool supportsSpeakers = id.Engine == VoiceEngine.Unspecified
            || (EngineCapabilities.ForOrNull(id.Engine)?.SupportsSpeakers ?? false);
        return supportsSpeakers
            ? id.WithSpeaker(speaker).ToString()
            : id.WithSpeaker(null).ToString();
    }

    private static bool MatchesVoice(VoiceEntry entry, string entryEngine, VoiceId wanted)
    {
        if (wanted.Engine != VoiceEngine.Unspecified
            && !string.Equals(entryEngine, EngineCapabilities.KeyFor(wanted.Engine), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return string.Equals(VoiceId.Parse(entry.Id).Bare, wanted.Bare, StringComparison.OrdinalIgnoreCase);
    }

    private static string EngineOf(VoiceEntry entry)
    {
        if (entry.Engine is { Length: > 0 } e)
            return EngineCapabilities.TryGet(e, out var known) ? known.Key : e.Trim().ToLowerInvariant();
        var parsed = VoiceId.Parse(entry.Id).Engine;
        return parsed != VoiceEngine.Unspecified ? EngineCapabilities.KeyFor(parsed) : "";
    }

    private static string Pretty(string engine) =>
        EngineCapabilities.TryGet(engine, out var desc)
            ? desc.DisplayName
            : engine.Length == 0 ? engine : char.ToUpperInvariant(engine[0]) + engine[1..];

    /// <summary>
    /// A voice's language from its id — <c>piper:en_US-ljspeech-high</c> is
    /// <c>en_US</c>. Only a fallback: the daemon states the code, and this is for
    /// a reply that did not.
    /// </summary>
    private static string LanguageFromId(string id)
    {
        string bare = VoiceId.Parse(id).Bare;
        int dash = bare.IndexOf('-');
        return dash <= 0 ? "" : bare[..dash];
    }

    private static string Describe(VoiceEntry entry, EngineDescriptor desc)
    {
        string bare = VoiceId.Parse(entry.Id).Bare;

        // Piper ids follow "en_US-ljspeech-high" -> "ljspeech-high" once the
        // language level sits above it. Other engines keep their display name or bare id.
        string name;
        if (desc.Engine == VoiceEngine.Piper)
        {
            var parts = bare.Split('-');
            name = parts.Length > 1 ? string.Join('-', parts[1..]) : bare;
        }
        else
        {
            name = entry.Name is { Length: > 0 } n ? n : bare;
        }

        string licence = LicenceLabel(entry) is { Length: > 0 } l ? $"  ·  {l}" : "";
        string speakers = desc.SupportsSpeakers && entry.SpeakerNames is { Count: > 1 } s
            ? $"  ·  {s.Count} speakers"
            : "";
        return $"{name}{speakers}{licence}";
    }

    /// <summary>
    /// The licence, short enough for a dropdown row.
    ///
    /// <para>The CLASS rather than the name, because a third of the catalog's
    /// licence names are bare URLs — "https://creativecommons.org/licenses/by/4.0/"
    /// is not something to put in a picker. The full terms and their link belong
    /// on the download gate in the Voices tab, which is where the user agrees to
    /// them; here it only has to be enough to choose on, and the distinction that
    /// matters when choosing is whether a voice is NonCommercial.</para>
    /// </summary>
    private static string LicenceLabel(VoiceEntry entry) => entry.LicenceClass switch
    {
        "public" => "public domain",
        "mit" => "MIT",
        "by" => "CC BY",
        "by-sa" => "CC BY-SA",
        "nc" => "NonCommercial",
        "apache" or "apache-2.0" => "Apache-2.0",
        "agpl" => "AGPL",
        _ => entry.Licence ?? "",
    };

    private static string? GuessEngine(IReadOnlyList<VoiceEntry>? installed, VoiceId wanted)
    {
        foreach (var entry in installed ?? [])
        {
            string entryEngine = EngineOf(entry);
            if (!EngineCapabilities.TryGet(entryEngine, out var desc)) continue;
            var id = VoiceId.Parse(entry.Id);
            if (desc.ExpandsStylesAsVoices
                && (entry.SpeakerNames ?? []).Contains(wanted.Bare, StringComparer.OrdinalIgnoreCase))
            {
                return entryEngine;
            }
            if (string.Equals(id.Bare, wanted.Bare, StringComparison.OrdinalIgnoreCase))
                return entryEngine;
        }
        return null;
    }
}
