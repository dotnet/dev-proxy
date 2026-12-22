// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Abstractions.Utils;

/// <summary>
/// Outcome of validating a JSON document against a JSON schema.
/// </summary>
public enum SchemaValidationStatus
{
    /// <summary>The document matches the schema, or there was nothing to validate.</summary>
    Valid,

    /// <summary>The document doesn't match the schema.</summary>
    Invalid,

    /// <summary>
    /// The schema couldn't be downloaded or parsed (for example, when there's no network
    /// connection), so the document wasn't validated.
    /// </summary>
    SchemaUnavailable,

    /// <summary>
    /// The schema, or a schema that it references, isn't on a trusted domain, so
    /// it wasn't downloaded and the document wasn't validated. Config files list
    /// the domains they trust in <c>trustedSchemaDomains</c>.
    /// </summary>
    SchemaNotTrusted
}

/// <summary>
/// Result of validating a JSON document against a JSON schema.
/// </summary>
/// <param name="Status">Whether the document is valid, invalid, or couldn't be validated.</param>
/// <param name="Errors">
/// The validation errors when the document is <see cref="SchemaValidationStatus.Invalid"/>, or
/// why the schema couldn't be retrieved when it's <see cref="SchemaValidationStatus.SchemaUnavailable"/>
/// or <see cref="SchemaValidationStatus.SchemaNotTrusted"/>.
/// </param>
public sealed record SchemaValidationResult(SchemaValidationStatus Status, IEnumerable<string> Errors)
{
    /// <summary>
    /// Which copy of the schema the document was validated against, or null if it wasn't validated.
    /// </summary>
    internal SchemaOrigin? Origin { get; init; }

    /// <summary>
    /// How long a pass can be reused: passes against an installed schema, which
    /// doesn't change while Dev Proxy runs, until the document changes, and
    /// passes against a downloaded schema until it's due for an update check.
    /// Passes against a local schema file aren't reused, because the file can change.
    /// </summary>
    internal TimeSpan? PassLifetime => Origin?.Source switch
    {
        SchemaSource.Installed => null,
        SchemaSource.Local => TimeSpan.Zero,
        _ => SchemaCache.MinimumCheckInterval
    };
}

/// <summary>
/// The copy of a schema that a document was validated against: downloaded,
/// cached or installed with Dev Proxy, and when the copy was last confirmed
/// to match the published schema, or for an installed copy, when it was installed.
/// </summary>
internal sealed record SchemaOrigin(Uri Uri, SchemaSource Source, DateTimeOffset? Date);
