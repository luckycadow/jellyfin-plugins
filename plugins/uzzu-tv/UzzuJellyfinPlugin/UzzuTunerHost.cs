// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.UzzuTV.Dtos;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UzzuTV;

/// <summary>
/// Provides native Jellyfin playback using the authenticated account's personal playlist.
/// </summary>
public sealed partial class UzzuTunerHost : ITunerHost, IConfigurableTunerHost
{
    private const string DeviceId = "uzzu-tv";
    private readonly UzzuClient _client;
    private readonly IServerConfigurationManager _configuration;
    private readonly ILogger<UzzuTunerHost> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private List<ChannelInfo>? _channels;
    private Dictionary<string, UzzuPlayableChannel>? _streams;
    private DateTime _channelsExpireUtc = DateTime.MinValue;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private const int BackgroundRefreshSeconds = 30;
    private int _configuredCacheHours = -1;
    private string _tunerHostId = DeviceId;

    /// <summary>
    /// Initializes a new instance of the <see cref="UzzuTunerHost"/> class.
    /// </summary>
    public UzzuTunerHost(
        UzzuClient client,
        IServerConfigurationManager configuration,
        ILogger<UzzuTunerHost> logger)
    {
        _client = client;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Gets the UTC time of the last successful channel refresh. The listings
    /// provider uses it to drop its channel cache whenever the tuner refreshes,
    /// so guide channel ids never lag behind tuner channel ids.
    /// </summary>
    internal DateTime LastRefreshUtc => _lastRefreshUtc;

    /// <inheritdoc />
    public string Name => "Uzzu TV";

    /// <inheritdoc />
    public string Type => "uzzu-tv";

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <inheritdoc />
    public async Task<List<ChannelInfo>> GetChannels(bool enableCache, CancellationToken cancellationToken)
    {
        ConfigureClient();
        if (!enableCache || _channels is null || DateTime.UtcNow >= _channelsExpireUtc)
        {
            await RefreshChannelsAsync(cancellationToken, force: !enableCache).ConfigureAwait(false);
        }

        return _channels ?? new List<ChannelInfo>();
    }

    /// <inheritdoc />
    public async Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(string channelId, CancellationToken cancellationToken)
    {
        var channel = await GetPlayableChannelAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (channel is null)
        {
            return new List<MediaSourceInfo>();
        }

        return new List<MediaSourceInfo> { CreateMediaSource(channelId, channel.StreamUrl) };
    }

    /// <inheritdoc />
    public async Task<ILiveStream> GetChannelStream(
        string channelId,
        string streamId,
        IList<ILiveStream> currentLiveStreams,
        CancellationToken cancellationToken)
    {
        var tunerCount = Math.Max(0, UzzuPlugin.Instance?.Configuration?.TunerCount ?? 0);
        var accountStreams = currentLiveStreams.Count(stream => string.Equals(stream.TunerHostId, _tunerHostId, StringComparison.OrdinalIgnoreCase));
        if (tunerCount > 0 && accountStreams >= tunerCount)
        {
            throw new LiveTvConflictException("The configured Uzzu TV simultaneous stream limit has been reached.");
        }

        var channel = await GetPlayableChannelAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (channel is null)
        {
            throw new FileNotFoundException("The requested Uzzu TV channel is no longer available.");
        }

        var source = CreateMediaSource(channelId, channel.StreamUrl);
        var liveStream = new UzzuLiveStream(source, _tunerHostId);
        await liveStream.Open(cancellationToken).ConfigureAwait(false);
        return liveStream;
    }

    /// <inheritdoc />
    public Task<List<TunerHostInfo>> DiscoverDevices(int discoveryDurationMs, CancellationToken cancellationToken)
    {
        return Task.FromResult(new List<TunerHostInfo>
        {
            new()
            {
                Type = Type,
                DeviceId = DeviceId,
                FriendlyName = "Uzzu TV account",
                Url = "https://uzzu.tv/beta/",
                TunerCount = Math.Max(0, UzzuPlugin.Instance?.Configuration?.TunerCount ?? 0),
                AllowStreamSharing = false,
                EnableStreamLooping = false,
                ReadAtNativeFramerate = false,
                IgnoreDts = true
            }
        });
    }

    /// <inheritdoc />
    public async Task Validate(TunerHostInfo info)
    {
        ConfigureClient();
        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await RefreshChannelsAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutSource.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "Timed out while contacting uzzu.tv. Check the server network connectivity and the configured base URL.",
                ex);
        }
        if ((_channels?.Count ?? 0) == 0)
        {
            throw new InvalidOperationException("No playable Uzzu TV channels were returned. Verify the account subscription.");
        }
    }

    internal static MediaSourceInfo CreateMediaSource(string channelId, string streamUrl)
    {
        return new MediaSourceInfo
        {
            Id = "uzzu-stream-" + channelId,
            Path = streamUrl,
            Protocol = MediaProtocol.Http,
            IsInfiniteStream = true,
            IsRemote = true,
            RequiresOpening = true,
            RequiresClosing = true,
            RequiresLooping = false,
            ReadAtNativeFramerate = false,
            IgnoreDts = true,
            SupportsDirectPlay = false,
            SupportsDirectStream = true,
            UseMostCompatibleTranscodingProfile = true,
            FallbackMaxStreamingBitrate = 30000000,
            RequiredHttpHeaders = new Dictionary<string, string>
            {
                ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36"
            },
            MediaStreams = new[]
            {
                new MediaStream
                {
                    Type = MediaStreamType.Video,
                    Index = -1,
                    IsInterlaced = true
                },
                new MediaStream
                {
                    Type = MediaStreamType.Audio,
                    Index = -1
                }
            }
        };
    }

    private async Task<UzzuPlayableChannel?> GetPlayableChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        ConfigureClient();

        // Fast path: serve tune-in from the cached stream map so channel
        // selection is immediate instead of re-fetching the playlist. A
        // throttled background refresh keeps short-lived stream URLs fresh.
        if (_streams is not null
            && DateTime.UtcNow < _channelsExpireUtc
            && _streams.TryGetValue(channelId, out var cached))
        {
            if (DateTime.UtcNow - _lastRefreshUtc > TimeSpan.FromSeconds(BackgroundRefreshSeconds))
            {
                _ = RefreshChannelsInBackground();
            }

            return cached;
        }

        // Slow path: cache missing, expired, or channel unknown. Block on a
        // full refresh so playback never uses a dead stream URL.
        await RefreshChannelsAsync(cancellationToken, force: true).ConfigureAwait(false);
        if (_streams is not null && _streams.TryGetValue(channelId, out var channel))
        {
            return channel;
        }

        return null;
    }

    /// <summary>
    /// Warms the channel and stream caches in the background after server
    /// startup so the first guide tune-in does not wait on a full refresh.
    /// </summary>
    public Task WarmUpAsync(CancellationToken cancellationToken)
    {
        _ = RefreshChannelsInBackground();
        return Task.CompletedTask;
    }

    private async Task RefreshChannelsInBackground()
    {
        try
        {
            ConfigureClient();
            await RefreshChannelsAsync(CancellationToken.None, force: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Background uzzu.tv channel refresh failed; cached channels remain in use");
        }
    }

    private async Task RefreshChannelsAsync(CancellationToken cancellationToken, bool force = false)
    {
        if (!force && _channels is not null && DateTime.UtcNow < _channelsExpireUtc)
        {
            return;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!force && _channels is not null && DateTime.UtcNow < _channelsExpireUtc)
            {
                return;
            }

            var guideTask = _client.GetChannelsAsync(cancellationToken);
            var playlistTask = _client.GetPlayableChannelsAsync(cancellationToken);
            var gamesTask = GetGamesSafeAsync(cancellationToken);
            await Task.WhenAll(guideTask, playlistTask, gamesTask).ConfigureAwait(false);
            var guideChannels = await guideTask.ConfigureAwait(false);
            var playableChannels = await playlistTask.ConfigureAwait(false);
            var games = await gamesTask.ConfigureAwait(false);

            var hideUnmapped = UzzuPlugin.Instance?.Configuration?.HideUnmappedChannels ?? false;
            var catalog = UzzuChannelCatalog.Build(guideChannels, playableChannels, games, hideUnmapped, _tunerHostId);

            _channels = catalog.Channels;
            _streams = catalog.Streams;
            _lastRefreshUtc = DateTime.UtcNow;
            _channelsExpireUtc = _lastRefreshUtc.AddHours(Math.Clamp(UzzuPlugin.Instance?.Configuration?.CacheHours ?? 6, 1, 24));
            _logger.LogInformation(
                "Loaded {PlayableCount} playable Uzzu TV channels; {GuideCount} have automatic EPG mappings",
                catalog.Channels.Count,
                catalog.MappedGuideChannels);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<List<GameDto>> GetGamesSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var games = await _client.GetGamesAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogDebug("Fetched {Count} uzzu.tv games for stale channel filtering", games.Count);
            return games;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Unable to fetch uzzu.tv games; stale game channels may appear");
            return new List<GameDto>();
        }
    }

    private void ConfigureClient()
    {
        var config = UzzuPlugin.Instance?.Configuration
            ?? throw new InvalidOperationException("The Uzzu TV plugin has not been initialized.");
        bool changed;
        try
        {
            changed = _client.Configure(config.Email, config.Password, config.BaseUrl);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Invalid Uzzu TV plugin configuration; fix the base URL in the plugin settings");
            throw;
        }
        var cacheHours = Math.Clamp(config.CacheHours, 1, 24);
        var liveTvOptions = _configuration.GetConfiguration("livetv") as LiveTvOptions;
        var configuredHost = liveTvOptions?.TunerHosts.FirstOrDefault(host =>
            string.Equals(host.Type, Type, StringComparison.OrdinalIgnoreCase)
            || string.Equals(host.DeviceId, DeviceId, StringComparison.OrdinalIgnoreCase));
        var tunerHostId = string.IsNullOrWhiteSpace(configuredHost?.Id) ? DeviceId : configuredHost.Id;
        if (changed || cacheHours != _configuredCacheHours || tunerHostId != _tunerHostId)
        {
            _channels = null;
            _streams = null;
            _configuredCacheHours = cacheHours;
            _tunerHostId = tunerHostId;
        }
    }

    internal static string CleanChannelName(string name)
    {
        // Strip -H / -A feed suffixes and replace with (Home) / (Away)
        if (name.EndsWith("-H", StringComparison.OrdinalIgnoreCase))
        {
            var baseName = name[..^2].Trim();
            return $"{baseName} (Home)";
        }
        if (name.EndsWith("-A", StringComparison.OrdinalIgnoreCase))
        {
            var baseName = name[..^2].Trim();
            return $"{baseName} (Away)";
        }
        return name;
    }

    internal static string NormalizeName(string? value)
    {
        var normalized = (value ?? string.Empty).ToLowerInvariant().Replace('&', ' ');
        normalized = ChannelNoiseRegex().Replace(normalized, " ");
        normalized = NonAlphanumericRegex().Replace(normalized, " ");
        return string.Join(' ', normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    internal static string CreateChannelId(string name, string streamUrl, HashSet<string> usedIds)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeName(name)));
        var baseId = "uzzu_" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
        var id = baseId;
        if (!usedIds.Add(id))
        {
            hash = SHA256.HashData(Encoding.UTF8.GetBytes(streamUrl));
            id = baseId + "_" + Convert.ToHexString(hash)[..8].ToLowerInvariant();
            usedIds.Add(id);
        }

        return id;
    }

    internal static bool IsGameNameMatch(string channelName, string gameName)
    {
        // Strip -H/-A feed suffixes before comparing so
        // "Tennessee Titans @ Detroit Lions-H" matches "Tennessee Titans @ Detroit Lions"
        var n1 = NormalizeName(channelName);
        var n2 = NormalizeName(gameName);
        // Remove trailing " h" or " a" that came from -H/-A feed suffixes
        n1 = StripFeedSuffix(n1);
        n2 = StripFeedSuffix(n2);
        return n1.Contains(n2, StringComparison.Ordinal) || n2.Contains(n1, StringComparison.Ordinal);
    }

    private static string StripFeedSuffix(string normalized)
    {
        if (normalized.EndsWith(" h", StringComparison.Ordinal))
            return normalized[..^2];
        if (normalized.EndsWith(" a", StringComparison.Ordinal))
            return normalized[..^2];
        return normalized;
    }

    [GeneratedRegex("\\b(high\\s+definition|hd|east|west)\\b", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ChannelNoiseRegex();

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NonAlphanumericRegex();
}
