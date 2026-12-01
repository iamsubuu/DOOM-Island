# Privacy Policy for DOOM Island

**Effective Date:** December 1, 2026  
**Application:** DOOM Island (`ArcSubash.DOOMIsland-DynamicIsland`)  
**Publisher:** ArcSubash  
**Source Repository:** https://github.com/iamsubuu/DOOM-Island  
**Contact:** lynchkiller0337@gmail.com  

## 1. Overview
DOOM Island is a local-first Windows desktop utility (with an optional browser extension). We respect your privacy: **we do not collect, store on external servers, sell, or share personal data, telemetry, analytics, or advertising identifiers.** All user settings, clipboard history, cached assets, and diagnostics stay on your local Windows device.

## 2. Information Processed Locally on Your Device
To provide overlay widgets and controls, DOOM Island reads the following information locally inside your Windows user session and stores only user-configured persistence/caches in `%LocalAppData%\DOOMIsland` (including `doom_island.db`):

- **Media Playback Metadata & Controls**: Reads currently playing track metadata (title, artist, album, playback position, and thumbnail) locally from Windows System Media Transport Controls (SMTC) and, if you install the optional DOOM Island MV3 Browser Extension, locally from your browser via Named Pipes (`com.doomisland.host`) or a loopback-only WebSocket (`127.0.0.1:47392`).
- **Windows Notifications (`userNotificationListener`)**: When enabled, reads Windows Action Center / system notifications locally to display alerts inside the island overlay. Notifications are never transmitted off your device.
- **Clipboard History**: When clipboard monitoring is enabled, captures copied text, links, and images into your local SQLite database for quick recall. Built-in filters exclude sensitive token patterns and user-defined excluded apps, monitoring can pause during private/incognito browsing, and all history can be cleared at any time in **Settings → Storage**.
- **System Telemetry & Local Activity**: Reads local CPU, RAM, battery, network, brightness, and audio volume/device status, as well as optional local Screenshots/Downloads folder activity, strictly for on-screen display.
- **Preferences & Diagnostics**: Saves your appearance, layout, and shortcut settings locally. Optional diagnostic logs are saved only to your local `AppData` folder and are never automatically uploaded.

## 3. Optional Outbound Network Requests
DOOM Island makes **no** outbound analytics or tracking connections. Outbound HTTPS requests occur **only** for optional media enrichment features (and can be completely disabled by enabling **Local-Only Mode** under **Settings → Privacy**):

- **Synchronized Lyrics (`https://lrclib.net/api`)**: Sends only the active track's title, artist, album, and duration (or text you manually type into LRCLIB Search) to retrieve synchronized/plain lyrics.
- **High-Resolution Album Artwork (`https://itunes.apple.com` and media artwork CDN URLs)**: When artwork sync is enabled, sends track title and artist queries or downloads cover art thumbnails locally to display high-resolution artwork and extract theme colors.

These third-party endpoints are subject to their respective privacy policies.

## 4. Optional Browser Extension Permissions
If you install the optional **DOOM Island MV3 Browser Extension** (Chrome / Microsoft Edge / Opera), it requests `tabs`, `scripting`, `nativeMessaging`, `storage`, and `http://*/*` / `https://*/*` access solely to:
- Detect HTML5 `<audio>` / `<video>` and `navigator.mediaSession` playback states in your open browser tabs.
- Forward play/pause/skip/seek/focus commands between your browser tabs and the local DOOM Island desktop app on your own PC (`127.0.0.1` / Native Messaging).
- Save your local extension enable/disable toggle in `chrome.storage.local`.

The extension does not track browsing history or send page contents to any external server.

## 5. Data Retention & Deletion
All persisted data remains under your control on your local drive (`%LocalAppData%\DOOMIsland`). You can delete cached lyrics, clipboard images, and preferences at any time from **Settings → Storage**, or remove everything by uninstalling DOOM Island and deleting that local folder.

## 6. Children's Privacy
DOOM Island does not knowingly collect personal information from anyone, including children under 13.

## 7. Changes & Contact
If this policy is updated for future releases, the revised version will be posted in the repository at https://github.com/iamsubuu/DOOM-Island.  
For privacy questions or support requests, contact **ArcSubash** at **lynchkiller0337@gmail.com**.
