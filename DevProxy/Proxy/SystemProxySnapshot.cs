// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DevProxy.State;

namespace DevProxy.Proxy;

/// <summary>
/// The OS proxy settings that were in place before Dev Proxy registered itself as the
/// system proxy, plus the process identity of the instance that did it. Persisted to disk so the
/// settings can be restored even if that instance is killed or crashes.
/// </summary>
internal sealed class SystemProxySnapshot
{
    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("processStartTime")]
    public DateTimeOffset? ProcessStartTime { get; set; }

    internal bool IsOwnerAlive() => StateManager.IsInstanceAlive(new ProxyInstanceState
    {
        Pid = Pid,
        ProcessStartTime = ProcessStartTime,
    });

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("windows")]
    public WindowsProxySettings? Windows { get; set; }

    [JsonPropertyName("macOS")]
    public List<MacOSServiceProxySettings>? MacOS { get; set; }
}

internal sealed class WindowsProxySettings
{
    /// <summary>The previous <c>ProxyEnable</c> registry value; null when the value didn't exist.</summary>
    [JsonPropertyName("proxyEnable")]
    public int? ProxyEnable { get; set; }

    /// <summary>The previous <c>ProxyServer</c> registry value; null when the value didn't exist.</summary>
    [JsonPropertyName("proxyServer")]
    public string? ProxyServer { get; set; }
}

internal sealed class MacOSServiceProxySettings
{
    [JsonPropertyName("service")]
    public string Service { get; set; } = string.Empty;

    [JsonPropertyName("web")]
    public MacOSProxyEndpoint? Web { get; set; }

    [JsonPropertyName("secureWeb")]
    public MacOSProxyEndpoint? SecureWeb { get; set; }
}

internal sealed class MacOSProxyEndpoint
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("server")]
    public string Server { get; set; } = string.Empty;

    [JsonPropertyName("port")]
    public int Port { get; set; }

    /// <summary>Whether the proxy required authentication. Credentials stay in the keychain and aren't captured.</summary>
    [JsonPropertyName("authenticated")]
    public bool Authenticated { get; set; }
}

/// <summary>
/// Reads and writes the <see cref="SystemProxySnapshot"/> file.
/// </summary>
internal static class SystemProxySnapshotStore
{
    private const string FileName = "system-proxy-backup.json";

    private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(StateManager.GetConfigFolder(), FileName);

    /// <summary>
    /// Loads the snapshot. Returns null when there's no snapshot, it's corrupt, or it can't be read.
    /// </summary>
    public static SystemProxySnapshot? Load(string path)
    {
        try
        {
            return LoadOrThrowIfUnreadable(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Loads the snapshot. Returns null when there's no snapshot or it's corrupt, and throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when it exists
    /// but can't be read (e.g. another process locks it), so restoring doesn't mistake it for
    /// a missing snapshot and discard the settings it holds.
    /// </summary>
    public static SystemProxySnapshot? LoadOrThrowIfUnreadable(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SystemProxySnapshot>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void Save(string path, SystemProxySnapshot snapshot)
    {
        var json = JsonSerializer.Serialize(snapshot, _jsonOptions);
        // Called from the synchronous ISystemProxyManager.Enable; the host has no
        // synchronization context, so blocking here can't deadlock.
#pragma warning disable VSTHRD002
        PrivateFiles.WriteAllTextAsync(path, json).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    /// <summary>
    /// Deletes the snapshot file. Throws when the file exists but can't be deleted, so the
    /// caller doesn't report the settings as restored while the snapshot still names an owner.
    /// </summary>
    public static void Delete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Adds the macOS services in <paramref name="current"/> that <paramref name="snapshot"/>
    /// doesn't record yet. Services added after the snapshot was captured still have their own
    /// settings, which taking over the system proxy is about to overwrite.
    /// </summary>
    public static void MergeNewServices(SystemProxySnapshot snapshot, SystemProxySnapshot current)
    {
        if (snapshot.MacOS is null || current.MacOS is null)
        {
            return;
        }

        var recorded = snapshot.MacOS.Select(s => s.Service).ToHashSet(StringComparer.Ordinal);
        snapshot.MacOS.AddRange(current.MacOS.Where(s => !recorded.Contains(s.Service)));
    }
}

/// <summary>
/// Pure helpers for reading and restoring macOS proxy settings with <c>networksetup</c>.
/// </summary>
internal static class MacOSNetworkSetup
{
    public const string Executable = "/usr/sbin/networksetup";

    /// <summary>
    /// Parses <c>networksetup -listallnetworkservices</c>. The first line is an informational
    /// header and services prefixed with <c>*</c> are disabled, so both are skipped.
    /// </summary>
    public static List<string> ParseNetworkServices(string output)
    {
        return [.. output
            .Split('\n')
            .Skip(1)
            .Select(l => l.TrimEnd('\r'))
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith('*', StringComparison.Ordinal))];
    }

    /// <summary>
    /// Parses <c>networksetup -getwebproxy</c> / <c>-getsecurewebproxy</c> output.
    /// </summary>
    public static MacOSProxyEndpoint ParseProxyEndpoint(string output)
    {
        var endpoint = new MacOSProxyEndpoint();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator < 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            switch (key)
            {
                case "Enabled":
                    endpoint.Enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase);
                    break;
                case "Server":
                    endpoint.Server = value;
                    break;
                case "Port":
                    endpoint.Port = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : 0;
                    break;
                case "Authenticated Proxy Enabled":
                    endpoint.Authenticated = value == "1";
                    break;
                default:
                    break;
            }
        }
        return endpoint;
    }

    /// <summary>
    /// Builds the <c>networksetup</c> argument lists that put back a service's previous
    /// proxy server and state. Endpoints without a previous server are turned off.
    /// </summary>
    public static List<string[]> GetRestoreCommands(MacOSServiceProxySettings settings)
    {
        var commands = new List<string[]>();
        AddEndpointCommands(commands, settings.Service, settings.Web, "-setwebproxy", "-setwebproxystate");
        AddEndpointCommands(commands, settings.Service, settings.SecureWeb, "-setsecurewebproxy", "-setsecurewebproxystate");
        return commands;
    }

    /// <summary>
    /// Returns the restored endpoints that required authentication. <c>networksetup</c> can
    /// only turn authentication back on with the password, which stays in the keychain, so
    /// restoring the server turns authentication off and the user has to turn it back on.
    /// </summary>
    public static List<(string Service, string Proxy, MacOSProxyEndpoint Endpoint)> GetAuthenticatedEndpoints(
        IEnumerable<MacOSServiceProxySettings> services)
    {
        var endpoints = new List<(string, string, MacOSProxyEndpoint)>();
        foreach (var settings in services)
        {
            if (IsAuthenticated(settings.Web))
            {
                endpoints.Add((settings.Service, "Web (HTTP)", settings.Web!));
            }
            if (IsAuthenticated(settings.SecureWeb))
            {
                endpoints.Add((settings.Service, "Secure web (HTTPS)", settings.SecureWeb!));
            }
        }
        return endpoints;
    }

    private static bool IsAuthenticated(MacOSProxyEndpoint? endpoint) =>
        endpoint is { Authenticated: true, Port: > 0 } && !string.IsNullOrEmpty(endpoint.Server);

    private static void AddEndpointCommands(
        List<string[]> commands,
        string service,
        MacOSProxyEndpoint? endpoint,
        string setProxyCommand,
        string setStateCommand)
    {
        if (endpoint is null || string.IsNullOrEmpty(endpoint.Server) || endpoint.Port <= 0)
        {
            commands.Add([setStateCommand, service, "off"]);
            return;
        }

        // Setting the server also turns the proxy on, so turn it back off if it was disabled.
        commands.Add([setProxyCommand, service, endpoint.Server, endpoint.Port.ToString(CultureInfo.InvariantCulture)]);
        if (!endpoint.Enabled)
        {
            commands.Add([setStateCommand, service, "off"]);
        }
    }
}
