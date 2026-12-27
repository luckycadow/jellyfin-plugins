// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.UzzuTV;

/// <summary>
/// Starts a background channel-cache refresh after the server starts so the
/// first tune-in is served from warm caches.
/// </summary>
internal sealed class UzzuWarmUpService : IHostedService
{
    private readonly UzzuTunerHost _tunerHost;

    /// <summary>
    /// Initializes a new instance of the <see cref="UzzuWarmUpService"/> class.
    /// </summary>
    public UzzuWarmUpService(UzzuTunerHost tunerHost)
    {
        _tunerHost = tunerHost;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => _tunerHost.WarmUpAsync(cancellationToken);

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
