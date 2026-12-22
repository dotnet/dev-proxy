// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Commands;
using DevProxy.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

#pragma warning disable IDE0130
namespace Microsoft.Extensions.Logging;
#pragma warning restore IDE0130

static class ILoggingBuilderExtensions
{
    public static ILoggingBuilder AddRequestLogger(this ILoggingBuilder builder)
    {
        _ = builder.Services.AddSingleton<ILoggerProvider, RequestLoggerProvider>();

        return builder;
    }

    // Feeds the run summary from plugins' request logs regardless of the
    // configured log level
    public static ILoggingBuilder AddRunRecorderLogger(this ILoggingBuilder builder)
    {
        _ = builder.Services.AddSingleton<ILoggerProvider, RunRecorderLoggerProvider>();

        return builder.AddFilter<RunRecorderLoggerProvider>(category: null, LogLevel.Information);
    }

    public static ILoggingBuilder ConfigureDevProxyLogging(
        this ILoggingBuilder builder,
        ConfigurationManager configuration,
        DevProxyConfigOptions options) =>
        builder.ConfigureDevProxyLogging(configuration, options, DevProxyCommand.IsStdioCommand, DevProxyCommand.IsJwtCommand, DevProxyCommand.IsProxyCommand,
            // devproxy run leaves stdout to the command it runs
            allToStandardError: DevProxyCommand.IsCertExportCommand || DevProxyCommand.IsRunCommand);

    internal static ILoggingBuilder ConfigureDevProxyLogging(
        this ILoggingBuilder builder,
        ConfigurationManager configuration,
        DevProxyConfigOptions options,
        bool isStdioCommand,
        bool isJwtCommand,
        bool isRootCommand,
        bool allToStandardError = false)
    {
        // Registered for every command so that commands can depend on it. cert export is detected
        // early when possible, so that diagnostics logged before it runs also go to stderr.
#pragma warning disable CA2000 // Lives for the whole process
        var logRouting = new ConsoleLogRouting(allToStandardError: allToStandardError);
#pragma warning restore CA2000
        _ = builder.Services
            .AddSingleton(logRouting)
            .AddSingleton<IOptionsChangeTokenSource<ConsoleLoggerOptions>>(logRouting);

        var configuredLogLevel = options.LogLevel ??
            configuration.GetValue("logLevel", LogLevel.Information);

        // Determine the output format (text or json)
        var configuredOutput = options.Output ??
            configuration.GetValue("output", OutputFormat.Text);

        // For stdio command, log to file instead of console to avoid interfering with proxied streams
        if (isStdioCommand)
        {
            _ = builder
                .ClearProviders()
                .SetMinimumLevel(configuredLogLevel);
#pragma warning disable CA2000 // Dispose objects before losing scope - DI container manages lifetime
            _ = builder.Services.AddSingleton<ILoggerProvider>(
                new StdioFileLoggerProvider(DevProxyCommand.StdioLogFilePath));
#pragma warning restore CA2000
            return builder;
        }

        // For jwt command, suppress all logging to console to avoid interfering with token output.
        // JSON output is emitted through the logger, so it uses the regular subcommand logging.
        if (isJwtCommand && configuredOutput != OutputFormat.Json)
        {
            _ = builder
                .ClearProviders()
                .SetMinimumLevel(LogLevel.None);
            return builder;
        }

        var showSkipMessages = configuration.GetValue("showSkipMessages", true);
        // Detached files need request timestamps even when interactive timestamps are hidden.
        var showTimestamps = DevProxyCommand.IsInternalDaemon || configuration.GetValue("showTimestamps", true);

        // Select the appropriate formatter based on output setting
        var formatterName = configuredOutput == OutputFormat.Json
            ? JsonConsoleFormatter.FormatterName
            : ProxyConsoleFormatter.DefaultCategoryName;

        // For root command (proxy itself), use rich logging
        if (isRootCommand)
        {
            _ = builder
                .AddFilter("Microsoft.Hosting.*", LogLevel.Error)
                .AddFilter("Microsoft.AspNetCore.*", LogLevel.Error)
                .AddFilter("Microsoft.Extensions.*", LogLevel.Error)
                .AddFilter("System.*", LogLevel.Error)

                // Only show plugin messages when no global options are set
                .AddFilter("DevProxy.Plugins.*", level =>
                    level >= configuredLogLevel &&
                    !DevProxyCommand.HasGlobalOptions);

            // Dev Proxy running in the background already writes its log to a file
            // and its launcher prints only a few lines, so summary mode doesn't apply.
            var summary = !DevProxyCommand.IsInternalDaemon &&
                !DevProxyCommand.HasGlobalOptions &&
                (options.Summary ?? configuration.GetValue("summary", false));
            if (summary)
            {
                builder.AddSummaryOutput(SummaryOutput.Shared, options.LogFile, configuredOutput, showSkipMessages,
                    logRouting.AllToStandardError ? System.Console.Error : System.Console.Out);
                _ = builder
                    .AddRequestLogger()
                    .AddRunRecorderLogger()
                    .SetMinimumLevel(configuredLogLevel);
                return builder;
            }

            SummaryOutput.Shared.Disable();
            _ = builder
                .AddConsole(consoleOptions =>
                    {
                        consoleOptions.FormatterName = formatterName;
                        consoleOptions.LogToStandardErrorThreshold = logRouting.GetStandardErrorThreshold(LogLevel.Warning);
                    }
                )
                .AddConsoleFormatter<ProxyConsoleFormatter, ProxyConsoleFormatterOptions>(formatterOptions =>
                    {
                        formatterOptions.IncludeScopes = true;
                        formatterOptions.ShowSkipMessages = showSkipMessages;
                        formatterOptions.ShowTimestamps = showTimestamps;
                        formatterOptions.IncludeFullTimestamps = DevProxyCommand.IsInternalDaemon;
                    }
                )
                .AddConsoleFormatter<JsonConsoleFormatter, ProxyConsoleFormatterOptions>(formatterOptions =>
                    {
                        formatterOptions.IncludeScopes = true;
                        formatterOptions.ShowSkipMessages = showSkipMessages;
                        formatterOptions.ShowTimestamps = showTimestamps;
                    }
                )
                .AddRequestLogger()
                .AddRunRecorderLogger()
                .SetMinimumLevel(configuredLogLevel);
            return builder;
        }

        // For other subcommands (cert, config, outdated, msgraphdb), use plain
        // logging without level labels. Plugin messages are filtered out,
        // except while a plugin-provided command runs, so that plugin
        // initialization messages are hidden but the command's own aren't.

        // Structured results are logged at Information. When JSON output is
        // requested with a higher log level, let Information through the
        // pipeline and have the JSON formatter drop diagnostic messages below
        // the configured level, so that result records are always emitted.
        var pipelineLogLevel = configuredOutput == OutputFormat.Json && configuredLogLevel > LogLevel.Information
            ? LogLevel.Information
            : configuredLogLevel;

        _ = builder
            .AddFilter("Microsoft.Hosting.*", LogLevel.Error)
            .AddFilter("Microsoft.AspNetCore.*", LogLevel.Error)
            .AddFilter("Microsoft.Extensions.*", LogLevel.Error)
            .AddFilter("System.*", LogLevel.Error)

            .AddFilter("DevProxy.Plugins.*", level =>
                level >= pipelineLogLevel &&
                DevProxyCommand.IsPluginCommandRunning)
            .AddConsole(consoleOptions =>
                {
                    consoleOptions.FormatterName = formatterName;
                    consoleOptions.LogToStandardErrorThreshold = logRouting.GetStandardErrorThreshold(LogLevel.Warning);
                }
            )
            .AddConsoleFormatter<ProxyConsoleFormatter, ProxyConsoleFormatterOptions>(formatterOptions =>
                {
                    formatterOptions.IncludeScopes = true;
                    formatterOptions.ShowSkipMessages = showSkipMessages;
                    formatterOptions.ShowTimestamps = showTimestamps;
                    formatterOptions.PlainOutput = true;
                }
            )
            .AddConsoleFormatter<JsonConsoleFormatter, ProxyConsoleFormatterOptions>(formatterOptions =>
                {
                    formatterOptions.IncludeScopes = true;
                    formatterOptions.ShowSkipMessages = showSkipMessages;
                    formatterOptions.ShowTimestamps = showTimestamps;
                    formatterOptions.MinimumLogLevel = configuredLogLevel;
                }
            )
            .SetMinimumLevel(pipelineLogLevel);

        return builder;
    }

    /// <summary>
    /// Replaces the console log with summary-mode output: the full log goes to a file
    /// and the console shows only the startup line and distinct warnings and errors.
    /// </summary>
    internal static void AddSummaryOutput(
        this ILoggingBuilder builder,
        SummaryOutput summaryOutput,
        string? logFile,
        OutputFormat output,
        bool showSkipMessages,
        TextWriter startupWriter)
    {
        summaryOutput.Enable(logFile, output, startupWriter);

        // The host registers the console logger by default; summary mode replaces it.
        foreach (var descriptor in builder.Services
            .Where(d => d.ServiceType == typeof(ILoggerProvider) && d.ImplementationType == typeof(ConsoleLoggerProvider))
            .ToArray())
        {
            _ = builder.Services.Remove(descriptor);
        }

        var json = output == OutputFormat.Json;
        // Same format as the console in normal mode, with full timestamps like the log
        // of Dev Proxy running in the background.
        var fileFormatterOptions = Options.Options.Create(new ProxyConsoleFormatterOptions
        {
            IncludeScopes = true,
            ShowSkipMessages = showSkipMessages,
            ShowTimestamps = true,
            IncludeFullTimestamps = true
        });
        var consoleFormatterOptions = Options.Options.Create(new ProxyConsoleFormatterOptions
        {
            IncludeScopes = true,
            ShowSkipMessages = showSkipMessages,
            ShowTimestamps = false,
            PlainOutput = true
        });
        ConsoleFormatter fileFormatter = json
            ? new JsonConsoleFormatter(fileFormatterOptions)
            : new ProxyConsoleFormatter(fileFormatterOptions);
        ConsoleFormatter consoleFormatter = json
            ? new JsonConsoleFormatter(consoleFormatterOptions)
            : new ProxyConsoleFormatter(consoleFormatterOptions);

#pragma warning disable CA2000 // Dispose objects before losing scope - DI container manages lifetime
        _ = builder.Services
            .AddSingleton<ILoggerProvider>(new SummaryFileLoggerProvider(summaryOutput, fileFormatter))
            .AddSingleton<ILoggerProvider>(new SummaryConsoleLoggerProvider(summaryOutput, consoleFormatter, System.Console.Error));
#pragma warning restore CA2000
    }
}