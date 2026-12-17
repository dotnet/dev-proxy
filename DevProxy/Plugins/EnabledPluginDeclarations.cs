// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Plugins;

/// <summary>
/// Number of enabled plugins declared in the configuration, including the ones
/// that failed to load or register. Lets startup tell a config without
/// enabled plugins apart from one whose plugins couldn't be registered.
/// </summary>
internal sealed record EnabledPluginDeclarations(int Count);
