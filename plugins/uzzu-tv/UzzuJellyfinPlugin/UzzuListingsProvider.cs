// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.UzzuTV.Config;
using Jellyfin.Plugin.UzzuTV.Dtos;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UzzuTV;

/// <summary>
/// Provides uzzu.tv channels and guide data to Jellyfin Live TV.
/// </summary>
public sealed class UzzuListingsProvider : IListingsProvider
{
    internal static readonly TimeSpan EmptyEpgBackoff = TimeSpan.FromMinutes(5);

    private readonly ILogger<UzzuListingsProvider> _logger;
    private readonly UzzuClient _client;
    private readonly UzzuTunerHost? _tunerHost;
    private readonly Func<PluginConfiguration?> _getConfiguration;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _channelRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _epgRefreshLock = new(1, 1);
    private readonly object _configurationSync = new();
    private List<ChannelInfo>? _channelCache;
    private DateTime _channelCacheExpiry = DateTime.MinValue;
    private DateTime _channelCacheBuiltUtc = DateTime.MinValue;
    private volatile Dictionary<string, string>? _channelNameMap;
    private EpgCache? _epgCache;
    private DateTime _emptyEpgBackoffUntilUtc = DateTime.MinValue;
    private int _configuredCacheHours = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="UzzuListingsProvider"/> class.
    /// </summary>
    public UzzuListingsProvider(ILogger<UzzuListingsProvider> logger, UzzuClient client, UzzuTunerHost tunerHost)
        : this(logger, client, tunerHost, () => UzzuPlugin.Instance?.Configuration)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UzzuListingsProvider"/> class
    /// with an explicit configuration source (used by tests).
    /// </summary>
    internal UzzuListingsProvider(
        ILogger<UzzuListingsProvider> logger,
        UzzuClient client,
        UzzuTunerHost? tunerHost,
        Func<PluginConfiguration?> getConfiguration,
        Func<DateTime>? utcNow = null)
    {
        _logger = logger;
        _client = client;
        _tunerHost = tunerHost;
        _getConfiguration = getConfiguration;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <inheritdoc />
    public string Name => "Uzzu TV";

    /// <inheritdoc />
    public string Type => nameof(UzzuListingsProvider);

    /// <inheritdoc />
    public async Task<List<ChannelInfo>> GetChannels(ListingsProviderInfo info, CancellationToken cancellationToken)
    {
        LoadConfiguration();
        if (ChannelCacheIsFresh())
        {
            return _channelCache!;
        }

        await _channelRefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (ChannelCacheIsFresh())
            {
                return _channelCache!;
            }

            try
            {
                var guideChannels = await _client.GetChannelsAsync(cancellationToken).ConfigureAwait(false);
                var playableChannels = await _client.GetPlayableChannelsAsync(cancellationToken).ConfigureAwait(false);

                // Fetch current games to filter stale game channels
                List<GameDto> games = new();
                try
                {
                    games = await _client.GetGamesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Unable to fetch uzzu.tv games; stale game channels may appear");
                }

                var hideUnmapped = _getConfiguration()?.HideUnmappedChannels ?? false;
                var catalog = UzzuChannelCatalog.Build(guideChannels, playableChannels, games, hideUnmapped);
                var channels = catalog.Channels;
                var nameMap = catalog.NameMap;
                _channelCache = channels;
                _channelNameMap = nameMap;
                _channelCacheBuiltUtc = DateTime.UtcNow;
                _channelCacheExpiry = _channelCacheBuiltUtc.AddHours(GetCacheHours());
                return channels;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_channelCache is not null)
                {
                    _logger.LogWarning(ex, "Unable to refresh uzzu.tv channels; using cached list");
                    return _channelCache;
                }

                _logger.LogError(ex, "Unable to fetch channels from uzzu.tv");
                throw;
            }
        }
        finally
        {
            _channelRefreshLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IEnumerable<ProgramInfo>> GetProgramsAsync(
        ListingsProviderInfo info,
        string channelId,
        DateTime startDateUtc,
        DateTime endDateUtc,
        CancellationToken cancellationToken)
    {
        LoadConfiguration();
        startDateUtc = startDateUtc.ToUniversalTime();
        endDateUtc = endDateUtc.ToUniversalTime();
        if (endDateUtc <= startDateUtc)
        {
            return Array.Empty<ProgramInfo>();
        }

        var cache = await GetEpgCacheAsync(startDateUtc, endDateUtc, cancellationToken).ConfigureAwait(false);

        // 1. Check API EPG data for this channel
        if (cache is not null && cache.Response.Data.TryGetValue(channelId, out var programs))
        {
            return programs
                .Select(program => MapToProgramInfo(program, channelId))
                .Where(program => program is not null
                    && program.StartDate < endDateUtc
                    && program.EndDate > startDateUtc)
                .Cast<ProgramInfo>()
                .OrderBy(program => program.StartDate)
                .ToList();
        }

        // 2. Try game-based EPG from channel name
        var channelName = _channelNameMap?.GetValueOrDefault(channelId) ?? string.Empty;
        if (string.IsNullOrEmpty(channelName))
        {
            // GetChannels may not have been called yet; populate the name map
            await GetChannels(new ListingsProviderInfo(), cancellationToken).ConfigureAwait(false);
            channelName = _channelNameMap?.GetValueOrDefault(channelId) ?? string.Empty;
        }

        _logger.LogDebug("GetProgramsAsync for channel {ChannelId}: name='{ChannelName}', games={GameCount}", channelId, channelName, cache?.Games.Count ?? -1);

        if (cache is not null && !string.IsNullOrEmpty(channelName))
        {
            var gamePrograms = BuildGamePrograms(channelId, channelName, cache.Games, startDateUtc, endDateUtc);
            _logger.LogDebug("BuildGamePrograms returned {Count} programs for channel {ChannelId}", gamePrograms.Count, channelId);
            if (gamePrograms.Count > 0)
            {
                return gamePrograms;
            }
        }

        // 3. Fallback: generic Live Sports program
        return new[] { CreateLiveSportsProgram(channelId, startDateUtc, endDateUtc) };
    }

    /// <inheritdoc />
    public async Task Validate(ListingsProviderInfo info, bool validateLogin, bool validateListings)
    {
        LoadConfiguration();
        var channels = await _client.GetChannelsAsync(CancellationToken.None).ConfigureAwait(false);
        if (channels.Count == 0)
        {
            throw new InvalidOperationException("Uzzu.tv returned no channels. Verify that the account has an active subscription.");
        }
    }

    /// <inheritdoc />
    public Task<List<NameIdPair>> GetLineups(ListingsProviderInfo info, string country, string location)
    {
        return Task.FromResult(new List<NameIdPair>
        {
            new() { Name = "Uzzu TV", Id = "uzzu-tv" }
        });
    }

    /// <summary>
    /// Returns guide data covering the requested window, fetching at most once
    /// per refresh. Jellyfin recomputes <c>DateTime.UtcNow</c> for every channel,
    /// so the fetched window is padded by the cache lifetime; otherwise every
    /// channel after the first would miss the cache and refetch.
    /// When a fetch fails (or returns an empty guide after a good one), the last
    /// good cache is reused if it still covers the request; otherwise the error is
    /// thrown so Jellyfin keeps its existing programs instead of deleting them.
    /// </summary>
    private async Task<EpgCache> GetEpgCacheAsync(DateTime startDateUtc, DateTime endDateUtc, CancellationToken cancellationToken)
    {
        var cache = _epgCache;
        var now = _utcNow();
        if (CacheCoversRequest(cache, startDateUtc, endDateUtc, now, requireFresh: true))
        {
            return cache!;
        }

        await _epgRefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cache = _epgCache;
            now = _utcNow();
            if (CacheCoversRequest(cache, startDateUtc, endDateUtc, now, requireFresh: true))
            {
                return cache!;
            }

            if (now < _emptyEpgBackoffUntilUtc)
            {
                if (cache is not null
                    && HasEpgPrograms(cache.Response)
                    && CacheCoversRequest(cache, startDateUtc, endDateUtc, now, requireFresh: false))
                {
                    return cache;
                }

                throw new InvalidOperationException("Uzzu.tv returned an empty EPG response; keeping Jellyfin's existing guide.");
            }

            var cacheHours = GetCacheHours();
            var fetchEndUtc = endDateUtc.AddHours(cacheHours);
            EpgResponse epgResponse;
            try
            {
                epgResponse = await _client.GetEpgAsync(startDateUtc, fetchEndUtc, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (CacheCoversRequest(cache, startDateUtc, endDateUtc, now, requireFresh: false))
                {
                    _logger.LogWarning(ex, "Unable to refresh uzzu.tv guide data; using cached programs");
                    return cache!;
                }

                _logger.LogError(ex, "Unable to fetch uzzu.tv guide data; keeping Jellyfin's existing guide");
                throw;
            }

            // An empty EPG response usually means an expired session or upstream
            // hiccup, not a real empty guide. Reuse the last good cache if it
            // still covers the request; otherwise throw so Jellyfin keeps its
            // existing programs and we never cache empty data.
            if (!HasEpgPrograms(epgResponse))
            {
                if (cache is not null
                    && HasEpgPrograms(cache.Response)
                    && CacheCoversRequest(cache, startDateUtc, endDateUtc, now, requireFresh: false))
                {
                    _logger.LogWarning("Uzzu.tv returned an empty EPG response; using cached programs");
                    return cache;
                }

                _emptyEpgBackoffUntilUtc = now.Add(EmptyEpgBackoff);
                _logger.LogError("Uzzu.tv returned an empty EPG response; keeping Jellyfin's existing guide and backing off for {BackoffMinutes} minutes", EmptyEpgBackoff.TotalMinutes);
                throw new InvalidOperationException("Uzzu.tv returned an empty EPG response; keeping Jellyfin's existing guide.");
            }

            _emptyEpgBackoffUntilUtc = DateTime.MinValue;

            List<GameDto> games;
            try
            {
                games = await _client.GetGamesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Unable to fetch uzzu.tv games; reusing previous game data");
                games = cache?.Games ?? new List<GameDto>();
            }

            cache = new EpgCache(epgResponse, games, startDateUtc, fetchEndUtc, _utcNow().AddHours(cacheHours));
            _epgCache = cache;
            return cache;
        }
        finally
        {
            _epgRefreshLock.Release();
        }
    }

    private static bool HasEpgPrograms(EpgResponse response)
    {
        return response.Data.Values.Any(programs => programs is { Count: > 0 });
    }

    internal static bool CacheCoversRequest(EpgCache? cache, DateTime startUtc, DateTime endUtc, DateTime nowUtc, bool requireFresh)
    {
        return cache is not null
            && (!requireFresh || nowUtc < cache.ExpiryUtc)
            && cache.StartUtc <= startUtc
            && cache.EndUtc >= endUtc;
    }

    /// <summary>
    /// The channel cache is fresh only while unexpired and not older than the
    /// tuner's last refresh. Jellyfin refreshes tuner channels with the cache
    /// disabled on every guide refresh; a listings cache older than that refresh
    /// could hold channel ids the tuner no longer uses, which drops their guide.
    /// </summary>
    private bool ChannelCacheIsFresh()
    {
        return IsChannelCacheFresh(
            _channelCache is not null,
            _channelCacheExpiry,
            _channelCacheBuiltUtc,
            _tunerHost?.LastRefreshUtc,
            DateTime.UtcNow);
    }

    internal static bool IsChannelCacheFresh(
        bool hasCache,
        DateTime expiryUtc,
        DateTime builtUtc,
        DateTime? tunerLastRefreshUtc,
        DateTime nowUtc)
    {
        return hasCache
            && nowUtc < expiryUtc
            && (tunerLastRefreshUtc is null || tunerLastRefreshUtc.Value <= builtUtc);
    }

    private static ProgramInfo CreateLiveSportsProgram(string channelId, DateTime startDateUtc, DateTime endDateUtc)
    {
        var info = new ProgramInfo
        {
            Id = $"uzzu-live-{channelId}-{startDateUtc:yyyyMMdd}",
            ChannelId = channelId,
            Name = "Live Sports",
            Overview = "Live sports programming from Uzzu TV.",
            StartDate = startDateUtc,
            EndDate = endDateUtc,
            IsSports = true,
            IsHD = true
        };
        info.Genres.Add("Sports");
        return info;
    }

    private static List<ProgramInfo> BuildGamePrograms(
        string channelId,
        string channelName,
        List<GameDto> games,
        DateTime startDateUtc,
        DateTime endDateUtc)
    {
        // Check if the channel name itself is a game matchup (e.g. "Team A @ Team B")
        var (homeTeam, awayTeam) = ParseGameFromChannelName(channelName);
        if (homeTeam is null || awayTeam is null)
        {
            return new List<ProgramInfo>();
        }

        // Try to find a matching game from the API for enrichment
        GameDto? matchedGame = null;
        foreach (var game in games)
        {
            if (game.Home?.Name is string gHome && game.Away?.Name is string gAway
                && NamesMatch(awayTeam, gAway) && NamesMatch(homeTeam, gHome))
            {
                matchedGame = game;
                break;
            }
        }

        // Use the API game time if available; otherwise default to covering the requested range
        DateTimeOffset start;
        DateTimeOffset end;
        string league;
        string overview;
        string programId;

        if (matchedGame is not null)
        {
            if (DateTimeOffset.TryParse(matchedGame.StartsAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var gameStart))
            {
                start = gameStart;
            }
            else
            {
                start = DateTimeOffset.UtcNow;
            }

            league = matchedGame.League ?? "Sports";
            end = start.UtcDateTime.AddHours(GetGameDurationHours(league));
            programId = $"uzzu-game-{matchedGame.Id}-{channelId}";

            var overviewParts = new List<string> { league };
            if (!string.IsNullOrWhiteSpace(matchedGame.Phase) && !string.Equals(matchedGame.Phase, "NS", StringComparison.OrdinalIgnoreCase))
            {
                overviewParts.Add(matchedGame.Phase);
            }
            if (matchedGame.Home?.Score is int homeScore && matchedGame.Away?.Score is int awayScore)
            {
                overviewParts.Add($"{awayTeam} {awayScore}, {homeTeam} {homeScore}");
            }
            if (!string.IsNullOrWhiteSpace(matchedGame.Venue))
            {
                overviewParts.Add(matchedGame.Venue);
            }

            var isLive = string.Equals(matchedGame.Status, "live", StringComparison.OrdinalIgnoreCase);
            overviewParts.Add(isLive ? "Live now" : "Scheduled");
            overview = string.Join(" • ", overviewParts);
        }
        else
        {
            // No matching game in the API — use the channel name as the program
            start = DateTimeOffset.UtcNow;
            end = start.UtcDateTime.AddHours(3);
            league = "Sports";
            programId = $"uzzu-game-name-{channelId}-{start.UtcDateTime:yyyyMMdd}";
            overview = $"{awayTeam} @ {homeTeam} • Live";
        }

        var info = new ProgramInfo
        {
            Id = programId,
            ChannelId = channelId,
            Name = UzzuTunerHost.CleanChannelName($"{awayTeam} @ {homeTeam}"),
            Overview = overview,
            StartDate = start.UtcDateTime,
            EndDate = end.UtcDateTime,
            ShowId = $"{league}: {UzzuTunerHost.CleanChannelName($"{awayTeam} @ {homeTeam}")}",
            IsSports = true,
            IsHD = true
        };
        info.Genres.Add("Sports");
        if (!string.IsNullOrWhiteSpace(league) && league != "Sports")
        {
            info.Genres.Add(league);
        }

        return new List<ProgramInfo> { info };
    }

    internal static (string? Home, string? Away) ParseGameFromChannelName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (null, null);
        }

        // Channel names like "Away Team @ Home Team-H" or "Away Team @ Home Team-A"
        // where -H = home feed, -A = away feed
        var atIndex = name.IndexOf(" @ ", StringComparison.OrdinalIgnoreCase);
        if (atIndex < 0)
        {
            return (null, null);
        }

        var away = name[..atIndex].Trim();
        var home = name[(atIndex + 3)..].Trim();

        // Strip trailing qualifiers: -H, -A, (HD), " - Live"
        home = home.Split(" - ", StringSplitOptions.TrimEntries)[0];
        var parenIndex = home.IndexOf('(');
        if (parenIndex > 0)
        {
            home = home[..parenIndex].Trim();
        }

        // Strip -H / -A feed suffix
        if (home.EndsWith("-H", StringComparison.OrdinalIgnoreCase) || home.EndsWith("-A", StringComparison.OrdinalIgnoreCase))
        {
            home = home[..^2].Trim();
        }

        if (string.IsNullOrWhiteSpace(home) || string.IsNullOrWhiteSpace(away))
        {
            return (null, null);
        }

        return (home, away);
    }

    private static bool NamesMatch(string name1, string name2)
    {
        var n1 = UzzuTunerHost.NormalizeName(name1);
        var n2 = UzzuTunerHost.NormalizeName(name2);
        return n1.Contains(n2, StringComparison.Ordinal) || n2.Contains(n1, StringComparison.Ordinal);
    }

    private static double GetGameDurationHours(string? league)
    {
        return league?.ToUpperInvariant() switch
        {
            "NFL" => 3.0,
            "NBA" => 2.5,
            "NHL" => 2.5,
            _ => 3.0
        };
    }

    private static ProgramInfo? MapToProgramInfo(ProgramDto program, string channelId)
    {
        if (!DateTimeOffset.TryParse(program.Start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
            || !DateTimeOffset.TryParse(program.End, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end)
            || end <= start)
        {
            return null;
        }

        var info = new ProgramInfo
        {
            Id = $"uzzu-{channelId}-{start.UtcDateTime.Ticks}",
            ChannelId = channelId,
            Name = program.Title ?? "Unknown program",
            Overview = program.Description,
            StartDate = start.UtcDateTime,
            EndDate = end.UtcDateTime,
            ShowId = program.Title,
            IsSports = string.Equals(program.Category, "Sports", StringComparison.OrdinalIgnoreCase),
            IsNews = string.Equals(program.Category, "News", StringComparison.OrdinalIgnoreCase),
            IsKids = string.Equals(program.Category, "Kids", StringComparison.OrdinalIgnoreCase),
            IsHD = true
        };
        if (!string.IsNullOrWhiteSpace(program.Category))
        {
            info.Genres.Add(program.Category);
        }

        return info;
    }

    private void LoadConfiguration()
    {
        lock (_configurationSync)
        {
            var config = _getConfiguration()
                ?? throw new InvalidOperationException("The Uzzu TV plugin has not been initialized.");
            var credentialsChanged = _client.Configure(config.Email, config.Password, config.BaseUrl);
            var cacheHours = GetCacheHours();
            if (credentialsChanged || _configuredCacheHours != cacheHours)
            {
                _channelCache = null;
                _channelCacheExpiry = DateTime.MinValue;
                _channelNameMap = null;
                _epgCache = null;
                _emptyEpgBackoffUntilUtc = DateTime.MinValue;
                _configuredCacheHours = cacheHours;
            }
        }
    }

    private int GetCacheHours()
    {
        return Math.Clamp(_getConfiguration()?.CacheHours ?? 6, 1, 24);
    }

    internal sealed class EpgCache
    {
        public EpgCache(EpgResponse response, List<GameDto> games, DateTime startUtc, DateTime endUtc, DateTime expiryUtc)
        {
            Response = response;
            Games = games;
            StartUtc = startUtc;
            EndUtc = endUtc;
            ExpiryUtc = expiryUtc;
        }

        public EpgResponse Response { get; }

        public List<GameDto> Games { get; }

        public DateTime StartUtc { get; }

        public DateTime EndUtc { get; }

        public DateTime ExpiryUtc { get; }
    }
}
