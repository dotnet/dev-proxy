// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevProxy.Logging;

/// <summary>
/// Formats a record matching the JSONL envelope produced by JsonConsoleFormatter:
/// {"type":"...","data":{...},"timestamp":"..."}
/// </summary>
static class JsonOutputRecord
{
    public static string Format(string type, object data)
    {
#pragma warning disable CA1869 // Called at most once per process lifetime
        var jsonlOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
#pragma warning restore CA1869
        var entry = new
        {
            type,
            data = JsonSerializer.SerializeToElement(data, jsonlOptions),
            timestamp = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
        return JsonSerializer.Serialize(entry, jsonlOptions);
    }
}
