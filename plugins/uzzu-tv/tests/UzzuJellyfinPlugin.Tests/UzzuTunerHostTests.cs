// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using Jellyfin.Plugin.UzzuTV;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace UzzuJellyfinPlugin.Tests;

public sealed class UzzuTunerHostTests
{
    [Fact]
    public void CreateMediaSourceForcesStreamsThroughTheServer()
    {
        // Clients must never fetch the upstream stream URL directly. Playback
        // has to be opened and served by the Jellyfin server (ffmpeg), so the
        // stream is proxied/remuxed through the server rather than handed out.
        var source = UzzuTunerHost.CreateMediaSource("uzzu_test", "https://example.invalid/live.m3u8");

        Assert.False(source.SupportsDirectPlay);
        Assert.True(source.SupportsDirectStream);
        Assert.True(source.RequiresOpening);
        Assert.True(source.RequiresClosing);
        Assert.True(source.IsRemote);
        Assert.True(source.IsInfiniteStream);
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        Assert.Equal("https://example.invalid/live.m3u8", source.Path);
        Assert.NotEmpty(source.RequiredHttpHeaders);
    }
}
