// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using MediaBrowser.Controller;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UzzuTV;

/// <summary>
/// Registers the shared authenticated client, guide provider, and native playback tuner.
/// </summary>
public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    private const string DataClient = "UzzuTV";
    private const string LoginClient = "UzzuTV.Login";

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        var cookies = new CookieContainer();
        AddClient(serviceCollection, DataClient, cookies, allowRedirects: true);
        AddClient(serviceCollection, LoginClient, cookies, allowRedirects: false);

        serviceCollection.AddSingleton(provider =>
        {
            var factory = provider.GetRequiredService<IHttpClientFactory>();
            return new UzzuClient(
                factory.CreateClient(DataClient),
                factory.CreateClient(LoginClient),
                provider.GetRequiredService<ILogger<UzzuClient>>());
        });

        serviceCollection.AddSingleton<IListingsProvider, UzzuListingsProvider>();

        // Register the concrete tuner host so the warm-up hosted service can
        // depend on it; the ITunerHost registration forwards to the same
        // singleton instance.
        serviceCollection.AddSingleton<UzzuTunerHost>();
        serviceCollection.AddSingleton<ITunerHost>(provider => provider.GetRequiredService<UzzuTunerHost>());
        serviceCollection.AddHostedService<UzzuWarmUpService>();
    }

    private static void AddClient(IServiceCollection services, string name, CookieContainer cookies, bool allowRedirects)
    {
        services.AddHttpClient(name, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-UzzuTV-Plugin/1.0");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                CookieContainer = cookies,
                UseCookies = true,
                AllowAutoRedirect = allowRedirects,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
            })
            // The singleton uses these clients for its lifetime. Do not log personal playlist URLs.
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();
    }
}
