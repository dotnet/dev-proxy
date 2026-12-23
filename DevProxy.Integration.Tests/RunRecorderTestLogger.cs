// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
using Microsoft.Extensions.Logging;

namespace DevProxy.Integration.Tests;

/// <summary>
/// A plugin logger that passes the plugin's request logs to a
/// <see cref="RunRecorder"/>, like the host does, so that tests can assert
/// the faults and violations derived from them.
/// </summary>
internal sealed class RunRecorderTestLogger<T>(RunRecorder runRecorder) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (state is RequestLog requestLog)
        {
            runRecorder.RecordRequestLog(typeof(T).Name, requestLog);
        }
    }
}
