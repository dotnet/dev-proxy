// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DevProxy.Integration.Tests;

/// <summary>
/// Records the OTLP/HTTP exports it receives. Protobuf stores strings as raw UTF-8,
/// so tests can check exported attribute values with a text search of each body.
/// </summary>
internal sealed class FakeOtlpCollector : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<(string Path, string Body)> _exports;

    public string Endpoint { get; }

    private FakeOtlpCollector(WebApplication app, string endpoint, ConcurrentQueue<(string Path, string Body)> exports)
    {
        _app = app;
        Endpoint = endpoint;
        _exports = exports;
    }

    public static async Task<FakeOtlpCollector> StartAsync()
    {
        var port = NetUtil.GetFreePort();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        _ = builder.WebHost.UseKestrelCore();
        _ = builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(System.Net.IPAddress.Loopback, port, listen =>
                listen.Protocols = HttpProtocols.Http1));

        var app = builder.Build();
        var exports = new ConcurrentQueue<(string Path, string Body)>();
        app.Run(async ctx =>
        {
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body).ConfigureAwait(false);
            exports.Enqueue((ctx.Request.Path, Encoding.UTF8.GetString(body.ToArray())));
            ctx.Response.StatusCode = StatusCodes.Status200OK;
        });

        await app.StartAsync().ConfigureAwait(false);
        return new FakeOtlpCollector(app, $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}", exports);
    }

    public bool Received(string path, string value) =>
        _exports.Any(e => e.Path == path && e.Body.Contains(value, StringComparison.Ordinal));

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
