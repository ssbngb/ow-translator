using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace OwTranslator.App.Updates;

internal sealed partial class ReleaseVersion(BigInteger major, BigInteger minor, BigInteger patch, string[] prerelease)
    : IComparable<ReleaseVersion>
{
    internal bool IsPrerelease => prerelease.Length > 0;

    [GeneratedRegex(@"\A[vV]?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    internal static bool TryParse(string? value, [NotNullWhen(true)] out ReleaseVersion? version)
    {
        version = null;
        if (value == null || value.Length > 128) return false;
        var match = Pattern().Match(value);
        if (!match.Success) return false;
        string[] labels = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : [];
        if (labels.Any(label => IsNumeric(label) && label.Length > 1 && label[0] == '0')) return false;
        version = new(BigInteger.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            BigInteger.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            BigInteger.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture), labels);
        return true;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other == null) return 1;
        int result = major.CompareTo(other.Major);
        if (result == 0) result = minor.CompareTo(other.Minor);
        if (result == 0) result = patch.CompareTo(other.Patch);
        if (result != 0) return result;
        if (!IsPrerelease || !other.IsPrerelease) return other.IsPrerelease.CompareTo(IsPrerelease);
        for (int i = 0; i < Math.Min(prerelease.Length, other.Labels.Length); i++)
        {
            string a = prerelease[i], b = other.Labels[i];
            bool aNumeric = IsNumeric(a), bNumeric = IsNumeric(b);
            result = aNumeric && bNumeric
                ? BigInteger.Parse(a, CultureInfo.InvariantCulture).CompareTo(BigInteger.Parse(b, CultureInfo.InvariantCulture))
                : aNumeric != bNumeric ? (aNumeric ? -1 : 1) : string.CompareOrdinal(a, b);
            if (result != 0) return result;
        }
        return prerelease.Length.CompareTo(other.Labels.Length);
    }

    private BigInteger Major => major;
    private BigInteger Minor => minor;
    private BigInteger Patch => patch;
    private string[] Labels => prerelease;
    private static bool IsNumeric(string value) => value.All(character => character is >= '0' and <= '9');
}
