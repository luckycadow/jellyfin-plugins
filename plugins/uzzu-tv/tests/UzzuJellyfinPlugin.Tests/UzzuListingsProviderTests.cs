// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Net.Http;
using System.Text;
using Jellyfin.Plugin.UzzuTV;
using Jellyfin.Plugin.UzzuTV.Config;
using Jellyfin.Plugin.UzzuTV.Dtos;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace UzzuJellyfinPlugin.Tests;

/// <summary>
/// Regression tests for scheduled Refresh Guide runs leaving the guide empty.
/// </summary>
public sealed class UzzuListingsProviderTests
{
    private const string ChannelsJson = """
        {"data":[{"id":1,"ref":"1","name":"NFL Network"},{"id":2,"ref":"2","name":"NBA TV"}]}
        """;

    private const string EpgJson = """
        {"data":{"1":[{"title":"NFL Live","category":"Sports","start":"2000-01-01T00:00:00+00:00","end":"2100-01-01T00:00:00+00:00"}],
                 "2":[{"title":"NBA Today","category":"Sports","start":"2000-01-01T00:00:00+00:00","end":"2100-01-01T00:00:00+00:00"}]}}
        """;

    private const string GamesJson = """{"data":[]}""";

    [Fact]
    public async Task GuideRefreshFetchesEpgOncePerRefreshEvenThoughJellyfinAdvancesTheWindowPerChannel()
    {
        // Jellyfin computes DateTime.UtcNow for each channel, so every channel's
        // requested window ends slightly later than the previous one. Before the
        // fix, only the first channel hit the cache and every other channel
        // refetched the EPG and games APIs (hundreds of calls per refresh).
        var handler = new RoutingHandler(epg: () => Json(EpgJson));
        var provider = CreateProvider(handler);

        var start = DateTime.UtcNow.AddHours(-1);
        for (var channel = 0; channel < 50; channel++)
        {
            var channelStart = start.AddMilliseconds(channel * 25);
            var programs = await provider.GetProgramsAsync(
                new ListingsProviderInfo(),
                channel % 2 == 0 ? "1" : "2",
                channelStart,
                channelStart.AddDays(4),
                CancellationToken.None);
            Assert.NotEmpty(programs);
        }

        Assert.Equal(1, handler.Count("api=epg"));
        Assert.Equal(1, handler.Count("api=games"));
    }

    [Fact]
    public async Task NextScheduledRefreshAfterCacheExpiryStillUsesASingleFetch()
    {
        var handler = new RoutingHandler(epg: () => Json(EpgJson));
        var provider = CreateProvider(handler);
        var start = DateTime.UtcNow.AddHours(-1);

        await provider.GetProgramsAsync(new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None);
        await provider.GetProgramsAsync(new ListingsProviderInfo(), "2", start.AddSeconds(30), start.AddSeconds(30).AddDays(4), CancellationToken.None);

        Assert.Equal(1, handler.Count("api=epg"));
    }

    [Fact]
    public async Task FailedEpgFetchWithoutCacheThrowsSoJellyfinKeepsExistingGuide()
    {
        // Jellyfin only preserves previously stored programs when the listings
        // provider throws. Before the fix the failure was swallowed and an empty
        // guide was returned (and cached), so Jellyfin deleted the old programs.
        var handler = new RoutingHandler(epg: () => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var provider = CreateProvider(handler);
        var start = DateTime.UtcNow.AddHours(-1);

        await Assert.ThrowsAnyAsync<Exception>(() => provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None));
    }

    [Fact]
    public async Task FailedEpgFetchIsNotCachedAndTheNextRunRetries()
    {
        var epgFails = true;
        var handler = new RoutingHandler(epg: () => epgFails
            ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : Json(EpgJson));
        var provider = CreateProvider(handler);
        var start = DateTime.UtcNow.AddHours(-1);

        await Assert.ThrowsAnyAsync<Exception>(() => provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None));

        epgFails = false;
        var programs = await provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None);

        Assert.Equal("NFL Live", Assert.Single(programs).Name);
        Assert.Equal(2, handler.Count("api=epg"));
    }

    [Fact]
    public async Task FailedRefreshFallsBackToLastGoodGuideData()
    {
        var epgFails = false;
        var handler = new RoutingHandler(epg: () => epgFails
            ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : Json(EpgJson));
        var config = new PluginConfiguration { Email = "person@example.test", Password = "pw", CacheHours = 1 };
        var provider = CreateProvider(handler, config);
        var start = DateTime.UtcNow.AddHours(-1);

        await provider.GetProgramsAsync(new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None);

        // Force the cache to look expired, then fail the refresh.
        ExpireEpgCache(provider);
        epgFails = true;
        var programs = await provider.GetProgramsAsync(
            new ListingsProviderInfo(), "2", start, start.AddDays(4), CancellationToken.None);

        Assert.Equal("NBA Today", Assert.Single(programs).Name);
        Assert.Equal(2, handler.Count("api=epg"));
    }

    [Fact]
    public async Task EmptyEpgAfterGoodDataKeepsLastGoodGuide()
    {
        var returnEmpty = false;
        var handler = new RoutingHandler(epg: () => Json(returnEmpty ? """{"data":{}}""" : EpgJson));
        var provider = CreateProvider(handler);
        var start = DateTime.UtcNow.AddHours(-1);

        await provider.GetProgramsAsync(new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None);
        ExpireEpgCache(provider);
        returnEmpty = true;

        var programs = await provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None);

        Assert.Equal("NFL Live", Assert.Single(programs).Name);
    }

    [Fact]
    public void CacheCoversPaddedWindowButNotBeyondIt()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var cache = new UzzuListingsProvider.EpgCache(
            new EpgResponse(), new List<GameDto>(), now.AddHours(-1), now.AddDays(4).AddHours(6), now.AddHours(6));

        Assert.True(UzzuListingsProvider.CacheCoversRequest(cache, now.AddHours(-1), now.AddDays(4).AddMinutes(5), now, requireFresh: true));
        Assert.False(UzzuListingsProvider.CacheCoversRequest(cache, now.AddHours(-1), now.AddDays(5), now, requireFresh: true));
        Assert.False(UzzuListingsProvider.CacheCoversRequest(cache, now.AddHours(-1), now.AddDays(4), now.AddHours(7), requireFresh: true));
        Assert.True(UzzuListingsProvider.CacheCoversRequest(cache, now.AddHours(-1), now.AddDays(4), now.AddHours(7), requireFresh: false));
    }

    [Fact]
    public void ChannelCacheIsStaleOnceTheTunerRefreshesAfterIt()
    {
        // With CacheHours (18) longer than the Refresh Guide interval (12), the
        // tuner refreshed its channels every run while the listings provider kept
        // serving a channel list built up to 18 hours earlier.
        var built = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
        var expiry = built.AddHours(18);
        var now = built.AddHours(12);

        Assert.True(UzzuListingsProvider.IsChannelCacheFresh(true, expiry, built, built.AddSeconds(-5), now));
        Assert.False(UzzuListingsProvider.IsChannelCacheFresh(true, expiry, built, built.AddHours(12), now));
        Assert.False(UzzuListingsProvider.IsChannelCacheFresh(true, expiry, built, null, built.AddHours(19)));
        Assert.False(UzzuListingsProvider.IsChannelCacheFresh(false, expiry, built, null, now));
        Assert.True(UzzuListingsProvider.IsChannelCacheFresh(true, expiry, built, null, now));
    }

    [Fact]
    public void CatalogSetsTunerHostIdOnEveryChannel()
    {
        // Regression from 61e3032: Jellyfin matches listings providers to tuner
        // channels by TunerHostId; without it, guide providers limited to the
        // Uzzu tuner fail with ArgumentNullException.
        var guide = new List<ChannelDto> { new() { Id = 1, Ref = "1", Name = "NFL Network" } };
        var playable = new List<UzzuPlayableChannel>
        {
            new() { Name = "NFL Network", StreamUrl = "https://example.invalid/a.m3u8" },
            new() { Name = "Mystery Channel", StreamUrl = "https://example.invalid/b.m3u8" }
        };

        var catalog = UzzuChannelCatalog.Build(guide, playable, new List<GameDto>(), hideUnmapped: false, tunerHostId: "tuner-123");

        Assert.Equal(2, catalog.Channels.Count);
        Assert.All(catalog.Channels, channel => Assert.Equal("tuner-123", channel.TunerHostId));
    }

    private static UzzuListingsProvider CreateProvider(RoutingHandler handler, PluginConfiguration? config = null)
    {
        config ??= new PluginConfiguration { Email = "person@example.test", Password = "pw", CacheHours = 18 };
        var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        return new UzzuListingsProvider(NullLogger<UzzuListingsProvider>.Instance, client, null, () => config);
    }

    private static void ExpireEpgCache(UzzuListingsProvider provider)
    {
        var field = typeof(UzzuListingsProvider).GetField("_epgCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var cache = (UzzuListingsProvider.EpgCache)field.GetValue(provider)!;
        field.SetValue(provider, new UzzuListingsProvider.EpgCache(
            cache.Response, cache.Games, cache.StartUtc, cache.EndUtc, DateTime.UtcNow.AddMinutes(-1)));
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> _epg;
        private readonly List<string> _requests = new();

        public RoutingHandler(Func<HttpResponseMessage> epg)
        {
            _epg = epg;
        }

        public int Count(string query)
        {
            lock (_requests)
            {
                return _requests.Count(r => r.Contains(query, StringComparison.Ordinal));
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();
            lock (_requests)
            {
                _requests.Add(uri);
            }

            if (uri.Contains("billing/login", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("Account dashboard", Encoding.UTF8, "text/html")
                });
            }

            if (uri.Contains("api=epg", StringComparison.Ordinal))
            {
                return Task.FromResult(_epg());
            }

            if (uri.Contains("api=games", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(GamesJson));
            }

            if (uri.Contains("api=channels", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(ChannelsJson));
            }

            throw new InvalidOperationException($"Unexpected request: {uri}");
        }
    }
}
