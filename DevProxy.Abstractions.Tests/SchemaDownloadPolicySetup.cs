// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using System.Runtime.CompilerServices;

namespace DevProxy.Abstractions.Tests;

internal static class SchemaDownloadPolicySetup
{
    // Tests serve schemas from test URLs with fake HTTP clients, and don't
    // depend on the settings of the current user
#pragma warning disable CA2255 // initializes test-only state for the whole test assembly
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        SchemaDownloadPolicy.UseCallerHttpClient = true;
        SchemaDownloadPolicy.SettingsFilePath = Path.Combine(Path.GetTempPath(), $"devproxy-tests-{Guid.NewGuid()}", UserSettings.FileName);
        SchemaDownloadPolicy.AdditionalTrustedUrlPrefixes = TestTrustedUrlPrefixes;
    }

    internal static readonly string[] TestTrustedUrlPrefixes = ["https://example.com/", "https://schemas.example.test/"];
}
