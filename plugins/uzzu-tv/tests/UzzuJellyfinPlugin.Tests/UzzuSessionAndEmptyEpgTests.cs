// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.UzzuTV;
using Jellyfin.Plugin.UzzuTV.Config;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace UzzuJellyfinPlugin.Tests;

/// <summary>
/// Regression tests for empty EPG handling, stale-session re-authentication
/// during playlist discovery and channel fetches, and concurrent refresh races.
/// </summary>
public sealed class UzzuSessionAndEmptyEpgTests
{
    private const string ChannelsJson = """
        {"data":[{"id":1,"ref":"1","name":"NFL Network"},{"id":2,"ref":"2","name":"NBA TV"}]}
        """;

    private const string EpgJson = """
        {"data":{"1":[{"title":"NFL Live","category":"Sports","start":"2000-01-01T00:00:00+00:00","end":"2100-01-01T00:00:00+00:00"}],
                 "2":[{"title":"NBA Today","category":"Sports","start":"2000-01-01T00:00:00+00:00","end":"2100-01-01T00:00:00+00:00"}]}}
        """;

    private const string GamesJson = """{"data":[]}""";

    private const string PlaylistPageHtml = """
        <html><body><input id="gamehog-url-short" value="https://example.invalid/playlist.m3u8" /></body></html>
        """;

    private const string LoginPageHtml = """
        <html><body><form class="am-login-form-form"><input name="amember_login" /></form></body></html>
        """;

    private const string PlaylistM3u = """
        #EXTM3U
        #EXTINF:-1 tvg-id="1",NFL Network
        https://example.invalid/streams/nfl.m3u8
        """;

    [Fact]
    public async Task EmptyEpgWithoutCacheThrowsAndIsNotCached()
    {
        var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        var returnEmpty = true;
        var handler = new StubHandler(epg: () => Task.FromResult(Json(returnEmpty ? """{"data":{}}""" : EpgJson)));
        var provider = CreateProvider(handler, cacheHours: 6, utcNow: () => now);
        var start = now.AddHours(-1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None));

        // After the short backoff expires, the next run retries and succeeds.
        now = now.Add(UzzuListingsProvider.EmptyEpgBackoff).AddSeconds(1);
        returnEmpty = false;
        var programs = await provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None);

        Assert.Equal("NFL Live", Assert.Single(programs).Name);
        Assert.Equal(3, handler.EpgRequestCount);
    }

    [Fact]
    public async Task PersistentEmptyEpgBacksOffAcrossChannelsInsteadOfRefetchingEachChannel()
    {
        var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        var handler = new StubHandler(epg: () => Task.FromResult(Json("""{"data":{}}""")));
        var provider = CreateProvider(handler, cacheHours: 6, utcNow: () => now);
        var start = now.AddHours(-1);

        for (var i = 0; i < 10; i++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetProgramsAsync(
                new ListingsProviderInfo(), (i + 1).ToString(), start, start.AddDays(4), CancellationToken.None));
        }

        // First call triggers 1 EPG fetch + 1 re-auth retry (2 EPG requests total);
        // remaining 9 channels must short-circuit during the backoff window.
        Assert.Equal(2, handler.EpgRequestCount);
        Assert.Equal(2, handler.LoginPostCount);

        // Once the backoff expires, the next call retries again.
        now = now.Add(UzzuListingsProvider.EmptyEpgBackoff).AddSeconds(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None));
        Assert.Equal(4, handler.EpgRequestCount);
    }

    [Fact]
    public async Task EmptyEpgWhenStaleCacheDoesNotCoverWindowThrowsInsteadOfOverwritingCache()
    {
        // Mirrors CacheHours=6 with scheduled Refresh Guide runs 12h apart:
        // the next run's endDateUtc extends past cache.EndUtc, so the empty
        // response must throw instead of caching empty data over the good guide.
        var returnEmpty = false;
        var handler = new StubHandler(epg: () => Task.FromResult(Json(returnEmpty ? """{"data":{}}""" : EpgJson)));
        var provider = CreateProvider(handler, cacheHours: 6);
        var firstStart = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

        await provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", firstStart, firstStart.AddDays(4), CancellationToken.None);

        returnEmpty = true;
        var nextRunStart = firstStart.AddHours(12);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", nextRunStart, nextRunStart.AddDays(4), CancellationToken.None));

        // The previous good cache must remain intact instead of being replaced with empty data.
        var cachedPrograms = await provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", firstStart, firstStart.AddDays(4), CancellationToken.None);
        Assert.Equal("NFL Live", Assert.Single(cachedPrograms).Name);
    }

    [Fact]
    public async Task EmptyEpgWithKeysButZeroProgramsThrows()
    {
        var handler = new StubHandler(epg: () => Task.FromResult(Json("""{"data":{"1":[],"2":[]}}""")));
        var provider = CreateProvider(handler, cacheHours: 6);
        var start = DateTime.UtcNow.AddHours(-1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetProgramsAsync(
            new ListingsProviderInfo(), "1", start, start.AddDays(4), CancellationToken.None));
    }

    [Fact]
    public async Task GetPlayableChannelsReauthenticatesOnLoginRedirectHtml()
    {
        var playlistCalls = 0;
        var handler = new StubHandler(
            playlistPage: () =>
            {
                playlistCalls++;
                return Task.FromResult(playlistCalls == 1 ? Html(LoginPageHtml) : Html(PlaylistPageHtml));
            });
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);
        Assert.Equal(1, handler.LoginPostCount);

        var channels = await client.GetPlayableChannelsAsync(CancellationToken.None);

        Assert.Single(channels);
        Assert.Equal(2, handler.LoginPostCount);
        Assert.Equal(2, playlistCalls);
    }

    [Fact]
    public async Task GetPlayableChannelsReauthenticatesOnUnauthorized()
    {
        var playlistCalls = 0;
        var handler = new StubHandler(
            playlistPage: () =>
            {
                playlistCalls++;
                return Task.FromResult(playlistCalls == 1
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    : Html(PlaylistPageHtml));
            });
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);
        Assert.Equal(1, handler.LoginPostCount);

        var channels = await client.GetPlayableChannelsAsync(CancellationToken.None);

        Assert.Single(channels);
        Assert.Equal(2, handler.LoginPostCount);
        Assert.Equal(2, playlistCalls);
    }

    [Fact]
    public async Task GetChannelsReauthenticatesOnHttp200EmptyPayload()
    {
        var returnEmptyOnce = false;
        var handler = new StubHandler(
            channels: () =>
            {
                if (returnEmptyOnce)
                {
                    returnEmptyOnce = false;
                    return Task.FromResult(Json("""{"data":[]}"""));
                }

                return Task.FromResult(Json(ChannelsJson));
            });
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);
        Assert.Equal(1, handler.LoginPostCount);

        returnEmptyOnce = true;
        var channels = await client.GetChannelsAsync(CancellationToken.None);

        Assert.Equal(2, channels.Count);
        Assert.Equal(2, handler.LoginPostCount);
    }

    [Fact]
    public async Task GetChannelsThrowsWhenStillEmptyAfterReauthentication()
    {
        var returnEmpty = false;
        var handler = new StubHandler(
            channels: () => Task.FromResult(Json(returnEmpty ? """{"data":[]}""" : ChannelsJson)));
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);

        returnEmpty = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetChannelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentStaleSessionRequestsReauthenticateOnlyOnce()
    {
        var failChannelsOnce = 0;
        var failPlaylistOnce = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCount = 0;

        var handler = new StubHandler(
            channels: async () =>
            {
                if (Interlocked.Exchange(ref failChannelsOnce, 0) == 1)
                {
                    if (Interlocked.Increment(ref enteredCount) == 2)
                    {
                        bothEntered.TrySetResult();
                    }

                    await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                return Json(ChannelsJson);
            },
            playlistPage: async () =>
            {
                if (Interlocked.Exchange(ref failPlaylistOnce, 0) == 1)
                {
                    if (Interlocked.Increment(ref enteredCount) == 2)
                    {
                        bothEntered.TrySetResult();
                    }

                    await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                return Html(PlaylistPageHtml);
            });
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);
        Assert.Equal(1, handler.LoginPostCount);

        Interlocked.Exchange(ref failChannelsOnce, 1);
        Interlocked.Exchange(ref failPlaylistOnce, 1);

        var channelsTask = client.GetChannelsAsync(CancellationToken.None);
        var playableTask = client.GetPlayableChannelsAsync(CancellationToken.None);
        await Task.WhenAll(channelsTask, playableTask);

        Assert.Equal(2, (await channelsTask).Count);
        Assert.Single(await playableTask);
        Assert.Equal(2, handler.LoginPostCount);
    }

    [Fact]
    public async Task GetChannelsReauthenticatesOn302Redirect()
    {
        var redirectOnce = false;
        var handler = new StubHandler(
            channels: () =>
            {
                if (redirectOnce)
                {
                    redirectOnce = false;
                    return Task.FromResult(Redirect("http://uzzu.tv/billing/protect/new-rewrite?f=1&token=secret"));
                }

                return Task.FromResult(Json(ChannelsJson));
            });
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);
        Assert.Equal(1, handler.LoginPostCount);

        redirectOnce = true;
        var channels = await client.GetChannelsAsync(CancellationToken.None);

        Assert.Equal(2, channels.Count);
        Assert.Equal(2, handler.LoginPostCount);
    }

    [Fact]
    public async Task GetChannelsThrowsWithSafeRedirectTargetWhenStill302AfterReauthentication()
    {
        var alwaysRedirect = false;
        var handler = new StubHandler(
            channels: () => Task.FromResult(alwaysRedirect
                ? Redirect("http://uzzu.tv/billing/login?secret=should-not-appear#frag")
                : Json(ChannelsJson)));
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);

        alwaysRedirect = true;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetChannelsAsync(CancellationToken.None));

        Assert.Equal(HttpStatusCode.Found, ex.StatusCode);
        Assert.Contains("http://uzzu.tv/billing/login", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("should-not-appear", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("frag", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, handler.LoginPostCount);
    }

    [Fact]
    public async Task GetPlayableChannelsReauthenticatesOn302Redirect()
    {
        var playlistCalls = 0;
        var handler = new StubHandler(
            playlistPage: () =>
            {
                playlistCalls++;
                return Task.FromResult(playlistCalls == 1
                    ? Redirect("http://uzzu.tv/billing/login?token=secret")
                    : Html(PlaylistPageHtml));
            });
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);
        Assert.Equal(1, handler.LoginPostCount);

        var channels = await client.GetPlayableChannelsAsync(CancellationToken.None);

        Assert.Single(channels);
        Assert.Equal(2, handler.LoginPostCount);
        Assert.Equal(2, playlistCalls);
    }

    [Fact]
    public async Task EmptyGamesPayloadDoesNotTriggerReauthentication()
    {
        var handler = new StubHandler(games: () => Task.FromResult(Json("""{"data":[]}""")));
        var client = CreateClient(handler);

        _ = await client.GetChannelsAsync(CancellationToken.None);
        Assert.Equal(1, handler.LoginPostCount);

        var games = await client.GetGamesAsync(CancellationToken.None);

        Assert.Empty(games);
        Assert.Equal(1, handler.LoginPostCount);
    }

    private static UzzuClient CreateClient(StubHandler handler)
    {
        var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "test-pass");
        return client;
    }

    private static UzzuListingsProvider CreateProvider(StubHandler handler, int cacheHours, Func<DateTime>? utcNow = null)
    {
        var config = new PluginConfiguration
        {
            Email = "person@example.test",
            Password = "test-pass",
            CacheHours = cacheHours
        };
        var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        return new UzzuListingsProvider(NullLogger<UzzuListingsProvider>.Instance, client, null, () => config, utcNow);
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Html(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "text/html")
    };

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<Task<HttpResponseMessage>> _channels;
        private readonly Func<Task<HttpResponseMessage>> _epg;
        private readonly Func<Task<HttpResponseMessage>> _games;
        private readonly Func<Task<HttpResponseMessage>> _playlistPage;
        private int _loginPostCount;
        private int _epgRequestCount;

        public StubHandler(
            Func<Task<HttpResponseMessage>>? channels = null,
            Func<Task<HttpResponseMessage>>? epg = null,
            Func<Task<HttpResponseMessage>>? games = null,
            Func<Task<HttpResponseMessage>>? playlistPage = null)
        {
            _channels = channels ?? (() => Task.FromResult(Json(ChannelsJson)));
            _epg = epg ?? (() => Task.FromResult(Json(EpgJson)));
            _games = games ?? (() => Task.FromResult(Json(GamesJson)));
            _playlistPage = playlistPage ?? (() => Task.FromResult(Html(PlaylistPageHtml)));
        }

        public int LoginPostCount => Volatile.Read(ref _loginPostCount);

        public int EpgRequestCount => Volatile.Read(ref _epgRequestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();

            if (uri.Contains("billing/login", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Post)
                {
                    Interlocked.Increment(ref _loginPostCount);
                }

                return Task.FromResult(Html("Account dashboard"));
            }

            if (uri.Contains("billing/misc/gamehog", StringComparison.Ordinal))
            {
                return _playlistPage();
            }

            if (uri.Contains("playlist.m3u8", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(PlaylistM3u, Encoding.UTF8, "application/vnd.apple.mpegurl")
                });
            }

            if (uri.Contains("api=epg", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _epgRequestCount);
                return _epg();
            }

            if (uri.Contains("api=games", StringComparison.Ordinal))
            {
                return _games();
            }

            if (uri.Contains("api=channels", StringComparison.Ordinal))
            {
                return _channels();
            }

            throw new InvalidOperationException($"Unexpected request: {uri}");
        }
    }
}
