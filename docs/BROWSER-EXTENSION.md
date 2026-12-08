# Browser Extension — Install & Use

**Yes, PDM ships a browser extension.** It lives at
[`browser-extension/chromium/`](../browser-extension/chromium/) in the repo, and works with
**Chrome, Edge, Brave, and other Chromium-based browsers**. (A Firefox variant is planned;
the extension code is Manifest V3 and portable, only the registration path differs.)

The extension talks to a small helper (`pdm-native-host.exe`, installed alongside PDM) which
forwards each captured URL to the running app over a per-user local pipe. Nothing leaves your
machine; there is no cloud dependency for browser capture.

## What it gives you

- **Right-click "Download with PDM"** on any link, image, video, audio, or selection, plus a
  "Send this page to PDM" item on the page context menu.
- **A polished popup** (click the toolbar icon) with:
  - a live **connection indicator** — Connected, Starting (installed but not answering yet), or
    Not installed,
  - the auto-intercept **toggle**,
  - **"Send this page to PDM"**, and
  - **"Scan page for media & links"** — lists every downloadable file link and video/audio
    source on the page so you can send one or all of them (IDM-style).
- **Keyboard shortcut** (Alt+Shift+P by default) to send the current tab.
- A **Settings page** (popup → Settings) for interception, notifications, cancelling the
  browser's own download after handoff, and an "intercept every file type" override.
- **Optional interception** of every browser download so PDM handles it instead. When enabled,
  PDM cancels the browser's own download to avoid duplicates.
- Chrome notification confirming each capture landed.
- **Optional: downloads that need your sign-in.** Turn on *Use my browser sign-in for downloads*
  and PDM can also fetch files only a signed-in user can get (see below).

## Prerequisites

- PDM installed (the installer places `pdm-native-host.exe` next to `PDM.exe`).
- PDM open at least once, so its named-pipe listener is running. If PDM is closed when you
  trigger a capture, the native host will start it automatically.

### If the desktop app isn't installed yet

The extension is usable on its own from v1.3.0. When no native host is registered it detects that
*before* touching a download and leaves the browser's own transfer alone, so files still download
normally — you just don't get PDM's multi-connection engine yet. The extension then shows a setup
page, a persistent amber toolbar badge, and a setup card in the popup.

Nothing about this affects a machine that has PDM: the availability verdict is cached in memory and
re-probed at most once a minute, so the check adds no per-download cost.

## No stray "Save as" dialog

With Chrome's **Ask where to save each file before downloading** enabled, the save dialog used to
appear even when PDM had taken the download over. Fixed in v1.3.0 by moving interception into
`chrome.downloads.onDeterminingFilename`, which Chromium *waits on* — the download is cancelled and
the cancel acknowledged before the pipeline can reach its prompt step. `onCreated`, used previously,
is fire-and-forget, so a cold-starting service worker lost the race and the dialog was already open
(nothing can close an OS file picker after the fact).

One case still shows the dialog by design: turning **"Cancel the browser's own download after
handoff"** off means you asked the browser to keep downloading too, so it prompts as usual.

See [`browser-extension/README.md`](../browser-extension/README.md) for the pipeline ordering and the
constraints the barrier imposes.

## Downloads that need sign-in (optional)

Some files are only served to a signed-in user: private Google Drive, OneDrive and Dropbox files,
members-only download areas, company portals, self-hosted file hosts such as Nextcloud. Without your
sign-in PDM gets a login page instead of the file, so by default the extension lets the browser
download those (you'll see *"This file needs your browser's session…"*).

Turn on **Settings → Downloads that need sign-in → Use my browser sign-in for downloads** (the setup
page and the popup link to it). Chrome asks you to allow the `cookies` permission and access to the
sites you visit. From then on, each download handed to PDM also carries the cookies your browser
holds for that link (and the address it redirected to) and your browser's user-agent string. This
is the same information IDM's browser integration hands over; PDM doesn't use any cloud-provider
API.

How it is kept safe:

- **Only for the link being downloaded.** The extension asks the browser for the cookies of that
  URL only, and PDM gives each cookie only to the host and path it belongs to, re-checked on every
  redirect. A site's sign-in never travels to a CDN, S3 bucket or any other host a download
  redirects to.
- **Never from private windows**, never in the background, never sent anywhere but the PDM app on
  this PC.
- **Used only when needed.** PDM first tries your cookies with its own user-agent, then with the
  browser's user-agent (some sites tie a sign-in to it), and finally without any sign-in, exactly as
  before. A file that downloaded without the feature still does.
- **Kept encrypted, briefly.** While a download is unfinished its cookies are stored encrypted with
  Windows DPAPI for your Windows account (`%LOCALAPPDATA%\PerfectDownloadManager\secrets`) so it can
  resume after a restart. They are deleted when the download completes, is cancelled or is removed,
  and cookie values are never logged.

Sign-ins expire. If a paused download fails with *"Your browser sign-in for this site has probably
expired"*, open the download page in your browser (sign in again if asked), then right-click the
download in PDM → **Refresh from browser** and click the download link again. PDM picks up the
fresh sign-in and continues where it left off.

Turn it off at any time by unticking the option, or by removing the extension's site access on
`chrome://extensions`.

## Install — from the Chrome Web Store (one-click)

The extension is published:
**https://chromewebstore.google.com/detail/phbbcmofdbbojilmcpaghnafpamnocom**

PDM pre-authorises this store ID automatically on every launch (it writes the native-host
manifest + registry keys for Chrome/Edge/Brave), so there is nothing to paste or register:

1. Open PDM → toolbar → **More → Browser Setup** → **Install extension** (or just open the
   store link above).
2. In the browser, click **Add to Chrome / Edge / Brave** → **Add extension**.
3. Done. Right-click a link → **Download with PDM**, or turn on auto-interception in the popup.

No Developer mode, no folder dragging, no ID pasting. Same one-click experience IDM offers via
their store-hosted [IDM Integration Module](https://chromewebstore.google.com/detail/idm-integration-module/ngpampappnmepgilojfohadhhmbhlaek).

> Edge users: the Chrome Web Store link works in Edge; if prompted, click **Allow extensions
> from other stores**. The same extension ID is authorised for Edge already.

Remove it any time with the wizard's **Remove PDM from all browsers** button (note: PDM
re-authorises the store ID on its next launch, since the integration ships with the app).

Fees and listing timelines:
- **Chrome Web Store**: $5 one-time developer registration. Review usually 1–14 days per submission.
- **Microsoft Edge Add-ons**: free.
- **Firefox AMO**: free; add-ons are automatically signed on submission.

## Install — sideload for development

If you're building PDM yourself or don't want to use a public store version:

1. Open `chrome://extensions` (or edge/brave equivalents), enable **Developer mode**.
2. Click **Load unpacked**, pick `browser-extension/chromium/` from the repo.
3. Follow steps 3–5 of the wizard flow above.

## Install — PowerShell (advanced)

The wizard does this for you, but if you want to script it:

```powershell
./browser-extension/install-native-host.ps1 `
  -HostExe "$env:LOCALAPPDATA\Perfect Download Manager\pdm-native-host.exe" `
  -ExtensionIds "abcdefghijklmnopabcdefghijklmnop"
```

## Use

- **Right-click** any link → *Download with PDM*. PDM opens if it wasn't already and adds the
  download to your queue.
- Click the **PDM icon** in the toolbar, then **Send current tab URL to PDM** to grab the page
  you're on.
- To intercept every browser download automatically, tick **"Automatically send downloads to
  PDM"** in the popup. The extension cancels the browser's built-in download once PDM accepts.

## Uninstall

```powershell
./browser-extension/install-native-host.ps1 -HostExe x -Uninstall
```
Then remove the extension itself from the browser's extensions page.

## Firefox

The extension is designed to port cleanly: same code, small manifest tweak. The registration
path is `HKCU\Software\Mozilla\NativeMessagingHosts\com.pdm.host` and the manifest uses
`allowed_extensions` (the add-on ID) instead of `allowed_origins`. A Firefox variant will be
added when the AMO listing goes through.

## Public store distribution

**Live on the Chrome Web Store:**
https://chromewebstore.google.com/detail/phbbcmofdbbojilmcpaghnafpamnocom
(ID `phbbcmofdbbojilmcpaghnafpamnocom`). PDM auto-authorises this ID on startup, so store
installs need no manual registration.

Still open:
1. Microsoft Edge Add-ons listing (same package; a different ID — add it to
   `NativeHostRegistrar` alongside the Chrome ID when live).
2. Firefox AMO listing (needs the manifest tweak noted above).

## Troubleshooting

- **Nothing happens on right-click** → make sure the browser was restarted after registering the
  host, and that `pdm-native-host.exe` exists next to `PDM.exe`.
- **Popup says "PDM could not accept the download: pdm_unavailable"** → PDM couldn't be started.
  Launch it manually and try again; check `%LOCALAPPDATA%\PerfectDownloadManager\logs` for
  errors.
- **Popup says "Not installed" but PDM is installed** → browsers read the list of registered native
  messaging hosts at launch, so a freshly installed PDM isn't visible to an already-running browser.
  Restart the browser, then use **Re-check** on the setup page. The re-check bypasses the cached
  verdict.
- **Popup says "Starting…"** → the host is registered and answering is just slow, usually because PDM
  is cold-starting. Downloads are still handed to PDM in this state; the host waits up to ~30s for the
  app's pipe and the extension waits with it.
- **A download went to the browser instead of PDM** → either the file type is filtered (documents and
  images stay in the browser by default — see **Send documents & images to PDM**), or the handoff
  failed and the recovery net completed it in the browser so it wasn't lost. The toolbar badge shows
  amber in the second case.
- **The wrong browser gets the download** → intercept-toggle is only per browser. Toggle it off
  in browsers where you don't want auto-redirect.
- **"This file needs your browser's session…" and the file downloads in the browser** → PDM got a
  sign-in page instead of the file. Turn on *Use my browser sign-in for downloads* (the notification
  links straight to it). If it is already on, the site checks something PDM can't reproduce, such
  as a JavaScript challenge, so the browser keeps those downloads.
- **"Your browser sign-in for this site has probably expired"** → see *Downloads that need sign-in*
  above: refresh the download from the browser.
- **A private-window download goes to the browser even with sign-in on** → by design: cookies from
  private windows are never handed to PDM.
