// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.UzzuTV.Dtos;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;

namespace Jellyfin.Plugin.UzzuTV;

/// <summary>
/// Builds the unified channel list shared by the tuner host and the listings
/// provider so guide ids, stream mappings, and display data never drift apart.
/// </summary>
internal static class UzzuChannelCatalog
{
    /// <summary>
    /// Builds channels, playable-stream mappings, and the channel-name map used
    /// for game-based EPG fallbacks. Channel ids use the numeric guide id when a
    /// guide mapping exists (so EPG lookups by dictionary key resolve) and a
    /// stable hash id otherwise. <paramref name="tunerHostId"/> must be set for
    /// tuner channels: Jellyfin uses it to decide which listings providers apply.
    /// </summary>
    public static Catalog Build(
        List<ChannelDto> guideChannels,
        List<UzzuPlayableChannel> playableChannels,
        List<GameDto> games,
        bool hideUnmapped,
        string? tunerHostId = null)
    {
        var guideByName = guideChannels
            .GroupBy(channel => UzzuTunerHost.NormalizeName(channel.Name), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        // Only filter stale game channels when games data is available; if the
        // games API call failed, show every channel.
        var hasGames = games.Count > 0;
        var gameChannelNames = hasGames
            ? new HashSet<string>(games
                .Where(g => g is { Home.Name: not null, Away.Name: not null })
                .Select(g => $"{g.Away!.Name} @ {g.Home!.Name}"), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var channels = new List<ChannelInfo>();
        var streams = new Dictionary<string, UzzuPlayableChannel>(StringComparer.OrdinalIgnoreCase);
        var nameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mappedGuideChannels = 0;
        var nextChannelNumber = 1000;

        foreach (var playable in playableChannels)
        {
            // Skip stale game channels ("Team A @ Team B") that no longer match
            // any current game from the API.
            if (hasGames
                && playable.Name.Contains(" @ ", StringComparison.OrdinalIgnoreCase)
                && !gameChannelNames.Any(n => UzzuTunerHost.IsGameNameMatch(playable.Name, n)))
            {
                continue;
            }

            var hashId = UzzuTunerHost.CreateChannelId(playable.Name, playable.StreamUrl, usedIds);
            guideByName.TryGetValue(UzzuTunerHost.NormalizeName(playable.Name), out var guide);
            if (guide is not null)
            {
                mappedGuideChannels++;
            }
            else if (hideUnmapped)
            {
                continue;
            }

            var id = guide?.Id.ToString(CultureInfo.InvariantCulture) ?? hashId;
            channels.Add(new ChannelInfo
            {
                Id = id,
                TunerChannelId = guide?.Id.ToString(CultureInfo.InvariantCulture) ?? id,
                TunerHostId = tunerHostId,
                Name = UzzuTunerHost.CleanChannelName(playable.Name),
                Number = guide?.Ref ?? nextChannelNumber++.ToString(CultureInfo.InvariantCulture),
                ImageUrl = playable.LogoUrl,
                ChannelType = ChannelType.TV,
                ChannelGroup = playable.Group,
                IsFavorite = guide?.IsFavorite ?? false,
                IsHD = true
            });
            streams[id] = playable;
            nameMap[id] = playable.Name;
        }

        return new Catalog(channels, streams, nameMap, mappedGuideChannels);
    }

    /// <summary>
    /// Result of a catalog build.
    /// </summary>
    internal sealed class Catalog
    {
        public Catalog(
            List<ChannelInfo> channels,
            Dictionary<string, UzzuPlayableChannel> streams,
            Dictionary<string, string> nameMap,
            int mappedGuideChannels)
        {
            Channels = channels;
            Streams = streams;
            NameMap = nameMap;
            MappedGuideChannels = mappedGuideChannels;
        }

        public List<ChannelInfo> Channels { get; }

        public Dictionary<string, UzzuPlayableChannel> Streams { get; }

        public Dictionary<string, string> NameMap { get; }

        public int MappedGuideChannels { get; }
    }
}