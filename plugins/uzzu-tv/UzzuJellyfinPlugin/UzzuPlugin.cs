// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using Jellyfin.Plugin.UzzuTV.Config;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UzzuTV;

/// <summary>
/// The Uzzu TV plugin class.
/// </summary>
public class UzzuPlugin : BasePlugin<PluginConfiguration>, IPlugin, IHasWebPages
{
    private readonly ILogger<UzzuPlugin> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="UzzuPlugin"/> class.
    /// </summary>
    public UzzuPlugin(
        IApplicationPaths applicationPaths,
        IXmlSerializer xmlSerializer,
        ILogger<UzzuPlugin> logger)
        : base(applicationPaths, xmlSerializer)
    {
        _logger = logger;
        Instance = this;
    }

    /// <summary>
    /// Gets the singleton instance of the plugin.
    /// </summary>
    public static UzzuPlugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Uzzu-TV";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("0fefac4e-f8fa-4970-99db-7532f1ca99c0");

    /// <summary>
    /// Returns the available internal web pages of this plugin.
    /// </summary>
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "Uzzu TV",
                EmbeddedResourcePath = $"{GetType().Namespace}.Config.configPage.html",
                EnableInMainMenu = true,
                MenuSection = "server",
                MenuIcon = "tv"
            },
            new PluginPageInfo
            {
                Name = Name + ".js",
                EmbeddedResourcePath = $"{GetType().Namespace}.Config.config.js"
            }
        };
    }
}
