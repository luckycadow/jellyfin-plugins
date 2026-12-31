// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.UzzuTV.Dtos;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UzzuTV;

/// <summary>
/// HTTP client for the uzzu.tv beta API and aMember authentication.
/// </summary>
public sealed partial class UzzuClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly HttpClient _loginClient;
    private readonly ILogger<UzzuClient> _logger;
    private readonly SemaphoreSlim _authenticationLock = new(1, 1);
    private readonly object _authStateLock = new();
    private string _email = string.Empty;
    private string _password = string.Empty;
    private static readonly Uri BaseUri = new("https://uzzu.tv/beta/");
    private bool _authenticated;
    private int _authGeneration;
    private Uri? _cachedPlaylistUri;

    /// <summary>
    /// Initializes a new instance of the <see cref="UzzuClient"/> class.
    /// </summary>
    public UzzuClient(HttpClient httpClient, HttpClient loginClient, ILogger<UzzuClient> logger)
    {
        _httpClient = httpClient;
        _loginClient = loginClient;
        _logger = logger;
    }

    /// <summary>
    /// Configures account credentials.
    /// </summary>
    public bool Configure(string email, string password)
    {
        var normalizedEmail = email?.Trim() ?? string.Empty;
        var normalizedPassword = password ?? string.Empty;
        lock (_authStateLock)
        {
            var changed = !string.Equals(_email, normalizedEmail, StringComparison.Ordinal)
                || !string.Equals(_password, normalizedPassword, StringComparison.Ordinal);
            if (changed)
            {
                _authGeneration++;
                _authenticated = false;
                _cachedPlaylistUri = null;
            }

            _email = normalizedEmail;
            _password = normalizedPassword;
            return changed;
        }
    }

    /// <summary>
    /// Fetches all channels visible to the configured account.
    /// </summary>
    public async Task<List<ChannelDto>> GetChannelsAsync(CancellationToken cancellationToken)
    {
        var response = await GetJsonAsync<ChannelsResponse>("?api=channels", cancellationToken).ConfigureAwait(false);
        if (response.Data.Count == 0)
        {
            throw new InvalidOperationException("Uzzu.tv returned no channels. Verify the session and subscription status.");
        }

        return response.Data;
    }

    /// <summary>
    /// Discovers the account's personal playlist and returns its playable channels.
    /// Neither the playlist URL nor stream URLs are logged or persisted by this method.
    /// </summary>
    public async Task<List<UzzuPlayableChannel>> GetPlayableChannelsAsync(CancellationToken cancellationToken)
    {
        var authGeneration = await EnsureAuthenticatedAsync(cancellationToken).ConfigureAwait(false);

        // Reuse the discovered playlist URI; only re-discover it when a fetch
        // with the cached URI fails (rotated or revoked playlist link).
        var playlistUri = _cachedPlaylistUri;
        if (playlistUri is not null)
        {
            try
            {
                return await DownloadPlaylistAsync(playlistUri, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                _logger.LogWarning("Cached uzzu.tv playlist link failed; re-discovering the playlist");
                _cachedPlaylistUri = null;
            }
        }

        var playlistPageUri = new Uri(BaseUri, "/billing/misc/gamehog");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                authGeneration = await EnsureAuthenticatedAsync(cancellationToken).ConfigureAwait(false);
            }

            using var pageResponse = await _httpClient.GetAsync(playlistPageUri, cancellationToken).ConfigureAwait(false);
            if (IsSessionExpiredResponse(pageResponse) && attempt == 0)
            {
                LogSessionRefresh(pageResponse, "playlist discovery");
                InvalidateAuthentication(authGeneration);
                continue;
            }

            EnsureSuccess(pageResponse, "playlist discovery");
            var page = await pageResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var playlistTag = PlaylistInputRegex().Match(page).Value;
            var playlistValue = InputValueRegex().Match(playlistTag).Groups["value"].Value;
            if (!Uri.TryCreate(WebUtility.HtmlDecode(playlistValue), UriKind.Absolute, out playlistUri)
                || (playlistUri.Scheme != Uri.UriSchemeHttps && playlistUri.Scheme != Uri.UriSchemeHttp))
            {
                if (attempt == 0 && LooksLikeLoginPage(pageResponse, page))
                {
                    _logger.LogDebug("Uzzu returned a login page during playlist discovery; refreshing the session");
                    InvalidateAuthentication(authGeneration);
                    continue;
                }

                throw new InvalidOperationException("Uzzu.tv did not provide a valid personal playlist. Verify that the subscription includes IPTV access.");
            }

            _cachedPlaylistUri = playlistUri;
            return await DownloadPlaylistAsync(playlistUri, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Unable to refresh the uzzu.tv session.");
    }

    private static bool LooksLikeLoginPage(HttpResponseMessage response, string body)
    {
        var finalPath = response.RequestMessage?.RequestUri?.AbsolutePath;
        return (finalPath is not null && finalPath.Contains("/billing/login", StringComparison.OrdinalIgnoreCase))
            || body.Contains("am-login-form-form", StringComparison.OrdinalIgnoreCase)
            || body.Contains("name=\"amember_login\"", StringComparison.OrdinalIgnoreCase)
            || body.Contains("name='amember_login'", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<UzzuPlayableChannel>> DownloadPlaylistAsync(Uri playlistUri, CancellationToken cancellationToken)
    {
        using var playlistResponse = await _httpClient.GetAsync(playlistUri, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(playlistResponse, "playlist download");
        var playlist = await playlistResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var channels = ParsePlaylist(playlist);
        if (channels.Count == 0)
        {
            throw new InvalidOperationException("The uzzu.tv playlist contained no playable channels.");
        }

        _logger.LogInformation("Discovered {Count} playable uzzu.tv channels", channels.Count);
        return channels;
    }

    /// <summary>
    /// Parses the extended M3U attributes needed by Jellyfin.
    /// </summary>
    public static List<UzzuPlayableChannel> ParsePlaylist(string playlist)
    {
        var channels = new List<UzzuPlayableChannel>();
        UzzuPlayableChannel? pending = null;
        foreach (var rawLine in playlist.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var separator = line.LastIndexOf(',');
                pending = new UzzuPlayableChannel
                {
                    Name = separator >= 0 ? line[(separator + 1)..].Trim() : "Uzzu TV channel",
                    PlaylistId = GetPlaylistAttribute(line, "tvg-id"),
                    LogoUrl = GetPlaylistAttribute(line, "tvg-logo"),
                    Group = GetPlaylistAttribute(line, "group-title")
                };
            }
            else if (pending is not null && line.Length > 0 && !line.StartsWith('#'))
            {
                if (Uri.TryCreate(line, UriKind.Absolute, out var streamUri)
                    && (streamUri.Scheme == Uri.UriSchemeHttps || streamUri.Scheme == Uri.UriSchemeHttp))
                {
                    pending.StreamUrl = streamUri.AbsoluteUri;
                    channels.Add(pending);
                }

                pending = null;
            }
        }

        return channels;
    }

    /// <summary>
    /// Fetches guide data for all channels for the requested UTC date range.
    /// </summary>
    public async Task<EpgResponse> GetEpgAsync(DateTime startDateUtc, DateTime endDateUtc, CancellationToken cancellationToken)
    {
        var from = startDateUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
        var to = endDateUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
        var path = $"?api=epg&from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}";
        return await GetJsonAsync<EpgResponse>(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches live and scheduled games from the uzzu.tv API.
    /// </summary>
    public async Task<List<GameDto>> GetGamesAsync(CancellationToken cancellationToken)
    {
        var response = await GetJsonAsync<GamesResponse>("?api=games", cancellationToken).ConfigureAwait(false);
        return response.Data;
    }

    private async Task<T> GetJsonAsync<T>(string relativePath, CancellationToken cancellationToken)
        where T : new()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var authGeneration = await EnsureAuthenticatedAsync(cancellationToken).ConfigureAwait(false);
            using var response = await _httpClient.GetAsync(new Uri(BaseUri, relativePath), cancellationToken).ConfigureAwait(false);
            if (IsSessionExpiredResponse(response) && attempt == 0)
            {
                LogSessionRefresh(response, relativePath);
                InvalidateAuthentication(authGeneration);
                continue;
            }

            if (IsRedirect(response))
            {
                throw new HttpRequestException(
                    $"Uzzu TV request for {relativePath} returned HTTP {(int)response.StatusCode} redirecting to {FormatRedirectTarget(response)}.",
                    null,
                    response.StatusCode);
            }

            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var result = JsonSerializer.Deserialize<T>(json, JsonOptions) ?? new T();
                if (attempt == 0 && IsSuspiciousEmptyPayload(result))
                {
                    _logger.LogDebug("Uzzu returned an empty payload for {Path}; refreshing the session", relativePath);
                    InvalidateAuthentication(authGeneration);
                    continue;
                }

                return result;
            }
            catch (JsonException) when (attempt == 0)
            {
                _logger.LogDebug("Uzzu returned a non-JSON response for {Path}; refreshing the session", relativePath);
                InvalidateAuthentication(authGeneration);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("Uzzu returned an invalid API response. Verify account access.", ex);
            }
        }

        throw new InvalidOperationException("Unable to refresh the uzzu.tv session.");
    }

    private static bool IsSuspiciousEmptyPayload<T>(T result)
    {
        switch (result)
        {
            case ChannelsResponse channels:
                return channels.Data.Count == 0;
            case EpgResponse epg:
                foreach (var programs in epg.Data.Values)
                {
                    if (programs is { Count: > 0 })
                    {
                        return false;
                    }
                }

                return true;
            default:
                return false;
        }
    }

    private void InvalidateAuthentication(int failedGeneration)
    {
        lock (_authStateLock)
        {
            if (_authGeneration == failedGeneration)
            {
                _authenticated = false;
            }
        }
    }

    private async Task<int> EnsureAuthenticatedAsync(CancellationToken cancellationToken)
    {
        lock (_authStateLock)
        {
            if (string.IsNullOrWhiteSpace(_email) || string.IsNullOrEmpty(_password))
            {
                throw new InvalidOperationException("Enter your uzzu.tv email and password in the Uzzu TV plugin configuration.");
            }

            if (_authenticated)
            {
                return _authGeneration;
            }
        }

        // aMember login is at the domain root (/billing/login), not under
        // the /beta/ API prefix.  The /beta/ path triggers a protect-layer
        // redirect that breaks the login POST with a 301/302 response.
        var rootUri = new Uri(BaseUri, "/");
        var loginUri = new Uri(rootUri, "billing/login");

        await _authenticationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_authStateLock)
            {
                if (_authenticated)
                {
                    return _authGeneration;
                }
            }
            using var loginPageResponse = await _loginClient.GetAsync(loginUri, cancellationToken).ConfigureAwait(false);

            // If the login page returns a 3xx redirect, the session cookies
            // may already be valid.  Skip the POST and validate directly.
            if ((int)loginPageResponse.StatusCode is >= 300 and < 400)
            {
                _logger.LogInformation("Uzzu TV login page returned HTTP {StatusCode}; skipping login POST", (int)loginPageResponse.StatusCode);
            }
            else
            {
                EnsureSuccess(loginPageResponse, "login page");
                var loginPage = await loginPageResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var attemptTag = LoginAttemptTagRegex().Match(loginPage).Value;
                var attemptId = InputValueRegex().Match(attemptTag).Groups["value"].Value;

                var fields = new List<KeyValuePair<string, string>>
                {
                    new("amember_login", _email),
                    new("amember_pass", _password),
                    new("remember_login", "1")
                };
                if (!string.IsNullOrEmpty(attemptId))
                {
                    fields.Add(new("login_attempt_id", attemptId));
                }

                using var content = new FormUrlEncodedContent(fields);
                using var loginResponse = await _loginClient.PostAsync(loginUri, content, cancellationToken).ConfigureAwait(false);
                if (loginResponse.IsSuccessStatusCode)
                {
                    var result = await loginResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (result.Contains("am-login-form-form", StringComparison.OrdinalIgnoreCase)
                        || result.Contains("am-member-error", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Uzzu.tv login failed. Check the email, password, subscription, and any CAPTCHA requirement.");
                    }
                }
                else if ((int)loginResponse.StatusCode is >= 300 and < 400)
                {
                    // aMember redirects somewhere on success.  Accept any 3xx
                    // redirect; the channels API call below confirms the session.
                    _logger.LogInformation("Uzzu TV login POST returned HTTP {StatusCode}", (int)loginResponse.StatusCode);
                }
                else
                {
                    EnsureSuccess(loginResponse, "login submission");
                }
            }

            // The shared cookie jar retains Set-Cookie even when we don't visit
            // the member page. Only the protected API confirms authentication.
            using var validationResponse = await _httpClient.GetAsync(new Uri(BaseUri, "?api=channels"), cancellationToken).ConfigureAwait(false);
            EnsureSuccess(validationResponse, "session validation");
            var validationJson = await validationResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var channels = JsonSerializer.Deserialize<ChannelsResponse>(validationJson, JsonOptions);
                if (channels?.Data is not { Count: > 0 })
                {
                    throw new InvalidOperationException("Uzzu.tv returned no channels. Verify that the account has an active subscription.");
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("Uzzu.tv login did not establish a valid API session. Check the account credentials and CAPTCHA requirement.", ex);
            }

            int generation;
            lock (_authStateLock)
            {
                _authGeneration++;
                _authenticated = true;
                generation = _authGeneration;
            }

            _logger.LogInformation("Authenticated with uzzu.tv");
            return generation;
        }
        finally
        {
            _authenticationLock.Release();
        }
    }

    private static bool IsRedirect(HttpResponseMessage response) =>
        (int)response.StatusCode is >= 300 and < 400;

    private static bool IsSessionExpiredResponse(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.Unauthorized
        || response.StatusCode == HttpStatusCode.Forbidden
        || IsRedirect(response);

    private void LogSessionRefresh(HttpResponseMessage response, string stage)
    {
        if (IsRedirect(response))
        {
            _logger.LogInformation(
                "Uzzu returned HTTP {StatusCode} redirecting to {Target} for {Stage}; refreshing the session",
                (int)response.StatusCode,
                FormatRedirectTarget(response),
                stage);
        }
        else
        {
            _logger.LogDebug(
                "Uzzu returned HTTP {StatusCode} for {Stage}; refreshing the session",
                (int)response.StatusCode,
                stage);
        }
    }

    private static string FormatRedirectTarget(HttpResponseMessage response)
    {
        var location = response.Headers.Location;
        if (location is null)
        {
            return "(no Location header)";
        }

        if (location.IsAbsoluteUri)
        {
            return $"{location.Scheme}://{location.Host}{location.AbsolutePath}";
        }

        var raw = location.OriginalString;
        var cutIndex = raw.IndexOfAny(['?', '#']);
        return cutIndex >= 0 ? raw[..cutIndex] : raw;
    }

    private static void EnsureSuccess(HttpResponseMessage response, string stage)
    {
        if (IsRedirect(response))
        {
            throw new HttpRequestException(
                $"Uzzu TV {stage} returned HTTP {(int)response.StatusCode} redirecting to {FormatRedirectTarget(response)}.",
                null,
                response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Uzzu TV {stage} returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }
    }

    private static string? GetPlaylistAttribute(string line, string name)
    {
        foreach (Match match in PlaylistAttributeRegex().Matches(line))
        {
            if (string.Equals(match.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase))
            {
                return WebUtility.HtmlDecode(match.Groups["value"].Value);
            }
        }

        return null;
    }

    [GeneratedRegex("<input\\b[^>]*\\bid=[\"']gamehog-url-short[\"'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex PlaylistInputRegex();

    [GeneratedRegex("""(?<name>[a-z0-9-]+)=\s*(?<quote>["'])(?<value>.*?)\k<quote>""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex PlaylistAttributeRegex();

    [GeneratedRegex("<input\\b[^>]*\\bname=[\"']login_attempt_id[\"'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex LoginAttemptTagRegex();

    [GeneratedRegex("\\bvalue=[\"'](?<value>[^\"']*)[\"']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex InputValueRegex();
}
