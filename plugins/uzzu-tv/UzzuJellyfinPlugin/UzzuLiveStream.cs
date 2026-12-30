// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.UzzuTV;

/// <summary>
/// Represents an HLS live stream whose media source is consumed by Jellyfin's normal playback pipeline.
/// </summary>
internal sealed class UzzuLiveStream : ILiveStream
{
    private readonly CancellationTokenSource _closeTokenSource = new();
    private bool _disposed;

    public UzzuLiveStream(MediaSourceInfo mediaSource, string tunerHostId)
    {
        MediaSource = mediaSource;
        TunerHostId = tunerHostId;
        UniqueId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        MediaSource.LiveStreamId = UniqueId;
        ConsumerCount = 1;
    }

    public int ConsumerCount { get; set; }

    public string? OriginalStreamId { get; set; }

    public string TunerHostId { get; }

    public bool EnableStreamSharing => false;

    public MediaSourceInfo MediaSource { get; set; }

    public string UniqueId { get; }

    public Task Open(CancellationToken openCancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.CompletedTask;
    }

    public async Task Close()
    {
        if (!_disposed)
        {
            await _closeTokenSource.CancelAsync().ConfigureAwait(false);
        }
    }

    public Stream GetStream()
    {
        throw new NotSupportedException("Uzzu TV HLS sources are consumed through MediaSourceInfo.Path.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _closeTokenSource.Cancel();
        _closeTokenSource.Dispose();
    }
}
