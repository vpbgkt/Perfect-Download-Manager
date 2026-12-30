# Perfect Download Manager — User Guide

## Install

Double-click `PDM-1.0.0.0.msi` (or the version you downloaded). The installer walks you through
six standard screens:

1. **Welcome** — introduction.
2. **License agreement** — you must accept the End-User License Agreement to continue.
3. **Installation folder** — defaults to `%LOCALAPPDATA%\Perfect Download Manager`; you can pick
   any folder you have write access to. No admin rights required.
4. **Feature selection** — Start Menu shortcut is always installed; **Desktop shortcut** is on by
   default and can be turned off.
5. **Ready to install → Progress** — click "Install" and wait for the copy step.
6. **Finish** — the "Launch Perfect Download Manager" checkbox is **already checked**; clicking
   "Finish" closes the installer and opens PDM.

Silent install (for scripting): `msiexec /i PDM-1.0.0.0.msi /qn`.

To uninstall: use **Settings → Apps** in Windows, or run `msiexec /x PDM-1.0.0.0.msi /qn`.

## First launch — PDM Community

- PDM opens as **PDM Community**: every feature, up to **8 connections per download**, no trial,
  no time limit, no key and no sign-up.
- The badge at the bottom of the sidebar says **Community**. Click it to join the PDM channel on
  WhatsApp (news, releases and tips); it is also under **⋯ → PDM channel on WhatsApp**.
- **Premium** is optional: it supports PDM's development, adds priority support, and shows the
  **Premium** badge with your name. See [License activation](#license-activation).
- On the very first launch a short **welcome** offers to set up the browser extension (the one thing
  new users miss). Until the extension is connected, a **"Connect your browser"** card sits in the
  sidebar; it opens the setup wizard and disappears for good once the extension sends its first
  download. You can also reach it any time from **⋯ → Browser setup**.

## Downloading

- **Add a single URL**: click **Add Download**, paste the URL, hit Enter.
- **Add many URLs at once**: click the arrow next to **Add Download**, then **Bulk add**, and paste one URL per line.
- **From your browser**: install the browser extension
  via **toolbar → Browser Setup** (guided wizard — see [BROWSER-EXTENSION.md](BROWSER-EXTENSION.md)).
  After the extension is installed you can right-click → *Download with PDM* on any link.
- Downloads split into multiple parallel connections automatically, resume after interruptions,
  and land in category-specific folders under `%USERPROFILE%\Downloads\PDM\` by default.

- **From your phone**: the arrow next to **Add Download**, then **Send links from phone** (see [PHONE-LINKS.md](PHONE-LINKS.md)).
- **From an AI app** such as Claude or Cursor: **AI apps** at the top of the window (see [AI-APPS.md](AI-APPS.md)).

To save somewhere else, choose **Change** next to the folder when you add a download.

Right-click a download for: Open, Show in folder, Copy link, Pause, Resume, Remove / Delete. **Copy link** at the top of the
window copies the links of all ticked downloads.

## Filtering and search

- The left sidebar filters by category (**All Downloads**, General, Documents, Compressed, Music,
  Video, Programs). "All Downloads" is selected by default.
- Type in the search box to filter by name or URL across whichever category is active.

## Settings

Toolbar → **Settings**. Sections:

- **General**: default download folder, auto-start added downloads, show notifications.
- **Downloads**: max simultaneous downloads (1–32), connections per download (1–8 in Community,
  default 8), global
  speed cap in KB/s (0 = unlimited), overwrite policy (Rename / Overwrite / Skip),
  post-download command (e.g. run an antivirus scanner on completed files).
- **Network**: custom User-Agent, HTTP/HTTPS proxy.
- **Schedule**: quiet-hours window during which downloads may run
  (e.g. 22:00–07:00). Wrap-around windows work.
- **Appearance**: light / dark / system theme (Windows 11 Fluent Mica).

## License activation

When you buy Premium you receive a key like `PDM-XXXX-XXXX-XXXX-XXXX`.

1. Open **⋯ → License** in the toolbar.
2. Paste the key and click **Activate**.
3. On success the sidebar badge switches to **Premium** with your name.

Machine binding: each key allows a fixed number of machines (typically **one** for a personal
license). Activation is bound to a hardware fingerprint. Moving to a new PC requires
**Deactivate** on the old machine first.

Offline behavior: once activated, PDM re-validates online in the background every so often. If
your machine is offline, Premium stays active for up to the token expiry (typically 14 days) plus a
7-day grace period. After that, or when a Premium license ends, PDM simply continues as Community
(nothing locks) and shows why; reconnect or renew to get Premium back.

## Auto-update

PDM checks for updates in two places:

- **Silently on startup** — 30 seconds after launch, PDM checks the update server in the
  background. If a newer version is available, an "Update Available" dialog appears once with
  release notes and a **Download and Install** button. Click **Later** to defer.
- **On demand** via toolbar → **Check for Updates**.

The flow is one click: PDM downloads the signed package in the background, verifies its
SHA-256 hash matches the cryptographically-signed manifest, then relaunches to apply the update
via the small helper `pdm-update.exe`. If anything fails during the swap, the previous version
is restored automatically.

Updates are ECDSA-signed with a private key held only in AWS — a compromised host cannot force
malicious updates.

## Where PDM keeps things

- Settings, license, and logs: `%LOCALAPPDATA%\PerfectDownloadManager\`
    - `settings.json`
    - `license.dat` (encrypted with Windows DPAPI)
    - `pdm.db` (SQLite history)
    - `state\` (per-download resumable state)
    - `logs\pdm-YYYY-MM-DD.log`
- Downloaded files: `%USERPROFILE%\Downloads\PDM\<Category>\`

## System tray

PDM keeps a tray icon so you can open it or add a download without hunting for the window. Right-click for the menu; left-click restores the window.

## Uninstall / privacy

Uninstalling with `msiexec /x` or Settings → Apps removes the program files and shortcuts. Your
settings, download history, license, and downloaded files are **kept** so a reinstall picks up
where you left off. To wipe everything, delete `%LOCALAPPDATA%\PerfectDownloadManager\` after
uninstalling.
