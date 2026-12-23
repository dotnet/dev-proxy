// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// A <see cref="FactAttribute"/> that is skipped when <c>curl</c> isn't on <c>PATH</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequiresCurlFactAttribute : FactAttribute
{
    public static string Executable => OperatingSystem.IsWindows() ? "curl.exe" : "curl";

    public RequiresCurlFactAttribute()
    {
        var found = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, Executable)));
        if (!found)
        {
            Skip = "Requires curl on PATH.";
        }
    }
}
