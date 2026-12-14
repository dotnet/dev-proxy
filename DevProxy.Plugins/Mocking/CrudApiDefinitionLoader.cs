// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace DevProxy.Plugins.Mocking;

internal sealed class CrudApiDefinitionLoader(
    HttpClient httpClient,
    ILogger<CrudApiDefinitionLoader> logger,
    CrudApiConfiguration configuration,
    IProxyConfiguration proxyConfiguration) :
    BaseLoader(httpClient, logger, proxyConfiguration)
{
    private readonly CrudApiConfiguration _configuration = configuration;

    protected override string FilePath => _configuration.ApiFile;

    protected override void LoadData(Stream fileContents)
    {
        try
        {
            using var reader = new StreamReader(fileContents);
            var apiDefinition = reader.ReadToEnd();
            var apiDefinitionConfig = JsonSerializer.Deserialize<CrudApiConfiguration>(apiDefinition, ProxyUtils.JsonSerializerOptions);
            var resource = JsonSerializer.Deserialize<CrudApiResourceOptions>(apiDefinition, ProxyUtils.JsonSerializerOptions) ?? new();
            ValidateResourceRules(resource);
            // Removing null entries from roles/scopes that contain only nulls would
            // leave them empty, which disables the permission check. Reject such
            // files instead of silently allowing any token.
            var invalidPermissions = GetPermissionsWithOnlyNullEntries(apiDefinitionConfig).ToArray();
            if (invalidPermissions.Length > 0)
            {
                Logger.LogError(
                    "{ApiFile} contains permissions with only null entries: {Permissions}. Specify at least one role or scope, or remove the property. API definition not loaded",
                    _configuration.ApiFile,
                    string.Join(", ", invalidPermissions));
                return;
            }
            RemoveNullEntries(apiDefinitionConfig);
            _configuration.BaseUrl = apiDefinitionConfig?.BaseUrl ?? string.Empty;
            _configuration.DataFile = apiDefinitionConfig?.DataFile ?? string.Empty;
            _configuration.Auth = apiDefinitionConfig?.Auth ?? CrudApiAuthType.None;
            _configuration.EntraAuthConfig = apiDefinitionConfig?.EntraAuthConfig;
            _configuration.ApiKeyAuthConfig = apiDefinitionConfig?.ApiKeyAuthConfig;
            _configuration.Resource = resource;

            var configResponses = apiDefinitionConfig?.Actions;
            if (configResponses is not null)
            {
                _configuration.Actions = configResponses;
                foreach (var action in _configuration.Actions)
                {
                    if (string.IsNullOrEmpty(action.Method))
                    {
                        action.Method = action.Action switch
                        {
                            CrudApiActionType.Create => "POST",
                            CrudApiActionType.GetAll => "GET",
                            CrudApiActionType.GetOne => "GET",
                            CrudApiActionType.GetMany => "GET",
                            CrudApiActionType.Merge => "PATCH",
                            CrudApiActionType.Update => "PUT",
                            CrudApiActionType.Delete => "DELETE",
                            _ => throw new InvalidOperationException($"Unknown action type {action.Action}")
                        };
                    }
                }
                if (Logger.IsEnabled(LogLevel.Information))
                {
                    Logger.LogInformation("{ConfigResponseCount} actions for CRUD API loaded from {ApiFile}", configResponses.Count(), _configuration.ApiFile);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An error has occurred while reading {ApiFile}", _configuration.ApiFile);
        }
    }

    private void ValidateResourceRules(CrudApiResourceOptions resource)
    {
        if (resource.Generated is not null)
        {
            foreach (var (property, token) in resource.Generated.Where(g => !CrudApiResourceRules.IsGeneratorToken(g.Value)))
            {
                Logger.LogWarning(
                    "Ignoring generated property {Property} in {ApiFile}: unknown value {Token}. Use {Sequence}, {Uuid} or {Now}",
                    property, _configuration.ApiFile, token,
                    CrudApiResourceRules.SequenceToken, CrudApiResourceRules.UuidToken, CrudApiResourceRules.NowToken);
            }
            resource.Generated = resource.Generated
                .Where(g => CrudApiResourceRules.IsGeneratorToken(g.Value))
                .ToDictionary();
        }

        if (resource.ValidationErrorStatus is < 400 or > 599)
        {
            Logger.LogWarning(
                "validationErrorStatus {Status} in {ApiFile} isn't an error status code. Using 422 instead",
                resource.ValidationErrorStatus, _configuration.ApiFile);
            resource.ValidationErrorStatus = 422;
        }

        if (resource.Pagination is { } pagination)
        {
            if (pagination.PageSize < 1)
            {
                Logger.LogWarning(
                    "pagination.pageSize {PageSize} in {ApiFile} must be greater than 0. Using 30 instead",
                    pagination.PageSize, _configuration.ApiFile);
                pagination.PageSize = 30;
            }
            if (string.IsNullOrEmpty(pagination.PageParam))
            {
                pagination.PageParam = "page";
            }
            if (string.IsNullOrEmpty(pagination.PerPageParam))
            {
                pagination.PerPageParam = "per_page";
            }
        }
    }

    private static IEnumerable<string> GetPermissionsWithOnlyNullEntries(CrudApiConfiguration? config)
    {
        if (config is null)
        {
            return [];
        }

        var authConfigs = new List<(string Path, CrudApiEntraAuth? AuthConfig)> { ("entraAuthConfig", config.EntraAuthConfig) };
        authConfigs.AddRange((config.Actions ?? []).Select((a, i) => ($"actions[{i}].entraAuthConfig", a?.EntraAuthConfig)));

        return authConfigs
            .Where(c => c.AuthConfig is not null)
            .SelectMany(c => new[]
            {
                (Path: $"{c.Path}.roles", Values: c.AuthConfig!.Roles),
                (Path: $"{c.Path}.scopes", Values: c.AuthConfig!.Scopes)
            })
            .Where(p => p.Values is not null && p.Values.Any() && p.Values.All(v => v is null))
            .Select(p => p.Path);
    }
}
