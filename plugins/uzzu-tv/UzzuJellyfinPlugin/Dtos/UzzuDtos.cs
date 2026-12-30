// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.UzzuTV.Dtos;

/// <summary>
/// Response from <c>?api=channels</c>.
/// </summary>
public class ChannelsResponse
{
    /// <summary>
    /// Gets or sets the list of channels returned by the API.
    /// </summary>
    [JsonPropertyName("data")]
    public List<ChannelDto> Data { get; set; } = new();
}

/// <summary>
/// Represents a single channel entry from the uzzu.tv channels API.
/// </summary>
public class ChannelDto
{
    /// <summary>
    /// Gets or sets the numeric channel identifier.
    /// </summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>
    /// Gets or sets the channel reference identifier.
    /// </summary>
    [JsonPropertyName("ref")]
    public string? Ref { get; set; }

    /// <summary>
    /// Gets or sets the display name of the channel.
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the channel logo URL.
    /// </summary>
    [JsonPropertyName("logo")]
    public string? Logo { get; set; }

    /// <summary>
    /// Gets or sets the channel category or group name.
    /// </summary>
    [JsonPropertyName("group")]
    public string? Group { get; set; }

    /// <summary>
    /// Gets or sets the EPG lookup key for the channel.
    /// </summary>
    [JsonPropertyName("epg_key")]
    public string? EpgKey { get; set; }

    /// <summary>
    /// Gets or sets the playback URL or token for the channel.
    /// </summary>
    [JsonPropertyName("play")]
    public string? Play { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the channel is marked as a favorite.
    /// </summary>
    [JsonPropertyName("is_favorite")]
    public bool IsFavorite { get; set; }

    /// <summary>
    /// Gets or sets the channel status reported by the API.
    /// </summary>
    [JsonPropertyName("status")]
    public string? Status { get; set; }
}

/// <summary>
/// Response from <c>?api=epg-now</c>.
/// </summary>
public class EpgNowResponse
{
    /// <summary>
    /// Gets or sets the current and next programs keyed by channel identifier.
    /// </summary>
    [JsonPropertyName("data")]
    public Dictionary<string, EpgNowChannel> Data { get; set; } = new();
}

/// <summary>
/// Represents the current and upcoming programs for a single channel.
/// </summary>
public class EpgNowChannel
{
    /// <summary>
    /// Gets or sets the currently airing program.
    /// </summary>
    [JsonPropertyName("now")]
    public ProgramDto? Now { get; set; }

    /// <summary>
    /// Gets or sets the next scheduled program.
    /// </summary>
    [JsonPropertyName("next")]
    public ProgramDto? Next { get; set; }
}

/// <summary>
/// Response from <c>?api=epg</c>.
/// </summary>
public class EpgResponse
{
    /// <summary>
    /// Gets or sets the start timestamp of the EPG window.
    /// </summary>
    [JsonPropertyName("from")]
    public string? From { get; set; }

    /// <summary>
    /// Gets or sets the end timestamp of the EPG window.
    /// </summary>
    [JsonPropertyName("to")]
    public string? To { get; set; }

    /// <summary>
    /// Gets or sets the scheduled programs keyed by channel identifier.
    /// </summary>
    [JsonPropertyName("data")]
    public Dictionary<string, List<ProgramDto>> Data { get; set; } = new();
}

/// <summary>
/// Represents a single program listing from the uzzu.tv EPG API.
/// </summary>
public class ProgramDto
{
    /// <summary>
    /// Gets or sets the program title.
    /// </summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>
    /// Gets or sets the program description.
    /// </summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>
    /// Gets or sets the program category.
    /// </summary>
    [JsonPropertyName("category")]
    public string? Category { get; set; }

    /// <summary>
    /// Gets or sets the program start timestamp string.
    /// </summary>
    [JsonPropertyName("start")]
    public string? Start { get; set; }

    /// <summary>
    /// Gets or sets the program end timestamp string.
    /// </summary>
    [JsonPropertyName("end")]
    public string? End { get; set; }
}

/// <summary>
/// A playable channel parsed from the account's automatically discovered playlist.
/// Stream URLs remain in memory and must never be logged.
/// </summary>
public sealed class UzzuPlayableChannel
{
    /// <summary>
    /// Gets or sets the channel name from the playlist entry.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the stream URL for the channel.
    /// </summary>
    public string StreamUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the channel logo URL from the playlist metadata.
    /// </summary>
    public string? LogoUrl { get; set; }

    /// <summary>
    /// Gets or sets the group title from the playlist metadata.
    /// </summary>
    public string? Group { get; set; }

    /// <summary>
    /// Gets or sets the playlist identifier (<c>tvg-id</c>) for the channel.
    /// </summary>
    public string? PlaylistId { get; set; }
}

/// <summary>
/// Response from <c>?api=play-channel</c>.
/// </summary>
public class PlayChannelResponse
{
    /// <summary>
    /// Gets or sets the top-level stream URL returned by the API.
    /// </summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>
    /// Gets or sets the nested playback payload containing the stream URL.
    /// </summary>
    [JsonPropertyName("data")]
    public PlayChannelData? Data { get; set; }
}

/// <summary>
/// Represents the nested data object in a play-channel API response.
/// </summary>
public class PlayChannelData
{
    /// <summary>
    /// Gets or sets the stream URL returned inside the payload.
    /// </summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

/// <summary>
/// Response from <c>?api=games</c>.
/// </summary>
public class GamesResponse
{
    /// <summary>
    /// Gets or sets the list of games returned by the API.
    /// </summary>
    [JsonPropertyName("data")]
    public List<GameDto> Data { get; set; } = new();
}

/// <summary>
/// Represents a single game entry from the uzzu.tv games API.
/// </summary>
public class GameDto
{
    /// <summary>
    /// Gets or sets the numeric game identifier.
    /// </summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>
    /// Gets or sets the league name.
    /// </summary>
    [JsonPropertyName("league")]
    public string? League { get; set; }

    /// <summary>
    /// Gets or sets the season label.
    /// </summary>
    [JsonPropertyName("season")]
    public string? Season { get; set; }

    /// <summary>
    /// Gets or sets the game status.
    /// </summary>
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    /// <summary>
    /// Gets or sets the game phase.
    /// </summary>
    [JsonPropertyName("phase")]
    public string? Phase { get; set; }

    /// <summary>
    /// Gets or sets the scheduled start timestamp string.
    /// </summary>
    [JsonPropertyName("starts_at")]
    public string? StartsAt { get; set; }

    /// <summary>
    /// Gets or sets the venue name.
    /// </summary>
    [JsonPropertyName("venue")]
    public string? Venue { get; set; }

    /// <summary>
    /// Gets or sets the home team details.
    /// </summary>
    [JsonPropertyName("home")]
    public TeamDto? Home { get; set; }

    /// <summary>
    /// Gets or sets the away team details.
    /// </summary>
    [JsonPropertyName("away")]
    public TeamDto? Away { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the game is streamable.
    /// </summary>
    [JsonPropertyName("is_streamable")]
    public bool IsStreamable { get; set; }

    /// <summary>
    /// Gets or sets the stream availability status.
    /// </summary>
    [JsonPropertyName("stream_status")]
    public string? StreamStatus { get; set; }

    /// <summary>
    /// Gets or sets the playback URL or token for the game.
    /// </summary>
    [JsonPropertyName("play")]
    public string? Play { get; set; }
}

/// <summary>
/// Represents a team participating in a game.
/// </summary>
public class TeamDto
{
    /// <summary>
    /// Gets or sets the team name.
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the team logo URL.
    /// </summary>
    [JsonPropertyName("logo")]
    public string? Logo { get; set; }

    /// <summary>
    /// Gets or sets the team score, if available.
    /// </summary>
    [JsonPropertyName("score")]
    public int? Score { get; set; }
}
