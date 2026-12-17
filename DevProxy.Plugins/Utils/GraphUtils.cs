// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Models;
using Microsoft.Extensions.Logging;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DevProxy.Plugins.Utils;

sealed class GraphUtils(
    HttpClient httpClient,
    ILogger<GraphUtils> logger)
{
    private static readonly Regex DriveItemPathRegex = new(
        @"^/(?<version>v1\.0|beta)/(?<drive>drive|drives/[^/]+|groups/[^/]+/drive|me/drive|sites/[^/]+/drive|users/[^/]+/drive)/(?:root|items/[^/]+|special/[^/]+):/",
        RegexOptions.IgnoreCase);

    private readonly HttpClient _httpClient = httpClient;
    private readonly ILogger _logger = logger;

    // throttle requests per workload
    public static string BuildThrottleKey(IHttpRequest r) => BuildThrottleKey(new Uri(r.OriginalUrl));

    public static string BuildThrottleKey(Uri uri)
    {
        if (uri.Segments.Length < 3)
        {
            return uri.Host;
        }

        // first segment is /
        // second segment is Graph version (v1.0, beta)
        // third segment is the workload (users, groups, etc.)
        // segment can end with / if there are other segments following
        var workload = uri.Segments[2].Trim('/');

        // TODO: handle 'me' which is a proxy to other resources

        return workload;
    }

    internal static string GetScopeTypeString(GraphPermissionsType type)
    {
        return type switch
        {
            GraphPermissionsType.Application => "Application",
            GraphPermissionsType.Delegated => "DelegatedWork",
            _ => throw new InvalidOperationException($"Unknown scope type: {type}")
        };
    }

    internal async Task<IEnumerable<string>> UpdateUserScopesAsync(IEnumerable<string> minimalScopes, IEnumerable<MethodAndUrl> endpoints, GraphPermissionsType permissionsType)
    {
        var userEndpoints = endpoints.Where(e =>
            e.Url.Contains("/users/{", StringComparison.OrdinalIgnoreCase) ||
            e.Url.Contains("/users(", StringComparison.OrdinalIgnoreCase));
        if (!userEndpoints.Any())
        {
            return minimalScopes;
        }

        var newMinimalScopes = new HashSet<string>(minimalScopes);

        var url = $"https://graph-devx-api.microsoft.com/permissions?scopeType={GetScopeTypeString(permissionsType)}";
        var urls = userEndpoints.Select(e =>
        {
            _logger.LogDebug("Getting permissions for {Method} {Url}", e.Method, e.Url);
            return $"{url}&requesturl={e.Url}&method={e.Method}";
        });
        var tasks = urls.Select(async u =>
        {
            _logger.LogTrace("Calling {Url}...", u);
            try
            {
                return await _httpClient.GetFromJsonAsync<GraphPermissionInfo[]>(u);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Failed to get permissions for {Url}", u);
                return null;
            }
        }).ToArray();
        var results = await Task.WhenAll(tasks);

        foreach (var response in results)
        {
            if (response is null)
            {
                continue;
            }

            // there's only one scope so it must be minimal already
            if (response.Length < 2)
            {
                continue;
            }

            if (newMinimalScopes.Contains(response[0].Value))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Replacing scope {Old} with {New}", response[0].Value, response[1].Value);
                }
                _ = newMinimalScopes.Remove(response[0].Value);
                _ = newMinimalScopes.Add(response[1].Value);
            }
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Updated minimal scopes. Original: {Original}, New: {New}", string.Join(", ", minimalScopes), string.Join(", ", newMinimalScopes));
        }

        return newMinimalScopes;
    }

    /// <summary>
    /// Returns permissions and type (delegated or application) from the bearer token
    /// in the specified Authorization header value. Returns null type and no permissions
    /// if the header is missing or the token can't be read as a JWT.
    /// </summary>
    internal static (GraphPermissionsType? Type, IEnumerable<string> Permissions) GetPermissionsFromAuthorizationHeader(string? authorizationHeader)
    {
        if (string.IsNullOrEmpty(authorizationHeader))
        {
            return (null, []);
        }

        var token = authorizationHeader.Replace("Bearer ", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        if (token.Split('.').Length != 3)
        {
            return (null, []);
        }

        try
        {
            var jwtSecurityToken = new JwtSecurityTokenHandler().ReadJwtToken(token);

            var scopeClaim = jwtSecurityToken.Claims.FirstOrDefault(c => c.Type == "scp");
            if (scopeClaim is not null)
            {
                return (GraphPermissionsType.Delegated, scopeClaim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            }

            // possibly an application token; roles is an array
            var roles = jwtSecurityToken.Claims
                .Where(c => c.Type == "roles")
                .Select(c => c.Value)
                .ToArray();
            return (GraphPermissionsType.Application, roles);
        }
        catch
        {
            return (null, []);
        }
    }

    internal static (string[] UserIdentifiers, string? TenantId) GetUserInfoFromAuthorizationHeader(string? authorizationHeader)
    {
        if (string.IsNullOrEmpty(authorizationHeader))
        {
            return ([], null);
        }

        var token = authorizationHeader.Replace("Bearer ", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        if (token.Split('.').Length != 3)
        {
            return ([], null);
        }

        try
        {
            var jwtSecurityToken = new JwtSecurityTokenHandler().ReadJwtToken(token);
            var userIdentifiers = jwtSecurityToken.Claims
                .Where(c => c.Type is "oid" or "upn" or "preferred_username" && !string.IsNullOrEmpty(c.Value))
                .Select(c => c.Value)
                .ToArray();
            var tenantId = jwtSecurityToken.Claims.FirstOrDefault(c => c.Type == "tid")?.Value;
            return (userIdentifiers, tenantId);
        }
        catch
        {
            return ([], null);
        }
    }

    internal static string GetTokenizedUrl(string absoluteUrl)
    {
        absoluteUrl = CanonicalizeDriveItemPathUrl(absoluteUrl);
        var sanitizedUrl = ProxyUtils.SanitizeUrl(absoluteUrl);
        return "/" + string.Concat(new Uri(sanitizedUrl).Segments.Skip(2).Select(Uri.UnescapeDataString));
    }

    private static string CanonicalizeDriveItemPathUrl(string absoluteUrl)
    {
        var uri = new Uri(absoluteUrl);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var match = DriveItemPathRegex.Match(path);
        if (!match.Success)
        {
            return absoluteUrl;
        }

        var suffixDelimiterIndex = path.IndexOf(":/", match.Index + match.Length, StringComparison.Ordinal);
        var suffix = suffixDelimiterIndex < 0 ? string.Empty : path[(suffixDelimiterIndex + 1)..];
        var drive = match.Groups["drive"].Value;
        if (drive.Equals("drive", StringComparison.OrdinalIgnoreCase))
        {
            drive = "me/drive";
        }

        var canonicalPath = $"/{match.Groups["version"].Value}/{drive}/items/{{id}}{suffix}";
        return $"{uri.GetLeftPart(UriPartial.Authority)}{canonicalPath}{uri.Query}";
    }

    internal static MethodAndUrl[] GetRequestsFromBatch(string batchBody, string graphVersion, string graphHostName)
    {
        var requests = new List<MethodAndUrl>();

        if (string.IsNullOrEmpty(batchBody))
        {
            return [.. requests];
        }

        try
        {
            var batch = JsonSerializer.Deserialize<GraphBatchRequestPayload>(batchBody, ProxyUtils.JsonSerializerOptions);
            if (batch == null)
            {
                return [.. requests];
            }

            foreach (var request in batch.Requests)
            {
                try
                {
                    var method = request.Method;
                    var url = request.Url;
                    var absoluteUrl = $"https://{graphHostName}/{graphVersion}{url}";
                    MethodAndUrl methodAndUrl = new(Method: method, Url: GetTokenizedUrl(absoluteUrl));
                    requests.Add(methodAndUrl);
                }
                catch { }
            }
        }
        catch { }

        return [.. requests];
    }
}