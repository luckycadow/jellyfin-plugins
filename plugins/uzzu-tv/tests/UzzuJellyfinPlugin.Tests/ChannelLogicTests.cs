// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using Jellyfin.Plugin.UzzuTV;
using Jellyfin.Plugin.UzzuTV.Dtos;
using Xunit;

namespace UzzuJellyfinPlugin.Tests;

public sealed class ChannelLogicTests
{
    [Theory]
    [InlineData("Team A @ Team B-H", "Team B", "Team A")]
    [InlineData("Team A @ Team B-A", "Team B", "Team A")]
    [InlineData("Team A @ Team B (HD)", "Team B", "Team A")]
    [InlineData("Team A @ Team B - Live", "Team B", "Team A")]
    [InlineData("Non-game channel", null, null)]
    [InlineData("", null, null)]
    public void ParseGameFromChannelNameExtractsTeams(string? name, string? expectedHome, string? expectedAway)
    {
        var (home, away) = UzzuListingsProvider.ParseGameFromChannelName(name);
        Assert.Equal(expectedHome, home);
        Assert.Equal(expectedAway, away);
    }

    [Theory]
    [InlineData("NFL Network-H", "NFL Network (Home)")]
    [InlineData("NFL Network-A", "NFL Network (Away)")]
    [InlineData("NFL Network", "NFL Network")]
    public void CleanChannelNameReplacesFeedSuffixes(string input, string expected)
    {
        Assert.Equal(expected, UzzuTunerHost.CleanChannelName(input));
    }

    [Theory]
    [InlineData("Tennessee Titans @ Detroit Lions-H", "Tennessee Titans @ Detroit Lions", true)]
    [InlineData("Lions @ Bears", "Bears @ Lions", false)]
    [InlineData("Some Channel", "Team A @ Team B", false)]
    public void IsGameNameMatchIgnoresFeedSuffixes(string channelName, string gameName, bool expected)
    {
        Assert.Equal(expected, UzzuTunerHost.IsGameNameMatch(channelName, gameName));
    }

    [Fact]
    public void CatalogUsesGuideIdWhenMappedAndHashIdOtherwise()
    {
        var guide = new List<ChannelDto>
        {
            new() { Id = 42, Ref = "42", Name = "NFL Network" }
        };
        var playable = new List<UzzuPlayableChannel>
        {
            new() { Name = "NFL Network", StreamUrl = "https://example.invalid/a.m3u8" },
            new() { Name = "Mystery Channel", StreamUrl = "https://example.invalid/b.m3u8" }
        };

        var catalog = UzzuChannelCatalog.Build(guide, playable, new List<GameDto>(), hideUnmapped: false);

        Assert.Equal(2, catalog.Channels.Count);
        Assert.Equal(1, catalog.MappedGuideChannels);
        var mapped = Assert.Single(catalog.Channels, c => c.Name == "NFL Network");
        Assert.Equal("42", mapped.Id);
        Assert.Equal("42", mapped.Number);
        var unmapped = Assert.Single(catalog.Channels, c => c.Name == "Mystery Channel");
        Assert.StartsWith("uzzu_", unmapped.Id);
        Assert.Equal("1000", unmapped.Number);
        Assert.True(catalog.Streams.ContainsKey(mapped.Id));
        Assert.Equal("NFL Network", catalog.NameMap[mapped.Id]);
    }

    [Fact]
    public void CatalogHidesUnmappedChannelsWhenConfigured()
    {
        var guide = new List<ChannelDto> { new() { Id = 1, Ref = "1", Name = "NFL Network" } };
        var playable = new List<UzzuPlayableChannel>
        {
            new() { Name = "NFL Network", StreamUrl = "https://example.invalid/a.m3u8" },
            new() { Name = "Mystery Channel", StreamUrl = "https://example.invalid/b.m3u8" }
        };

        var catalog = UzzuChannelCatalog.Build(guide, playable, new List<GameDto>(), hideUnmapped: true);

        Assert.Single(catalog.Channels);
        Assert.Equal("NFL Network", catalog.Channels[0].Name);
    }

    [Fact]
    public void CatalogFiltersStaleGameChannelsOnlyWhenGamesAvailable()
    {
        var playable = new List<UzzuPlayableChannel>
        {
            new() { Name = "Lions @ Bears", StreamUrl = "https://example.invalid/a.m3u8" }
        };

        var withoutGames = UzzuChannelCatalog.Build(new List<ChannelDto>(), playable, new List<GameDto>(), hideUnmapped: false);
        Assert.Single(withoutGames.Channels);

        var withGames = UzzuChannelCatalog.Build(
            new List<ChannelDto>(),
            playable,
            new List<GameDto> { new() { Id = 9, Home = new TeamDto { Name = "Chiefs" }, Away = new TeamDto { Name = "Raiders" } } },
            hideUnmapped: false);
        Assert.Empty(withGames.Channels);
    }
}
