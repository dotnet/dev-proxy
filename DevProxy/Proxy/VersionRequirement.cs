// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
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
/// all of them and use || to allow alternatives.
/// </remarks>
static class VersionRequirement
{
    internal const string ConfigKey = "requiredVersion";
    internal const string ReleasesUrl = "https://aka.ms/devproxy/releases";

    private static readonly string[] _operators = [">=", "<=", ">", "<", "=", "^", "~"];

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

        var anySetSatisfied = false;
        foreach (var comparatorSet in range.Split("||"))
        {
            var comparators = GetComparators(comparatorSet);
            if (comparators.Count == 0)
            {
                return false;
            }

            var allSatisfied = true;
            foreach (var comparator in comparators)
            {
                if (!TryIsComparatorSatisfiedBy(comparator, version, out var comparatorSatisfied))
                {
                    return false;
                }
                allSatisfied &= comparatorSatisfied;
            }
            anySetSatisfied |= allSatisfied;
        }

        isSatisfied = anySetSatisfied;
        return true;
    }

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

    private static bool TryIsComparatorSatisfiedBy(string comparator, string version, out bool isSatisfied)
    {
        isSatisfied = false;
        var op = _operators.FirstOrDefault(o => comparator.StartsWith(o, StringComparison.Ordinal)) ?? "=";
        var requiredVersion = comparator.StartsWith(op, StringComparison.Ordinal) ? comparator[op.Length..] : comparator;
        if (!TryParseVersion(requiredVersion, out var required))
        {
            return false;
        }

        var compare = ProxyUtils.CompareSemVer(version, requiredVersion);
        isSatisfied = op switch
        {
            ">=" => compare >= 0,
            "<=" => compare <= 0,
            ">" => compare > 0,
            "<" => compare < 0,
            "=" => compare == 0,
            // ^ and ~ allow updates that don't change the leftmost non-zero part,
            // or the patch version only. Compare the upper bound without the
            // prerelease tag so that, for example, 5.0.0-beta.1 doesn't satisfy ^4.1.0.
            "^" => compare >= 0 && IsBelow(version, GetCaretUpperBound(required)),
            "~" => compare >= 0 && IsBelow(version, new Version(required.Major, required.Minor + 1, 0)),
            _ => false
        };
        return true;
    }

    private static Version GetCaretUpperBound(Version required) =>
        required.Major > 0 ? new(required.Major + 1, 0, 0) :
        required.Minor > 0 ? new(0, required.Minor + 1, 0) :
        new(0, 0, required.Build + 1);

    private static bool IsBelow(string version, Version upperBound) =>
        TryParseVersion(ProxyUtils.NormalizeVersion(version), out var parsed) && parsed < upperBound;

    private static bool TryParseVersion(string version, out Version parsed)
    {
        parsed = new();
        var versionParts = version.TrimStart('v').Split('-', 2);
        if (versionParts is [_, { Length: 0 }])
        {
            return false;
        }

        var numbers = versionParts[0].Split('.');
        if (numbers.Length != 3 ||
            !numbers.All(n => int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            return false;
        }

        parsed = Version.Parse(versionParts[0]);
        return true;
    }
}
