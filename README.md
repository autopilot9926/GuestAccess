<p align="center"><img src="logo.png" alt="GuestAccess" width="480"></p>

<h1 align="center">GuestAccess for Jellyfin</h1>

<p align="center">
Share one title with anyone through a link that expires.<br>
No account to create, nothing else on your server to see, everything cleaned up automatically.
</p>

<p align="center">
<img alt="Jellyfin 10.10 to 12.4+" src="https://img.shields.io/badge/Jellyfin-10.10%20to%2012.4%2B-00a4dc">
<img alt="License GPL-3.0" src="https://img.shields.io/badge/license-GPL--3.0-blue">
</p>

<p align="center"><a href="README.fr.md">Lire en français</a></p>

---

## Features

- **Share almost anything**: a movie, a series, a season, an episode, music, an audiobook, photos, a book, a collection, a playlist, a folder or a Live TV channel.
- **No account for the guest**: they open the link and land on the title, already signed in.
- **Single use or shared**: a link can work for one person, or for everyone you send it to, with an optional limit of simultaneous viewers.
- **Watch together**: guests can join a SyncPlay group with you and follow your playback.
- **One click from any title**: a share button sits next to play and favourite on every movie, series, season, episode or collection page.
- **Everything in the dashboard**: create, copy, extend and revoke links, see who is watching, and adjust every setting from Jellyfin's dashboard.
- **Confined on the server**: a guest can only reach what you shared, whatever app or tool they use.
- **Automatic cleanup**: when a link expires or is revoked, the temporary account, its devices and its access are removed.
- **Nothing to configure outside Jellyfin**: install it from the catalog; no file to edit, no command to run.
- **English and French**, following Jellyfin's language.

## Screenshots

| Dashboard | New link |
|---|---|
| ![Dashboard](docs/dashboard.png) | ![New link](docs/new-link.png) |

| From a title's menu | What the guest sees |
|---|---|
| ![Guest link dialog](docs/guest-link-dialog.png) | ![Guest view](docs/guest-view.png) |

## Installation

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and add a repository with this URL:

   ```
   https://raw.githubusercontent.com/autopilot9926/GuestAccess/main/manifest.json
   ```

2. Open **Catalog**, select **GuestAccess** and click **Install**.
3. Restart Jellyfin when asked (**Dashboard → Restart**).
4. Reload the web client once. **GuestAccess** now appears in the dashboard menu, and **Guest link** in the **⋯** menu of every title.

Works with **Jellyfin 10.10, 10.11 and 12.x** (tested with 10.10.7, 10.11.0, 10.11.11, 12.0 and 12.4): the catalog offers the build that suits your server by itself. Works with the official Docker image, the linuxserver.io image and regular installs, including behind a reverse proxy or with a base URL.

## Usage

### Create a link

- **From a title**: click the share button on its page, or open the **⋯** menu of a movie, series, album… and choose **Guest link**. Pick how long it stays valid, whether several people may use it, and optionally **Watch together**.
- **From the dashboard**: **Dashboard → GuestAccess → +**, search for a title, choose the duration and options, add an optional note (to remember who it is for) and click **Create link**.

The link is copied to your clipboard. Send it however you like.

### What the guest gets

The guest opens the link and lands directly on the title, signed in to a temporary account. Navigation, home and search are hidden, and the server only lets that account reach what you shared: a season without the rest of the series, a film with its other versions and trailers, a collection with its members. If the browser is already signed in to a real Jellyfin account, the guest is asked before being switched.

### Manage links

**Dashboard → GuestAccess** lists the active links with how many times they were opened and who is watching. Each link can be **copied** again, **extended** by a day or **revoked**. Finished links go to **History**.

## Settings

All settings are in **Dashboard → GuestAccess**, in collapsible sections.

| Setting | Default | Description |
|---|---|---|
| Allow creating links | On | When off, no new link can be created; links already sent keep working until they expire. |
| Single use by default | On | Starting value of "several people" when creating a link. |
| Allow watching together | On | Offers the SyncPlay option in the **Guest link** dialog. |
| Simultaneous viewers per shared link | 10 | 0 means unlimited. Can be changed per link. |
| Maximum validity | 720 h | Also caps extensions. |
| Public server address | empty | Set it if Jellyfin is behind a reverse proxy (e.g. `https://jellyfin.example.com`). |
| Transcoding / remuxing / bitrate | On / On / server | Playback rights given to guests. |
| Simplified interface for guests | On | Hides home, menu and search for guests (cosmetic; access is enforced on the server). |
| Who can share | Administrators | Optionally all users or selected users, with a limit of active links per user. A user can only share what they can watch. |
| Require sign-in to play media | On | See [Security](#security). |
| Check playback rights for all users | On | See [Security](#security). |
| Block other plugins for guests | On | Plugins can be allowed one by one (an intro skipper, for example). |
| Allow copying an active link again | On | When off, a link is only shown once, when it is created. |
| Invalid attempts before slowing down | 20 | Per address, over 10 minutes. |

**Revoke all links** (in the Security section) ends every link and removes every guest account at once. Uninstalling the plugin does this automatically.

## Security

- **Confinement on the server.** Each link gets a random tag placed on the shared items; the guest's temporary account can only access items carrying that tag. Other libraries, titles and search results never reach it, whichever client is used.
- **Guests stay in their lane.** Guests cannot reach other plugins, other users, other sessions, other SyncPlay groups or other Live TV channels, cannot create playlists or authorize other devices, and do not see the server's paths or configuration.
- **Media streams are protected.** Jellyfin serves audio, video and subtitle streams without checking who asks. GuestAccess requires a signed-in user on those routes and checks that the user may open the item. Some apps (Android TV, external players) open the stream without resending their token: it is accepted only from the same network address, for a title the server has just offered to a signed-in user who still has access to it. If a DLNA player that never signs in stops working, untick **Require sign-in to play media**.
- **Links are hard to guess and never logged.** Each link carries a 256-bit random token, stored on the server only as a keyed hash. The token sits after `#` in the URL, so browsers never send it to the server or to a reverse proxy. Repeated invalid attempts are slowed down.
- **Expiry is immediate.** An expired or revoked link stops working on the guest's very next request, and the temporary account is removed right away.
- **No changes to your installation.** The plugin never writes to Jellyfin's files; it only keeps its own data in Jellyfin's data folder.

Good to know:

- Behind a reverse proxy, add the proxy to **Dashboard → Networking → Known proxies** so that the real visitor addresses are used.
- Artwork (posters, backdrops) is public in Jellyfin by design and is not covered.
- Everyone using the same shared link uses the same temporary account, so they share watch progress.

## Credits

GuestAccess is based on [ShareLinks](https://github.com/Franciskid/jellyfin-plugin-sharelinks) by Franciskid and takes ideas from [GuestPass](https://github.com/SurfHost/jellyfin-plugin-guestpass) by SurfHost. Thanks to both projects.

## License

[GPL-3.0](LICENSE)
