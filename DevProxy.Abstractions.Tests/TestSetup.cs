// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using System.Runtime.CompilerServices;

namespace DevProxy.Abstractions.Tests;

internal static class TestSetup
{
    // Tests use fake schemas with the same URLs, so they mustn't share
    // a disk cache, and mustn't write to the user's data folder.
    // Tests of the schema cache create their own.
    // They also serve schemas from test domains through the HTTP clients
    // that they pass. Tests of the download policy pass the trusted domains.
    [ModuleInitializer]
    internal static void ConfigureSchemaDownloads()
    {
        SchemaCache.Default = null;
        SchemaNetworkPolicy.DownloadWithCallerClient = true;
        SchemaNetworkPolicy.AlwaysTrustedDomains = ["*"];
    }
}
