// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Runtime.CompilerServices;
using Xunit;

namespace DevProxy.Tests;

public sealed class BaseLoaderSchemaValidationTests : IDisposable
{
    private const string Schema = """{ "properties": { "name": { "type": "string" } } }""";
    // unique per test, because downloaded schemas are cached per process
    private readonly string _schemaUrl = $"https://schemas.example.test/mocks-{Guid.NewGuid()}.schema.json";
    // Doesn't match the schema, which requires name to be a string
    private string Contents => $$"""{ "$schema": "{{_schemaUrl}}", "name": 1 }""";
    private readonly string _folder = Directory.CreateTempSubdirectory("devproxy-loader").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public async Task LoadsFileWithWarningWhenSchemaCannotBeRetrieved()
    {
        var logger = new RecordingLogger();

        var loader = await LoadAsync(_ => throw new HttpRequestException("Connection refused"), logger);

        Assert.NotNull(loader.Contents);
        Assert.Contains(logger.Messages, m => m.LogLevel == LogLevel.Warning && m.Message.Contains("Connection refused", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.LogLevel >= LogLevel.Error);
    }

    [Fact]
    public async Task DoesNotLoadFileThatDoesNotMatchSchema()
    {
        var logger = new RecordingLogger();

        var loader = await LoadAsync(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) }, logger);

        Assert.Null(loader.Contents);
        Assert.Contains(logger.Messages, m => m.LogLevel == LogLevel.Error);
    }

    [Fact]
    public async Task DoesNotLoadFileWhenCanceledWhileRetrievingSchema()
    {
        var logger = new RecordingLogger();
        using var cts = new CancellationTokenSource();

        var loader = await LoadAsync(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }, logger, cancellationToken: cts.Token);

        Assert.Null(loader.Contents);
        Assert.DoesNotContain(logger.Messages, m => m.LogLevel >= LogLevel.Warning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AppliesNewestDataWhenFileChangesWhileRetrievingSchema(bool schemaAvailable)
    {
        var timeout = TimeSpan.FromSeconds(10);
        var initialContents = $$"""{ "$schema": "{{_schemaUrl}}", "name": "initial" }""";
        var intermediateContents = $$"""{ "$schema": "{{_schemaUrl}}", "name": "intermediate" }""";
        var updatedContents = $$"""{ "$schema": "{{_schemaUrl}}", "name": "updated" }""";
        var path = Path.Combine(_folder, "mocks.json");
        var replacementPath = Path.Combine(_folder, "replacement.json");
        await File.WriteAllTextAsync(path, initialContents, CancellationToken.None);
        await File.WriteAllTextAsync(replacementPath, updatedContents, CancellationToken.None);

        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFirstRequest = new SemaphoreSlim(0, 1);
        var requestCount = 0;
        using var handler = new AsyncHttpMessageHandler(async _ =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                firstRequestStarted.SetResult();
                await releaseFirstRequest.WaitAsync();
            }
            return schemaAvailable
                ? new(HttpStatusCode.OK) { Content = new StringContent(Schema) }
                : throw new HttpRequestException("Connection refused");
        });
        using var httpClient = new HttpClient(handler);
        using var loader = new TestLoader(httpClient, new RecordingLogger(), path);

        // Drive the same load path as the watcher without relying on native notifications.
        var initialLoad = LoadFileContentsAsync(loader, CancellationToken.None);
        Task reload;
        try
        {
            await firstRequestStarted.Task.WaitAsync(timeout);
            await File.WriteAllTextAsync(path, intermediateContents, CancellationToken.None);
            reload = LoadFileContentsAsync(loader, CancellationToken.None);

            // Replace rather than rewrite so an already-open snapshot would still read the intermediate data.
            File.Move(replacementPath, path, overwrite: true);
        }
        finally
        {
            _ = releaseFirstRequest.Release();
        }

        await Task.WhenAll(initialLoad, reload).WaitAsync(timeout);
        Assert.Equal([initialContents, updatedContents], loader.LoadedContents);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern Task LoadFileContentsAsync(BaseLoader loader, CancellationToken cancellationToken);

    [Theory]
    [InlineData("""[{ "id": 3 }] { "extra": true }""")]
    [InlineData("""{ "name": "a" } { "extra": true }""")]
    public async Task DoesNotLoadInvalidJsonWithoutSchemaReference(string contents)
    {
        var logger = new RecordingLogger();

        var loader = await LoadAsync(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) }, logger, contents: contents);

        Assert.Null(loader.Contents);
        Assert.Contains(logger.Messages, m => m.LogLevel == LogLevel.Error);
    }

    [Theory]
    [InlineData("""{ "$schema": null, "name": }""")]
    [InlineData("""{ "$schema": "", "name": }""")]
    public async Task DoesNotLoadInvalidJsonAfterEmptySchemaReference(string contents)
    {
        var logger = new RecordingLogger();

        var loader = await LoadAsync(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) }, logger, contents: contents);

        Assert.Null(loader.Contents);
        Assert.Contains(logger.Messages, m => m.LogLevel == LogLevel.Error);
    }

    [Fact]
    public async Task DoesNotLoadInvalidJsonWhenSchemaCannotBeRetrieved()
    {
        var logger = new RecordingLogger();

        var loader = await LoadAsync(_ => throw new HttpRequestException("Connection refused"), logger, contents: $$"""{ "$schema": "{{_schemaUrl}}", "name": }""");

        Assert.Null(loader.Contents);
        Assert.Contains(logger.Messages, m => m.LogLevel == LogLevel.Error);
    }

    [Fact]
    public async Task KeepsLoadedDataWhenReloadedFileIsInvalidJson()
    {
        var timeout = TimeSpan.FromSeconds(10);
        const string validContents = """[{ "id": 2, "name": "reloaded" }]""";
        var path = Path.Combine(_folder, "items.json");
        await File.WriteAllTextAsync(path, validContents, CancellationToken.None);
        using var handler = new FakeHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) });
        using var httpClient = new HttpClient(handler);
        var errorLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new ErrorSignalingLogger(errorLogged);
        using var loader = new TestLoader(httpClient, logger, path);
        await loader.InitFileWatcherAsync(CancellationToken.None);
        Assert.Equal(validContents, loader.Contents);

        await File.WriteAllTextAsync(path, """[{ "id": 3, "name": "invalid" }] { "extra": true }""", CancellationToken.None);
        await errorLogged.Task.WaitAsync(timeout);

        Assert.Equal(validContents, loader.Contents);
        Assert.Equal([validContents], loader.LoadedContents);
    }

    [Fact]
    public async Task KeepsLoadedDataWhenReloadedFileIsInvalidJsonThatMatchesSchema()
    {
        var timeout = TimeSpan.FromSeconds(10);
        var validContents = $$"""{ "$schema": "{{_schemaUrl}}", "name": "previous" }""";
        var path = Path.Combine(_folder, "mocks.json");
        await File.WriteAllTextAsync(path, validContents, CancellationToken.None);
        using var handler = new FakeHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) });
        using var httpClient = new HttpClient(handler);
        var errorLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new ErrorSignalingLogger(errorLogged);
        using var loader = new TestLoader(httpClient, logger, path);
        await loader.InitFileWatcherAsync(CancellationToken.None);
        Assert.Equal(validContents, loader.Contents);

        await File.WriteAllTextAsync(path, $$"""{ "$schema": "{{_schemaUrl}}", "name": 'malformed' }""", CancellationToken.None);
        await errorLogged.Task.WaitAsync(timeout);

        Assert.Equal([validContents], loader.LoadedContents);
    }

    private async Task<TestLoader> LoadAsync(Func<HttpRequestMessage, HttpResponseMessage> sendSchemaRequest, ILogger logger, string? contents = null, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_folder, "mocks.json");
        await File.WriteAllTextAsync(path, contents ?? Contents, CancellationToken.None);
        using var handler = new FakeHttpMessageHandler(sendSchemaRequest);
        using var httpClient = new HttpClient(handler);
        var loader = new TestLoader(httpClient, logger, path);
        await loader.InitFileWatcherAsync(cancellationToken);
        loader.Dispose();
        return loader;
    }

    private sealed class TestLoader(HttpClient httpClient, ILogger logger, string filePath) :
        BaseLoader(httpClient, logger, new FakeProxyConfiguration { ValidateSchemas = true })
    {
        private readonly Lock _lock = new();
        private readonly List<string> _loadedContents = [];

        public string? Contents { get; private set; }

        public string[] LoadedContents
        {
            get
            {
                lock (_lock)
                {
                    return [.. _loadedContents];
                }
            }
        }

        protected override string FilePath => filePath;

        protected override void LoadData(string fileContents)
        {
            lock (_lock)
            {
                Contents = fileContents;
                _loadedContents.Add(fileContents);
            }
        }
    }

    private sealed class ErrorSignalingLogger(TaskCompletionSource errorLogged) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                _ = errorLogged.TrySetResult();
            }
        }
    }

    private sealed class AsyncHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }
}
