// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace DevProxy.Logging;

/// <summary>
/// Writer for formatted output that doesn't go to a terminal, so formatters
/// don't add color codes to it.
/// </summary>
sealed class PlainTextWriter : StringWriter
{
    public PlainTextWriter() : base(System.Globalization.CultureInfo.InvariantCulture)
    {
    }
}

/// <summary>
/// Writes the full log to the summary-mode log file, in the same format as
/// the console in normal mode.
/// </summary>
sealed class SummaryFileLoggerProvider(SummaryOutput summaryOutput, ConsoleFormatter formatter) : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();

    public ILogger CreateLogger(string categoryName) =>
        new FormattingLogger(categoryName, formatter, () => _scopeProvider, summaryOutput.WriteToLogFile);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

    public void Dispose()
    {
    }
}

/// <summary>
/// Console output in summary mode: the startup line on stdout, and warnings
/// and errors that aren't about a single request on stderr, each distinct
/// message once. Request logs go only to the log file.
/// </summary>
sealed class SummaryConsoleLoggerProvider(SummaryOutput summaryOutput, ConsoleFormatter formatter, TextWriter stdout, TextWriter stderr) : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();

    public ILogger CreateLogger(string categoryName) =>
        new SummaryConsoleLogger(categoryName, summaryOutput, formatter, stdout, stderr, () => _scopeProvider);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class SummaryConsoleLogger(
        string categoryName,
        SummaryOutput summaryOutput,
        ConsoleFormatter consoleFormatter,
        TextWriter stdout,
        TextWriter stderr,
        Func<IExternalScopeProvider> getScopeProvider) : ILogger
    {
        // The text formatter buffers messages logged while handling a request
        // until the request is finished, which request logs signal. Those
        // don't reach the console, so write messages without scopes.
        private readonly FormattingLogger _logger = new(
            categoryName,
            consoleFormatter,
            () => consoleFormatter is JsonConsoleFormatter ? getScopeProvider() : null,
            text => stderr.Write(text));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            getScopeProvider().Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId == LogEvents.SummaryStartup && state is SummaryStartupInfo startupInfo)
            {
                stdout.WriteLine(summaryOutput.FormatStartup(startupInfo, DateTimeOffset.UtcNow));
                return;
            }

            if (logLevel < LogLevel.Warning ||
                state is RequestLog ||
                !summaryOutput.TryShowOnConsole(categoryName, logLevel, formatter(state, exception)))
            {
                return;
            }

            _logger.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}

/// <summary>
/// Logger that renders entries with a console formatter and passes the
/// result to a writer.
/// </summary>
sealed class FormattingLogger(
    string categoryName,
    ConsoleFormatter consoleFormatter,
    Func<IExternalScopeProvider?> getScopeProvider,
    Action<string> write) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
        getScopeProvider()?.Push(state);

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        using var writer = new PlainTextWriter();
        consoleFormatter.Write(new LogEntry<TState>(logLevel, categoryName, eventId, state, exception, formatter), getScopeProvider(), writer);
        var text = writer.ToString();
        if (text.Length > 0)
        {
            write(text);
        }
    }
}
