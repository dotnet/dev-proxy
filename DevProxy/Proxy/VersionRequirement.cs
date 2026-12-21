// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace DevProxy.Proxy;

/// <summary>
/// Checks the Dev Proxy version required by the requiredVersion setting in the
/// configuration file, so that everyone working on a project uses the same version.
/// </summary>
/// <remarks>
/// Supports a subset of npm's semver range syntax with full major.minor.patch versions:
/// an exact version (4.1.0, =4.1.0), comparators (&gt;=4.1.0, &gt;4.1.0, &lt;=4.1.0, &lt;5.0.0),
/// caret (^4.1.0) and tilde (~4.1.0) ranges. Separate comparators with spaces to require
/// all of them and use || to allow alternatives. Ranges match like npm's node-semver
/// with includePrerelease: versions, including prereleases, are compared by SemVer 2.0.0
/// precedence, so 4.2.0-beta.1 satisfies ^4.1.0. Caret and tilde ranges exclude
/// prereleases of their upper bound, so ^4.1.0 means &gt;=4.1.0 &lt;5.0.0-0 and
/// 5.0.0-beta.1 doesn't satisfy it.
/// </remarks>
static class VersionRequirement
{
    internal const string ConfigKey = "requiredVersion";
    internal const string ReleasesUrl = "https://aka.ms/devproxy/releases";

    private static readonly string[] _operators = [">=", "<=", ">", "<", "=", "^", "~"];
    private static readonly string[] _lowestPrerelease = ["0"];

    internal static string? GetError(IProxyConfiguration proxyConfiguration) =>
        proxyConfiguration is ProxyConfiguration { RequiredVersion: var requiredVersion }
            ? GetError(requiredVersion, ProxyUtils.ProductVersion)
            : null;

    /// <summary>
    /// Returns an error message if the installed version doesn't satisfy the
    /// required version or if the required version is invalid. Returns null if
    /// no version is required or the installed version satisfies it.
    /// </summary>
    internal static string? GetError(string? requiredVersion, string installedVersion)
    {
        if (string.IsNullOrWhiteSpace(requiredVersion))
        {
            return null;
        }

        if (!TryIsSatisfiedBy(requiredVersion, installedVersion, out var isSatisfied))
        {
            return $"'{requiredVersion}' is not a valid value for '{ConfigKey}' in the configuration file. Specify a version like 4.1.0 or a range like >=4.1.0 <5.0.0.";
        }

        return isSatisfied
            ? null
            : $"This configuration requires Dev Proxy {requiredVersion.Trim()}, but version {installedVersion} is installed. Install a matching version from {ReleasesUrl} or update '{ConfigKey}' in the configuration file.";
    }

    /// <summary>
    /// Checks if the version satisfies the range. Returns false if the range is invalid.
    /// </summary>
    internal static bool TryIsSatisfiedBy(string range, string version, out bool isSatisfied)
    {
        isSatisfied = false;
        if (string.IsNullOrWhiteSpace(range))
        {
            return false;
        }

        var installed = SemVersion.TryParse(version, out var parsedVersion) ? parsedVersion : null;
        var anySetSatisfied = false;
        foreach (var comparatorSet in range.Split("||"))
        {
            var comparators = GetComparators(comparatorSet);
            if (comparators.Count == 0)
            {
                return false;
            }

            var allSatisfied = installed is not null;
            foreach (var comparator in comparators)
            {
                if (!TryParseComparator(comparator, out var op, out var required))
                {
                    return false;
                }

                if (installed is null)
                {
                    continue;
                }

                allSatisfied &= IsComparatorSatisfiedBy(op, required, installed);
            }
            anySetSatisfied |= allSatisfied;
        }

        isSatisfied = anySetSatisfied;
        return true;
    }

    /// <summary>
    /// Checks if the version or any of its prereleases satisfies the range, for
    /// example for a schema version, because prereleases like 4.2.0-beta.1 use
    /// the schemas of their stable version 4.2.0. Returns false if the range is invalid.
    /// </summary>
    internal static bool TryIsSatisfiedByAnyBuildOf(string range, string version, out bool isSatisfied)
    {
        isSatisfied = false;
        if (string.IsNullOrWhiteSpace(range))
        {
            return false;
        }

        SemVersion? stable = null;
        if (SemVersion.TryParse(version, out var parsedVersion))
        {
            stable = new(parsedVersion.Major, parsedVersion.Minor, parsedVersion.Patch);
        }

        var anySetSatisfied = false;
        foreach (var comparatorSet in range.Split("||"))
        {
            var comparators = GetComparators(comparatorSet);
            if (comparators.Count == 0)
            {
                return false;
            }

            if (stable is null)
            {
                foreach (var comparator in comparators)
                {
                    if (!TryParseComparator(comparator, out _, out _))
                    {
                        return false;
                    }
                }
                continue;
            }

            // the builds of a version range from its lowest prerelease to the version itself
            var lower = (Version: new SemVersion(stable.Major, stable.Minor, stable.Patch, _lowestPrerelease), IsExclusive: false);
            var upper = (Version: stable, IsExclusive: false);
            foreach (var comparator in comparators)
            {
                if (!TryParseComparator(comparator, out var op, out var required))
                {
                    return false;
                }

                foreach (var bound in GetBounds(op, required))
                {
                    if (bound.IsLower)
                    {
                        var compare = bound.Version.CompareTo(lower.Version);
                        if (compare > 0 || (compare == 0 && bound.IsExclusive))
                        {
                            lower = (bound.Version, bound.IsExclusive);
                        }
                    }
                    else
                    {
                        var compare = bound.Version.CompareTo(upper.Version);
                        if (compare < 0 || (compare == 0 && bound.IsExclusive))
                        {
                            upper = (bound.Version, bound.IsExclusive);
                        }
                    }
                }
            }

            var lowerToUpper = lower.Version.CompareTo(upper.Version);
            anySetSatisfied |= lowerToUpper < 0 || (lowerToUpper == 0 && !lower.IsExclusive && !upper.IsExclusive);
        }

        isSatisfied = anySetSatisfied;
        return true;
    }

    private static IEnumerable<(SemVersion Version, bool IsLower, bool IsExclusive)> GetBounds(string op, SemVersion required) =>
        op switch
        {
            ">=" => [(required, true, false)],
            ">" => [(required, true, true)],
            "<=" => [(required, false, false)],
            "<" => [(required, false, true)],
            "^" => [(required, true, false), (GetCaretUpperBound(required), false, true)],
            "~" => [(required, true, false), (new(required.Major, required.Minor + 1, 0, _lowestPrerelease), false, true)],
            _ => [(required, true, false), (required, false, false)]
        };

    // Splits a space-separated comparator set, joining operators followed
    // by a space with their version, for example ">= 4.1.0".
    private static List<string> GetComparators(string comparatorSet)
    {
        var comparators = new List<string>();
        var pendingOperator = string.Empty;
        foreach (var token in comparatorSet.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (_operators.Contains(token))
            {
                if (pendingOperator.Length > 0)
                {
                    // two operators in a row make the comparator invalid
                    comparators.Add(pendingOperator + token);
                }
                pendingOperator = token;
                continue;
            }

            comparators.Add(pendingOperator + token);
            pendingOperator = string.Empty;
        }

        if (pendingOperator.Length > 0)
        {
            comparators.Add(pendingOperator);
        }

        return comparators;
    }

    private static bool TryParseComparator(string comparator, out string op, [NotNullWhen(true)] out SemVersion? required)
    {
        op = _operators.FirstOrDefault(o => comparator.StartsWith(o, StringComparison.Ordinal)) ?? "=";
        var requiredVersion = comparator.StartsWith(op, StringComparison.Ordinal) ? comparator[op.Length..] : comparator;
        return SemVersion.TryParse(requiredVersion, out required);
    }

    private static bool IsComparatorSatisfiedBy(string op, SemVersion required, SemVersion version)
    {
        var compare = version.CompareTo(required);
        return op switch
        {
            ">=" => compare >= 0,
            "<=" => compare <= 0,
            ">" => compare > 0,
            "<" => compare < 0,
            "=" => compare == 0,
            // ^ and ~ allow updates that don't change the leftmost non-zero part,
            // or the patch version only. Like node-semver, the upper bound is the
            // lowest prerelease of the next version, so it excludes its prereleases.
            "^" => compare >= 0 && version.CompareTo(GetCaretUpperBound(required)) < 0,
            "~" => compare >= 0 && version.CompareTo(new(required.Major, required.Minor + 1, 0, _lowestPrerelease)) < 0,
            _ => false
        };
    }

    private static SemVersion GetCaretUpperBound(SemVersion required) =>
        required.Major > 0 ? new(required.Major + 1, 0, 0, _lowestPrerelease) :
        required.Minor > 0 ? new(0, required.Minor + 1, 0, _lowestPrerelease) :
        new(0, 0, required.Patch + 1, _lowestPrerelease);

    // A SemVer 2.0.0 version with an optional v prefix. Build metadata is ignored.
    private sealed class SemVersion(long major, long minor, long patch, string[] prerelease)
    {
        public long Major { get; } = major;
        public long Minor { get; } = minor;
        public long Patch { get; } = patch;
        public string[] Prerelease { get; } = prerelease;

        public SemVersion(long major, long minor, long patch) : this(major, minor, patch, []) { }

        public static bool TryParse(string value, [NotNullWhen(true)] out SemVersion? version)
        {
            version = null;
            var text = value.Trim();
            if (text.StartsWith('v', StringComparison.Ordinal))
            {
                text = text[1..];
            }

            var buildIndex = text.IndexOf('+', StringComparison.Ordinal);
            if (buildIndex >= 0)
            {
                if (!AreValidIdentifiers(text[(buildIndex + 1)..].Split('.'), checkLeadingZeros: false))
                {
                    return false;
                }
                text = text[..buildIndex];
            }

            string[] prerelease = [];
            var prereleaseIndex = text.IndexOf('-', StringComparison.Ordinal);
            if (prereleaseIndex >= 0)
            {
                prerelease = text[(prereleaseIndex + 1)..].Split('.');
                if (!AreValidIdentifiers(prerelease, checkLeadingZeros: true))
                {
                    return false;
                }
                text = text[..prereleaseIndex];
            }

            var numbers = text.Split('.');
            if (numbers.Length != 3 || !numbers.All(IsNumericIdentifier))
            {
                return false;
            }

            var parsed = new long[3];
            for (var i = 0; i < 3; i++)
            {
                if (!long.TryParse(numbers[i], NumberStyles.None, CultureInfo.InvariantCulture, out parsed[i]))
                {
                    return false;
                }
            }

            version = new(parsed[0], parsed[1], parsed[2], prerelease);
            return true;
        }

        private int CompareCoreTo(SemVersion other)
        {
            var result = Major.CompareTo(other.Major);
            if (result == 0)
            {
                result = Minor.CompareTo(other.Minor);
            }
            if (result == 0)
            {
                result = Patch.CompareTo(other.Patch);
            }
            return result;
        }

        public int CompareTo(SemVersion other)
        {
            var result = CompareCoreTo(other);
            if (result != 0)
            {
                return result;
            }

            // a version without a prerelease has higher precedence
            if (Prerelease.Length == 0 || other.Prerelease.Length == 0)
            {
                return other.Prerelease.Length.CompareTo(Prerelease.Length);
            }

            for (var i = 0; i < Math.Min(Prerelease.Length, other.Prerelease.Length); i++)
            {
                result = ComparePrereleaseIdentifiers(Prerelease[i], other.Prerelease[i]);
                if (result != 0)
                {
                    return result;
                }
            }
            return Prerelease.Length.CompareTo(other.Prerelease.Length);
        }

        // Numeric identifiers compare numerically and have lower precedence
        // than alphanumeric identifiers, which compare in ASCII order.
        private static int ComparePrereleaseIdentifiers(string a, string b)
        {
            var aIsNumeric = a.All(char.IsAsciiDigit);
            var bIsNumeric = b.All(char.IsAsciiDigit);
            return (aIsNumeric, bIsNumeric) switch
            {
                (true, true) => a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(a, b)
            };
        }

        private static bool AreValidIdentifiers(string[] identifiers, bool checkLeadingZeros) =>
            identifiers.All(i =>
                i.Length > 0 &&
                i.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
                (!checkLeadingZeros || !i.All(char.IsAsciiDigit) || IsNumericIdentifier(i)));

        private static bool IsNumericIdentifier(string value) =>
            value.Length > 0 && value.All(char.IsAsciiDigit) && (value.Length == 1 || value[0] != '0');
    }
}
