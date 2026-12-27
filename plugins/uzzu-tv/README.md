# Uzzu TV for Jellyfin

**Uzzu-TV is an independent open-source plugin. It is not affiliated with or endorsed by uzzu.tv. You need your own uzzu.tv account and subscription.**

A Jellyfin **Live TV tuner and guide provider** for uzzu.tv. One account login supplies channel listings, EPG metadata, HLS playback, and recording through Jellyfin's normal Live TV pipeline.

You do **not** need to copy a personal M3U playlist into Jellyfin. After authenticating, the plugin discovers the account playlist automatically, keeps its URLs in memory, and refreshes stream URLs when playback starts.

## What it provides

- A native **Uzzu TV** tuner host for playback
- A native **Uzzu TV** guide provider for channel metadata and EPG
- Automatic guide mapping for standard channels with matching names
- Additional event-specific feeds as playable channels without EPG
- A shared authenticated session for guide and playback
- An optional simultaneous-stream limit
- Jellyfin Live TV recording support through the HLS media-source pipeline

## Requirements

- Jellyfin Server **12.0.0** or a compatible 12.x release
- An active uzzu.tv subscription with IPTV access
- FFmpeg available to Jellyfin for HLS playback, remuxing, or transcoding
- .NET **10 SDK** only if building from source (not required on the Jellyfin server)

## Install via Jellyfin Plugin Repository (recommended)

1. In Jellyfin, go to **Dashboard → Plugins → Repositories** and click **+**.
2. Add the repository URL:
   ```text
   https://raw.githubusercontent.com/luckycadow/jellyfin-plugins/main/manifest.json
   ```
3. Open **Dashboard → Plugins → Catalog**, select **Uzzu-TV** under **Live TV**, and click **Install**.
4. Restart Jellyfin.

If you used a pre-public build with a different plugin ID, remove that old plugin and its configuration before installing, then configure Uzzu-TV and Live TV again.

## Manual installation

1. Download the versioned `uzzu-tv_<version>.zip` from GitHub Releases (or build locally with `./scripts/package-plugin.sh plugins/uzzu-tv`).
2. Stop Jellyfin and extract the archive into a `Uzzu-TV` plugin directory:

   | Deployment | Destination |
   | --- | --- |
   | Docker | `/config/plugins/Uzzu-TV/` |
   | Debian/Ubuntu | `/var/lib/jellyfin/plugins/Uzzu-TV/` |
   | Windows | `%ProgramData%\Jellyfin\Server\plugins\Uzzu-TV\` |

3. Start Jellyfin and confirm **Uzzu-TV** appears under **Dashboard → Plugins**.

## Configuration

1. Open the **Uzzu-TV** plugin configuration page as a Jellyfin administrator.
2. Enter your uzzu.tv email and password, leave the default HTTPS base URL (`https://uzzu.tv/beta/`), and click **Save**. The Base URL should stay at the uzzu.tv default; only HTTPS URLs on `uzzu.tv` or its subdomains are accepted. The plugin registers the tuner and guide provider automatically; do not add them separately.
3. Check **Dashboard → Live TV** for one Uzzu TV tuner and one Uzzu TV guide provider, then run **Refresh Guide** in **Dashboard → Scheduled Tasks**.
4. Open **Live TV → Guide** and play a standard channel with current listings.

Both Live TV entries use the credentials saved in the plugin configuration. Guide-backed channels map automatically through their uzzu.tv guide IDs; event feeds without EPG remain playable.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Login or provider validation fails | Check the server log for the failing stage and status: `login page`, `login submission`, `session validation`, `playlist discovery`, or `playlist download`. Confirm credentials and subscription status. CAPTCHA can prevent unattended login. |
| Settings saved but Live TV setup is incomplete | Resolve the failure shown on the settings page, then retry **Save**. It reuses any registered Uzzu entries. |
| Tuner returns no channels | Verify the subscription includes IPTV access and the account billing portal provides a personal playlist. |
| Channels have no programs | Run **Refresh Guide**. Event-specific feeds intentionally have no EPG; standard channels should map automatically. |
| Playback fails | Check FFmpeg availability and Jellyfin transcoding logs. HLS direct play is disabled so Jellyfin can resolve manifests correctly. |
| Stream limit is reached | Increase the configured limit only if your uzzu.tv subscription permits additional concurrent streams. Zero disables the plugin-side limit. |
| Settings changed but old channels remain | Refresh both the tuner and guide or restart Jellyfin. Cached entries expire after the configured interval. |

## Security

Your uzzu.tv credentials are stored in Jellyfin's plugin configuration XML on the server, in plain text — this is inherent to the Jellyfin plugin model. Protect your Jellyfin `config/` directory accordingly. The plugin never logs or persists your password, personal playlist URL, stream URLs, or session cookies.

## Build and test from source

From the repository root:

```bash
dotnet test JellyfinPlugins.sln --configuration Release --nologo
node --test plugins/uzzu-tv/tests/config.test.mjs
./scripts/package-plugin.sh plugins/uzzu-tv
```

## License

Licensed under the [GNU General Public License v3.0 or later](../../LICENSE) (`GPL-3.0-or-later`).
