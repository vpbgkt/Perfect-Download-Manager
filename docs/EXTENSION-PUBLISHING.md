# Publishing the PDM extension to the Chrome Web Store

Everything you need to submit the extension: how to package it, what to paste into each field
on the developer console, permission justifications, privacy disclosures, and the post-approval
steps to wire the store-assigned extension ID into the PDM installer.

The same package works on Microsoft Edge Add-ons; see the [Edge section](#microsoft-edge-add-ons)
at the bottom.

## 1. Package the extension

Run the pack script from the repo root:

```powershell
./build/pack-extension.ps1
```

This produces `dist/pdm-extension-<version>.zip` (the version is read from `manifest.json`, so it
tracks whatever you bumped it to). It sanity-checks that all icons and required files are present,
and packs them at the root of the archive (Chrome Web Store rejects zips that contain a top-level
folder).

> The icons are the official PDM app logo (`src/PDM.App.Avalonia/Assets/pdm.ico`) as
> 16/32/48/128 px PNGs, so the extension matches the desktop app.

## 2. Upload

1. Open [chrome.google.com/webstore/devconsole](https://chrome.google.com/webstore/devconsole).
   (Requires a one-time $5 developer registration fee, which you already paid.)
2. Click **New item**.
3. Drop the zip from `dist/` onto the upload area.
4. When it finishes, you land on the store listing form. All the tabs on the left
   (Store listing, Privacy practices, Distribution) must be green before you can submit.

## 3. Store listing — copy/paste text

### Extension name
```
Perfect Download Manager Integration
```

### Summary (max 132 characters)
```
Send downloads and links to Perfect Download Manager for faster, resumable, multi-connection downloads.
```

### Description (paste in the Description field)

> Keep this in sync with actual behaviour. Auto-interception has been **on by default** since 1.2.x,
> and since 1.3.0 the extension no longer breaks downloads when the desktop app is absent. A listing
> that contradicts the shipped defaults is both a review risk and a support burden.

```
Perfect Download Manager Integration hands off downloads from Chrome to Perfect Download Manager (PDM), a free Windows download manager that splits every file into multiple parallel connections, resumes interrupted downloads reliably, and organises everything by type.

What this extension does
- Automatically hands your browser's downloads to PDM. This is on by default and you can turn it off at any time from the popup or the Settings page.
- Adds a "Download with PDM" right-click menu on every link, image, video and audio element.
- Popup toolbar button with a one-click "Send this page to PDM", a live connection indicator, and a "Scan page for media & links" tool that lists every downloadable file and video on the current page so you can send one or all of them to PDM.
- A keyboard shortcut (Alt+Shift+P by default) to send the current tab to PDM.
- Smart filtering: small files that gain nothing from a download manager (PDFs, Office documents, images) stay in the browser by default. One toggle sends everything to PDM instead.
- Sends the download URL, referrer, and suggested filename to the PDM desktop app over a secure local channel (Chrome Native Messaging + a per-user Windows named pipe). Nothing is sent to any remote server by the extension.
- Optional: downloads that need your sign-in. Turn on "Use my browser sign-in for downloads" in Settings and PDM can also download files that only a signed-in user can get, such as private cloud-drive files, members areas and company file portals. The cookies for that one link go only to the PDM app on your PC. Off until you turn it on; never used for private windows.

Works before you install the desktop app
- The download engine is the free PDM app for Windows. If it isn't installed yet, this extension does not break your downloads: it detects that the app is missing and leaves the download to your browser, untouched. You'll see a setup page explaining how to install PDM whenever you want the faster engine.
- No download is ever lost. If a handoff to PDM fails for any reason, the browser completes the download instead.

Privacy
- The extension never uploads your browsing history, download list, or any personal data to a remote server. Every download URL you send stays on your machine, going only to the local PDM app.
- Your settings are stored locally with chrome.storage.local. No telemetry, no analytics.
- Cookies are read only if you turn on sign-in downloads, only for the link being downloaded, and only sent to the PDM app on the same computer.

Get the desktop app
- https://perfectdownloadmanager.com/#download

Bugs and feedback
- support@perfectdownloadmanager.com
```

### Category
- Primary: **Productivity**

### Language
- Default: **English**

### Store icon
Upload `browser-extension/chromium/icons/icon128.png`.

### Screenshots (at least one; recommend four)

> **Stale as of 1.3.0.** The popup gained a three-state status pill (Connected / Starting / Not
> installed) and a setup card, and the status wording changed. Existing screenshots showing the old
> two-state indicator need re-capturing before this update ships.

Chrome Web Store accepts **1280×800** or **640×400** PNG/JPEG. Use 1280×800 for the crispest
result. The redesigned popup and Settings page are built to look clean in these captures.

Suggested captures:
1. The **popup** open on a real page, showing the green "Connected to Perfect Download Manager"
   status, the toggle, and the two action buttons.
2. The popup's **"Scan page for media & links"** list populated with a few files/videos.
3. The right-click **"Download with PDM"** menu on a link or video.
4. The PDM desktop app receiving the download (New Download prompt) or a completed
   multi-connection download in the main window.

How to capture the popup at a clean, fixed size:
- Load the extension (Load unpacked → `browser-extension/chromium`), open a content-rich page,
  click the PDM toolbar icon, then press **Win+Shift+S** and drag a box around the popup.
- Paste into any editor and place it on a **1280×800** canvas (a subtle brand-colour or neutral
  background reads well). Save as PNG.
- Tip: for a consistent look, take all popup shots on the same page with the same window theme
  (light or dark — the popup auto-adapts to the OS theme).

### Promotional images (optional but improve visibility)
- Small tile: **440×280**
- Large tile: **920×680**
- Marquee: **1400×560**

### Homepage URL

Must match `homepage_url` in `manifest.json`, which points at the product site:
```
https://perfectdownloadmanager.com/
```

### Support URL
```
https://perfectdownloadmanager.com/support
```

## 4. Privacy practices — copy/paste

This section is where extensions live or die in review. We do not collect any user data
ourselves. The one disclosure that needs care is the optional sign-in feature (1.4.0): it reads
cookies, which the store counts as authentication information, so it is declared below even though
the cookies only ever go to the local desktop app.

> Since 1.4.0 `cookies` and site access are **optional** permissions (`optional_permissions` /
> `optional_host_permissions`), requested from the Settings or setup page only when the user turns
> the feature on. Do not move them to the required lists: a new required site-access permission
> disables the extension for every existing user until they re-approve it, and draws the broad
> "read and change all your data" warning at install.

### Single purpose
```
Send download URLs from the browser to the Perfect Download Manager desktop app so users can download files faster with multi-connection downloading, pause/resume support, and better organisation than the browser provides on its own.
```

### Permission justifications

**downloads**
```
This is the extension's core function. When the browser starts a download, the extension cancels it and forwards the URL to the Perfect Download Manager desktop app so the file is downloaded with multiple parallel connections instead. The user can turn this off with a toggle in the popup or the Settings page. The permission is also used to complete a download in the browser as a fallback when the desktop app is not installed or a handoff fails, so that no download is ever lost.
```

**cookies** (optional, requested only when the user turns on "Use my browser sign-in for downloads")
```
Optional, off by default. When the user turns on "Use my browser sign-in for downloads" in the extension's settings, the extension reads the cookies the browser holds for the one link being downloaded (and the address it redirected to) and passes them, with that link, to the Perfect Download Manager desktop app on the same computer, so the app can download files that are only served to a signed-in user (for example private cloud-drive files or a members-only download area). Cookies are never read for any other site, never from incognito windows, never in the background, and never sent to the developer or any third party.
```

**Host permissions: `http://*/*` and `https://*/*`** (optional, requested together with cookies)
```
Optional, off by default, requested only together with the cookies permission when the user turns on "Use my browser sign-in for downloads". chrome.cookies only returns a site's cookies when the extension has access to that site, and a download can come from any site the user signs in to, so the permission covers http and https sites. It is used for nothing else: no content scripts, no page access, no request interception.
```

**nativeMessaging**
```
The extension communicates with the Perfect Download Manager desktop app installed on the same machine via Chrome Native Messaging (host name com.pdm.host). The native host relays the download URL to PDM over a per-user local named pipe. No data leaves the user's machine through this channel.
```

**contextMenus**
```
Adds a "Download with PDM" right-click menu on links, images, audio and video elements so users can send a specific resource to PDM.
```

**notifications**
```
Shows a brief confirmation toast when a download is successfully forwarded to PDM, and warns the user if PDM is not running or reachable.
```

**storage**
```
Stores the user's own settings locally with chrome.storage.local: the auto-intercept toggle, the file-type filters, the notification and fallback preferences, the chosen theme, and whether the setup page has already been shown. No remote storage or synchronisation is used.
```

**activeTab**
```
When the user clicks the extension icon, the popup reads the active tab's URL so it can offer a one-click "Send current tab to PDM" button. activeTab grants temporary access to the tab only in response to the user's click; the extension never reads tab URLs in the background.
```

**scripting**
```
Used only for the popup's "Scan page for media & links" button. When the user clicks it, the extension runs a small script in the active tab (granted temporarily by activeTab) to collect the URLs of downloadable file links and video/audio sources on that page, then lists them so the user can choose which to send to PDM. It never injects scripts automatically or in the background; injection only happens in direct response to the user's click.
```

### Data usage disclosures
- Personally identifiable information — **No**
- Health information — **No**
- Financial and payment information — **No**
- Authentication information — **Yes** (only with the optional sign-in feature turned on: the
  cookies for the link being downloaded, passed to the PDM desktop app on the same computer so it can
  fetch that file; never sent to the developer or any third party, never sold, not used for anything
  else)
- Personal communications — **No**
- Location — **No**
- Web history — **No** (the extension does forward individual download URLs to a local app on the user's request, but it never records or transmits browsing history)
- User activity — **No**
- Website content — **No**

### Certifications (check all three)
- I do not sell or transfer user data to third parties, outside of the approved use cases.
- I do not use or transfer user data for purposes that are unrelated to my item's single purpose.
- I do not use or transfer user data to determine creditworthiness or for lending purposes.

### Privacy policy URL

Use the site's published policy, which is also what the extension's own footers link to:
```
https://perfectdownloadmanager.com/privacy
```

`PRIVACY.md` at the repo root carries the same text. Keep the two in sync; the reproduction below
is the canonical wording:

```markdown
# Perfect Download Manager Extension — Privacy Policy

Effective date: 2026-12-07

The Perfect Download Manager Integration extension does not collect, store, transmit, or
share any personal data with the developer or any third party.

## What the extension does with data on your device

- **Download URLs, referrers, and suggested filenames** are sent from the extension to a
  local Perfect Download Manager desktop app running on the same computer. This
  communication happens over Chrome Native Messaging and a per-user Windows named pipe. It
  never leaves your machine.
- **Your settings** — the interception toggle, file-type filters, notification and fallback
  preferences, the chosen theme, and whether the setup page has been shown — are stored
  locally with `chrome.storage.local`. They are not synced or transmitted anywhere.
- **The active tab URL** is read only when you click the extension's popup button "Send
  current tab URL to PDM". This uses Chrome's `activeTab` permission, which grants access
  only in response to your click.
- **Your sign-in for a download — optional, and off until you turn it on.** If you turn on
  "Use my browser sign-in for downloads" in the extension's settings (Chrome then asks you to
  allow the `cookies` permission and access to the sites you visit), each time a download is
  handed to PDM the extension also reads the cookies your browser holds for that download's
  link (and for the address it redirected to), plus your browser's user-agent string, and
  sends them with the link to the desktop app on the same computer. This is what lets PDM
  download files that only a signed-in user can get. Cookies are read only for the link being
  downloaded, never for other sites, never from private (incognito) windows, and never in the
  background. Turning the option off, or removing the extension's site access in your
  browser, stops it immediately.

## What the extension does NOT do

- No collection of browsing history, form data, or account information. Cookies are only
  ever read as described above, and only when you have turned that option on.
- No analytics, telemetry, crash reporting, or third-party tracking.
- No selling or sharing of data with anyone.
- No requests to our servers or to any third party. The extension talks only to the local
  desktop app.

## Network requests the extension can make

For completeness, the extension does cause two kinds of ordinary browser navigation. Neither
sends us any data:

- **Falling back to your browser's downloader.** If the desktop app is not installed, or a
  handoff to it fails, the extension asks your browser to download the file from the same
  origin server you requested. This is the identical request your browser would have made
  without the extension.
- **Opening our website.** The setup page links to
  [perfectdownloadmanager.com](https://perfectdownloadmanager.com/) so you can install the
  desktop app. That is a normal page visit that happens only when you click.

## The Perfect Download Manager desktop app

The desktop app itself contacts remote servers only for two purposes, both of which are
essential to the app's function:

1. **Downloading files** — fetching the file bytes from the origin server you requested. When
   a download carries your browser sign-in, PDM sends each cookie only to the site it belongs
   to, as your browser would. While the download is unfinished the cookies are kept encrypted
   with Windows DPAPI, readable only by your Windows account, so the download can resume; they
   are deleted when the download completes, is cancelled or is removed. Cookie values are never
   written to PDM's logs.
2. **License activation and auto-update checks** — contacting our AWS backend to validate
   your license key and check for new PDM releases. These requests include only your
   license key (if any) and a hardware fingerprint derived from your machine. They do not
   include any browsing history.

## Questions

Open an issue at [github.com/vpbgkt/Perfect-Download-Manager/issues](https://github.com/vpbgkt/Perfect-Download-Manager/issues).
```

## 5. Distribution

- **Visibility**: Public (recommended) or Unlisted while you test.
- **Regions**: All regions.
- **Pricing**: Free.

## 6. Submit for review

Click **Submit for review**. Turnaround is usually 1–3 business days for a new extension
that requests `nativeMessaging`. Extensions with only `activeTab`-scoped permissions tend to
clear review faster than those with broad host permissions, which is why we dropped
`http://*/*` and `https://*/*` in this manifest.

## 7. Post-approval — wiring the store ID into PDM (DONE)

The extension is published. Its permanent Chrome Web Store ID is:

```
phbbcmofdbbojilmcpaghnafpamnocom
```

Listing: https://chromewebstore.google.com/detail/phbbcmofdbbojilmcpaghnafpamnocom

Everyone who installs from the store gets that same ID, and PDM is already wired to it. The
following are all committed in the codebase — you only need to **ship a new PDM release** so
users get them:

1. **App auto-authorises the store ID on every launch.**
   `App.StartBrowserListener()` calls `NativeHostRegistrar.EnsureStoreExtensionRegistered(...)`,
   which writes the native-host manifest (`%LOCALAPPDATA%\PerfectDownloadManager\native-host\com.pdm.host.json`)
   with `chrome-extension://phbbcmofdbbojilmcpaghnafpamnocom/` in `allowed_origins` and the
   per-user registry keys for Chrome/Edge/Brave. It merges rather than overwrites, so a
   sideloaded dev ID a user added stays authorised. Result: install from the store → it just
   works, no sideloading, no ID pasting.

2. **The store ID is the default in the registration script.**
   `browser-extension/install-native-host.ps1` defaults `-ExtensionIds` to the store ID.

3. **Browser Setup opens the store listing.**
   `BrowserSetupViewModel.StoreUrlFor(...)` returns the Chrome Web Store URL and
   `OpenStorePage` launches it in the selected browser. The wizard also reflects "Configured."
   automatically because `EnsureStoreExtensionRegistered` already registered the ID.

The `WebStoreExtensionId` / `WebStoreListingUrl` constants live in
`src/PDM.Platform.Windows/NativeHostRegistrar.cs` — update them there if the ID ever changes
(e.g. an Edge Add-ons listing gets a different ID; add it alongside the Chrome one).

## Microsoft Edge Add-ons

Edge accepts the same zip package. Steps:

1. Register once at [partner.microsoft.com/dashboard/microsoftedge](https://partner.microsoft.com/dashboard/microsoftedge).
2. Register a new extension, upload the same zip from `dist/`, and paste the same listing text.
3. Edge assigns a different permanent extension ID. Add it to `allowed_origins` in the
   native host manifest alongside the Chrome Web Store ID.

## Firefox (Chromium extension → Firefox port)

Firefox supports MV3 but the service worker key and a few APIs need small tweaks. Out of
scope for this doc; add later if there is demand.

## Bumping the extension for future updates

- Increment `version` in `browser-extension/chromium/manifest.json` (Chrome Web Store
  requires a strictly higher version for every uploaded zip).
- Run `node --test --test-force-exit browser-extension/tests/background.test.js`. This is the gate
  on the interception logic — in particular that the download is cancelled before Chromium's
  filename barrier is released, and that no download is lost when the native host is missing.
- Run `./build/pack-extension.ps1` to produce a new `dist/pdm-extension-X.Y.Z.zip`.
- Re-read the listing description and the **downloads** permission justification against the shipped
  defaults. Reviewers compare them, and the defaults have changed twice now.
- On the dashboard, open the existing item, upload the new zip under **Package**, hit
  **Submit for review**. Subsequent updates usually clear review in hours.

### Manual smoke test before submitting

Automated tests stub the `chrome` API, so they cannot prove Chromium's real pipeline behaves as
expected. Load the unpacked extension and check these by hand:

1. **The dialog fix.** Enable `chrome://settings` → Downloads → **Ask where to save each file before
   downloading**. Download a large file. PDM should take it and **no save dialog should appear**.
   Repeat immediately after a browser restart, which is when the service worker is coldest.
2. **Same, in Edge and Brave.** They ship different Chromium builds and Brave was the browser where
   the leaked dialog was originally reported.
3. **Keep-both mode.** Turn off "Cancel the browser's own download after handoff". The dialog *should*
   appear — that setting means the browser is downloading too.
4. **No desktop app.** Unregister the host
   (`./browser-extension/install-native-host.ps1 -HostExe x -Uninstall`) and restart the browser.
   A download must complete normally in the browser, the badge must go amber, the setup page must
   open once, and the popup must show "Not installed" with the setup card.
5. **Install mid-session.** With the host still unregistered, re-register it and restart the browser,
   then hit **Re-check** on the setup page. It must flip to "You're all set".
6. **Cold start.** Close PDM entirely, then download something. The extension must show
   "Starting…" rather than "Not installed", and must not produce a duplicate browser download when
   PDM finishes launching.
