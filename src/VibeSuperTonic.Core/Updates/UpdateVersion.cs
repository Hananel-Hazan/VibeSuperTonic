using System.Globalization;

namespace VibeSuperTonic.Core.Updates;

/// <summary>
/// Strict SemVer 2.0 version parser and comparator for GitHub release tags
/// (e.g. <c>v0.4.0</c>, <c>0.4.1-rc.1</c>, <c>0.4.0+sha</c>).
/// </summary>
public sealed record UpdateVersion(
    int Major,
    int Minor,
    int Patch,
    IReadOnlyList<string> Prerelease) : IComparable<UpdateVersion>
{
    public bool IsPrerelease => Prerelease.Count > 0;

    public string Normalized => Prerelease.Count == 0
        ? $"{Major}.{Minor}.{Patch}"
        : $"{Major}.{Minor}.{Patch}-{string.Join('.', Prerelease)}";

    public static bool TryParse(string? raw, out UpdateVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        // Strip +build metadata (ignored for precedence per SemVer 2.0).
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        string core = s;
        string[] prerelease = [];
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            core = s[..dash];
            string prePart = s[(dash + 1)..];
            if (string.IsNullOrWhiteSpace(prePart)) return false;
            prerelease = prePart.Split('.');
            foreach (string id in prerelease)
            {
                if (id.Length == 0) return false;
                foreach (char c in id)
                {
                    if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
                        return false;
                }
            }
        }

        string[] parts = core.Split('.');
        if (parts.Length is < 2 or > 3) return false;

        if (!TryParseNonNegative(parts[0], out int major)) return false;
        if (!TryParseNonNegative(parts[1], out int minor)) return false;
        int patch = 0;
        if (parts.Length == 3 && !TryParseNonNegative(parts[2], out patch)) return false;

        version = new UpdateVersion(major, minor, patch, prerelease);
        return true;
    }

    public int CompareTo(UpdateVersion? other)
    {
        if (other is null) return 1;

        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        // Per SemVer 2.0: a normal release has higher precedence than a pre-release.
        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        int minLen = Math.Min(Prerelease.Count, other.Prerelease.Count);
        for (int i = 0; i < minLen; i++)
        {
            string a = Prerelease[i];
            string b = other.Prerelease[i];
            bool aNum = TryParseNonNegative(a, out int ai);
            bool bNum = TryParseNonNegative(b, out int bi);

            if (aNum && bNum)
            {
                c = ai.CompareTo(bi);
                if (c != 0) return c;
            }
            else if (aNum != bNum)
            {
                // Numeric identifiers always have lower precedence than non-numeric.
                return aNum ? -1 : 1;
            }
            else
            {
                c = string.CompareOrdinal(a, b);
                if (c != 0) return c;
            }
        }

        return Prerelease.Count.CompareTo(other.Prerelease.Count);
    }

    public bool IsNewerThan(UpdateVersion current) => CompareTo(current) > 0;

    public static bool IsNewer(string? candidateRaw, string? currentRaw) =>
        TryParse(candidateRaw, out var candidate)
        && TryParse(currentRaw, out var current)
        && candidate!.IsNewerThan(current!);

    public override string ToString() => Normalized;

    private static bool TryParseNonNegative(string s, out int value)
    {
        value = 0;
        if (s.Length == 0) return false;
        foreach (char c in s)
            if (!char.IsAsciiDigit(c)) return false;
        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
