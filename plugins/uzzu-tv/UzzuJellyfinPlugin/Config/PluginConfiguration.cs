// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.UzzuTV.Config;

/// <summary>
/// Plugin configuration for Uzzu TV.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the uzzu.tv login email.
    /// </summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the uzzu.tv login password.
    /// </summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the base URL for the uzzu.tv beta site.
    /// </summary>
    public string BaseUrl { get; set; } = "https://uzzu.tv/beta/";

    /// <summary>
    /// Gets or sets the cache duration in hours for EPG data.
    /// </summary>
    public int CacheHours { get; set; } = 6;

    /// <summary>
    /// Gets or sets the maximum simultaneous streams. Zero disables the plugin-side limit.
    /// </summary>
    public int TunerCount { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to hide channels without EPG data.
    /// </summary>
    public bool HideUnmappedChannels { get; set; } = false;
}
