// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Net.Http;
using System.Text;
using Jellyfin.Plugin.UzzuTV;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace UzzuJellyfinPlugin.Tests;

public sealed class UzzuClientTests
{
    private const string ChannelsJson = """
        {"data":[{"id":1,"ref":"6","name":"NFL Network","logo":"?api=img&h=test","group":"Default","epg_key":"nflnetwork.us","is_favorite":false,"status":"live"}]}
        """;
    private const string LoginForm = "<input name='login_attempt_id' value='attempt-123'>";

    [Theory]
    [InlineData("https://uzzu.tv")]
    [InlineData("https://www.uzzu.tv/")]
    public void ConfigureAcceptsOfficialUzzuTvHttpsHosts(string baseUrl)
    {
        using var httpClient = new HttpClient();
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);

        client.Configure("person@example.test", "not-a-real-password", baseUrl);
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("https://uzzu.tv.evil.example")]
    [InlineData("http://uzzu.tv")]
    public void ConfigureRejectsUnofficialOrInsecureBaseUrls(string baseUrl)
    {
        using var httpClient = new HttpClient();
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);

        var error = Assert.Throws<ArgumentException>(
            () => client.Configure("person@example.test", "not-a-real-password", baseUrl));
        Assert.Equal("baseUrl", error.ParamName);
    }

    [Fact]
    public async Task GetChannelsAsyncAuthenticatesAndParsesChannels()
    {
        var handler = new StubHttpMessageHandler(
            Html("<form><input type='hidden' value='attempt-123' name='login_attempt_id'></form>"),
            Html("<html><body>Account dashboard</body></html>"),
            Json(ChannelsJson),
            Json(ChannelsJson));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "not-a-real-password", "https://uzzu.tv/beta/");

        var channels = await client.GetChannelsAsync(CancellationToken.None);

        var channel = Assert.Single(channels);
        Assert.Equal(1, channel.Id);
        Assert.Equal("NFL Network", channel.Name);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Equal("https://uzzu.tv/billing/login", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal("https://uzzu.tv/billing/login", handler.Requests[1].RequestUri!.AbsoluteUri);
        Assert.Equal("https://uzzu.tv/beta/?api=channels", handler.Requests[2].RequestUri!.AbsoluteUri);
        Assert.Contains("amember_login=person%40example.test", handler.RequestBodies[1]);
        Assert.Contains("amember_pass=not-a-real-password", handler.RequestBodies[1]);
        Assert.Contains("login_attempt_id=attempt-123", handler.RequestBodies[1]);
    }

    [Fact]
    public async Task GetEpgAsyncParsesProgramsAndUsesDateRange()
    {
        const string epgJson = """
            {"from":"2026-12-06T00:00:00+00:00","to":"2026-12-08T00:00:00+00:00","data":{"1":[{"title":"Game","description":"Description","category":"Sports","start":"2026-12-06T18:00:00+00:00","end":"2026-12-06T21:30:00+00:00"}]}}
            """;
        var handler = new StubHttpMessageHandler(
            Html("<input name='login_attempt_id' value='attempt-123'>"),
            Html("Account dashboard"),
            Json(ChannelsJson),
            Json(epgJson));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "not-a-real-password", "https://uzzu.tv/beta/");

        var response = await client.GetEpgAsync(
            new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        var program = Assert.Single(response.Data["1"]);
        Assert.Equal("Game", program.Title);
        Assert.Equal("Sports", program.Category);
        var requestUri = Assert.Single(handler.Requests, request => request.RequestUri!.Query.Contains("api=epg")).RequestUri!;
        Assert.Contains("from=2026-12-06T00%3A00%3A00%2B00%3A00", requestUri.Query);
        Assert.Contains("to=2026-12-08T00%3A00%3A00%2B00%3A00", requestUri.Query);
    }

    [Fact]
    public async Task GetPlayableChannelsAsyncDiscoversAndParsesPersonalPlaylist()
    {
        const string playlist = """
            #EXTM3U
            #EXTINF:0 tvg-id="nflnetwork.us" tvg-logo="https://img.example.test/nfl.png" group-title="Default",NFL Network
            https://streams.example.test/nfl/index.m3u8
            #EXTINF:0 tvg-id="event-home" group-title="NFL",Example Team @ Other Team-H
            https://cdn.example.test/event/index.m3u8
            """;
        var handler = new StubHttpMessageHandler(
            Html("<input name='login_attempt_id' value='attempt-123'>"),
            Html("Account dashboard"),
            Json(ChannelsJson),
            Html("<input type='text' readonly id='gamehog-url-short' value='https://account.example.test/personal/playlist.m3u8'>"),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(playlist, Encoding.UTF8, "audio/x-mpegurl")
            });
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "not-a-real-password", "https://uzzu.tv/beta/");

        var channels = await client.GetPlayableChannelsAsync(CancellationToken.None);

        Assert.Equal(2, channels.Count);
        Assert.Equal("NFL Network", channels[0].Name);
        Assert.Equal("nflnetwork.us", channels[0].PlaylistId);
        Assert.Equal("Default", channels[0].Group);
        Assert.Equal("https://streams.example.test/nfl/index.m3u8", channels[0].StreamUrl);
        Assert.Equal("Example Team @ Other Team-H", channels[1].Name);
        Assert.Equal("https://cdn.example.test/event/index.m3u8", channels[1].StreamUrl);
        Assert.Equal("https://uzzu.tv/billing/misc/gamehog", handler.Requests[3].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public void ParsePlaylistSkipsEntriesWithoutValidHttpStreams()
    {
        const string playlist = """
            #EXTM3U
            #EXTINF:0,Valid channel
            https://streams.example.test/valid/index.m3u8
            #EXTINF:0,Invalid channel
            file:///etc/passwd
            #EXTINF:0,Missing stream
            """;

        var channel = Assert.Single(UzzuClient.ParsePlaylist(playlist));
        Assert.Equal("Valid channel", channel.Name);
        Assert.Equal("https://streams.example.test/valid/index.m3u8", channel.StreamUrl);
    }

    [Fact]
    public async Task FailedLoginThrowsUsefulError()
    {
        var handler = new StubHttpMessageHandler(
            Html("<input name='login_attempt_id' value='attempt-123'>"),
            Html("<form class='am-login-form-form'>Invalid username or password</form>"));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "wrong-password", "https://uzzu.tv/beta/");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetChannelsAsync(CancellationToken.None));
        Assert.Contains("login failed", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(HttpStatusCode.Found, "http://uzzu.tv/billing/member")]
    [InlineData(HttpStatusCode.MovedPermanently, "/billing/member/")]
    public async Task MemberRedirectIsNotFollowedAndSessionIsValidated(HttpStatusCode status, string location)
    {
        var handler = new StubHttpMessageHandler(Html(LoginForm), Redirect(status, location), Json(ChannelsJson), Json(ChannelsJson));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "test-password", "https://uzzu.tv/beta/");

        Assert.Single(await client.GetChannelsAsync(CancellationToken.None));
        Assert.Equal(
            new[] { "/billing/login", "/billing/login", "/beta/?api=channels", "/beta/?api=channels" },
            handler.Requests.Select(request => request.RequestUri!.PathAndQuery));
    }

    [Theory]
    [InlineData(HttpStatusCode.Found, "http://uzzu.tv/billing/member")]
    [InlineData(HttpStatusCode.MovedPermanently, "/billing/member/")]
    public async Task LoginPageMemberRedirectSkipsPostAndValidatesSession(HttpStatusCode status, string location)
    {
        var handler = new StubHttpMessageHandler(
            Redirect(status, location),
            Json(ChannelsJson),
            Json(ChannelsJson));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "test-password", "https://uzzu.tv/beta/");

        Assert.Single(await client.GetChannelsAsync(CancellationToken.None));
        Assert.Equal(
            new[] { "/billing/login", "/beta/?api=channels", "/beta/?api=channels" },
            handler.Requests.Select(request => request.RequestUri!.PathAndQuery));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task LoginPageErrorFailsWithStage(HttpStatusCode status)
    {
        var handler = new StubHttpMessageHandler(
            new HttpResponseMessage(status));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "test-password", "https://uzzu.tv/beta/");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetChannelsAsync(CancellationToken.None));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal($"Uzzu TV login page returned HTTP {(int)status}.", error.Message);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task LoginSubmissionErrorFailsWithStage(HttpStatusCode status)
    {
        var handler = new StubHttpMessageHandler(Html(LoginForm), new HttpResponseMessage(status));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "test-password", "https://uzzu.tv/beta/");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetChannelsAsync(CancellationToken.None));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal($"Uzzu TV login submission returned HTTP {(int)status}.", error.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Found, "/dashboard")]
    [InlineData(HttpStatusCode.MovedPermanently, "/billing")]
    [InlineData(HttpStatusCode.SeeOther, "/billing/member/")]
    public async Task SameHostRedirectAfterLoginIsAcceptedAsSuccess(HttpStatusCode status, string location)
    {
        var handler = new StubHttpMessageHandler(
            Html(LoginForm),
            Redirect(status, location),
            Json(ChannelsJson),
            Json(ChannelsJson));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "test-password", "https://uzzu.tv/beta/");

        Assert.Single(await client.GetChannelsAsync(CancellationToken.None));
        // Login page GET, POST, validation, and channels fetch.
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task ValidationRedirectIdentifiesValidationStage()
    {
        var handler = new StubHttpMessageHandler(
            Html(LoginForm), Redirect(HttpStatusCode.Found, "http://uzzu.tv/billing/member"),
            Redirect(HttpStatusCode.MovedPermanently, "http://uzzu.tv/beta/?api=channels"));
        using var httpClient = new HttpClient(handler);
        var client = new UzzuClient(httpClient, httpClient, NullLogger<UzzuClient>.Instance);
        client.Configure("person@example.test", "test-password", "https://uzzu.tv/beta/");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetChannelsAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.MovedPermanently, error.StatusCode);
        Assert.Contains("session validation", error.Message);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task FactoryLoginClientRetainsCookiesWithoutFollowingRedirect()
    {
        // Exercise the registered handlers over loopback, with synthetic data only.
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/login", (HttpContext context) =>
        {
            context.Response.Cookies.Append("form", "fixture", new CookieOptions { Path = "/" });
            return Results.Ok();
        });
        app.MapPost("/login", (HttpContext context) =>
        {
            if (context.Request.Cookies["form"] != "fixture")
            {
                return Results.BadRequest();
            }

            context.Response.Cookies.Append("session", "fixture", new CookieOptions { Path = "/" });
            return Results.Redirect("/member");
        });
        app.MapGet("/member", () => Results.Ok());
        app.MapGet("/channels", (HttpContext context) =>
            context.Request.Cookies["session"] == "fixture" ? Results.Ok() : Results.Unauthorized());
        await app.StartAsync();

        var services = new ServiceCollection();
        new ServiceRegistrator().RegisterServices(services, null!);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var dataClient = factory.CreateClient("UzzuTV");
        using var loginClient = factory.CreateClient("UzzuTV.Login");
        var origin = new Uri(app.Urls.Single());
        var login = new Uri(origin, "/login");

        using var form = await dataClient.GetAsync(login);
        Assert.Equal(HttpStatusCode.OK, form.StatusCode);
        using var content = new StringContent(string.Empty);
        using var response = await loginClient.PostAsync(login, content);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/member", response.Headers.Location?.OriginalString);
        using var channels = await dataClient.GetAsync(new Uri(origin, "/channels"));
        Assert.Equal(HttpStatusCode.OK, channels.StatusCode);
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string? location)
    {
        var response = new HttpResponseMessage(status);
        if (location is not null)
        {
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        }

        return response;
    }

    private static HttpResponseMessage Html(string content)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "text/html")
        };
    }

    private static HttpResponseMessage Json(string content)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;

        public StubHttpMessageHandler(params HttpResponseMessage[] responses)
        {
            _responses = new Queue<HttpResponseMessage>(responses);
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }

            return _responses.Dequeue();
        }
    }
}
