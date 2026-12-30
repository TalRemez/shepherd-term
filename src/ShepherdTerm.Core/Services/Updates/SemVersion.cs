using System.Reflection;

namespace ShepherdTerm.Core.Services.Updates;

/// <summary>
/// A release version: <c>major.minor[.patch[.revision]][-prerelease][+build]</c>, compared by
/// SemVer 2.0 precedence. A leading <c>v</c> (git tags) and the build metadata (<c>+commit</c>,
/// appended by the SDK to AssemblyInformationalVersion) are ignored.
/// </summary>
public sealed class SemVersion : IComparable<SemVersion>, IEquatable<SemVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public int Revision { get; }
    /// <summary>Pre-release identifiers ("beta.2" → ["beta", "2"]); empty for a release.</summary>
    public IReadOnlyList<string> Prerelease { get; }

    public bool IsPrerelease => Prerelease.Count > 0;

    private SemVersion(int major, int minor, int patch, int revision, IReadOnlyList<string> prerelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        Prerelease = prerelease;
    }

    public static SemVersion? Parse(string? text) => TryParse(text, out var v) ? v : null;

    public static bool TryParse(string? text, out SemVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var s = text.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
            s = s[1..];

        var plus = s.IndexOf('+');
        if (plus >= 0)
            s = s[..plus];

        string[] pre = [];
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            var preText = s[(dash + 1)..];
            s = s[..dash];
            pre = preText.Split('.');
            if (pre.Any(p => p.Length == 0 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
                return false;
        }

        var parts = s.Split('.');
        if (parts.Length is < 2 or > 4)
            return false;

        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || parts[i].Length > 9 || !parts[i].All(char.IsAsciiDigit))
                return false;
            numbers[i] = int.Parse(parts[i], System.Globalization.CultureInfo.InvariantCulture);
        }

        version = new SemVersion(numbers[0], numbers[1], numbers[2], numbers[3], pre);
        return true;
    }

    /// <summary>
    /// The running Shepherd Term version as text ("1.0.7"), from the entry assembly (falls back to Core's).
    /// Use this instead of hard-coding a version: release builds set it from the git tag.
    /// </summary>
    public static string CurrentText =>
        (FromAssembly(Assembly.GetEntryAssembly()) ?? FromAssembly(typeof(SemVersion).Assembly))?.ToString() ?? "0.0.0";

    /// <summary>The running app's version from AssemblyInformationalVersion (falls back to the assembly version).</summary>
    public static SemVersion? FromAssembly(Assembly? assembly)
    {
        if (assembly == null)
            return null;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return Parse(informational) ?? Parse(assembly.GetName().Version?.ToString());
    }

    public int CompareTo(SemVersion? other)
    {
        if (other is null) return 1;
        var c = Major.CompareTo(other.Major);
        if (c == 0) c = Minor.CompareTo(other.Minor);
        if (c == 0) c = Patch.CompareTo(other.Patch);
        if (c == 0) c = Revision.CompareTo(other.Revision);
        if (c != 0) return c;

        // A release ranks above any of its pre-releases.
        if (!IsPrerelease) return other.IsPrerelease ? 1 : 0;
        if (!other.IsPrerelease) return -1;

        for (var i = 0; i < Math.Min(Prerelease.Count, other.Prerelease.Count); i++)
        {
            var a = Prerelease[i];
            var b = other.Prerelease[i];
            var aNum = a.All(char.IsAsciiDigit);
            var bNum = b.All(char.IsAsciiDigit);
            if (aNum && bNum)
                c = a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
            else if (aNum != bNum)
                c = aNum ? -1 : 1; // numeric identifiers rank below alphanumeric ones
            else
                c = string.CompareOrdinal(a, b);
            if (c != 0) return c;
        }
        return Prerelease.Count.CompareTo(other.Prerelease.Count);
    }

    public bool Equals(SemVersion? other) => CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is SemVersion v && Equals(v);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Revision, string.Join('.', Prerelease));

    public static bool operator >(SemVersion a, SemVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(SemVersion a, SemVersion b) => a.CompareTo(b) < 0;
    public static bool operator >=(SemVersion a, SemVersion b) => a.CompareTo(b) >= 0;
    public static bool operator <=(SemVersion a, SemVersion b) => a.CompareTo(b) <= 0;

    public override string ToString()
    {
        var core = Revision != 0 ? $"{Major}.{Minor}.{Patch}.{Revision}" : $"{Major}.{Minor}.{Patch}";
        return IsPrerelease ? core + "-" + string.Join('.', Prerelease) : core;
    }
}
