# Perfect Download Manager Extension — Privacy Policy

Effective date: 2026-12-27

The Perfect Download Manager Integration extension does not collect, store, transmit, or
share any personal data with the developer or any third party.

The desktop app has two optional features that send something over the internet beyond your
downloads. Both are off until you turn them on, and both are described below:
[links from your phone](#links-from-your-phone-optional) and [AI apps](#ai-apps-optional).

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

Unless you turn on one of the optional features below, the desktop app contacts remote servers
only for two purposes, both of which are essential to the app's function:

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

### Links from your phone (optional)

Off until you pair a phone in PDM. You can then share a link on your phone and it arrives on
your PC. The link travels through a small relay service of ours, hosted by Cloudflare.

- **We cannot read your links.** Your phone encrypts each link with a key that only your phone
  and your PC have. The phone gets it by scanning the code on your PC's screen.
- **What the relay stores:** the encrypted link until your PC has received it or it expires (you
  choose 1 hour to 7 days), then only when it was sent and that it arrived, until that same expiry. For each paired
  phone it also stores a random number and a scrambled (hashed) access code, until you remove the
  phone. When you remove your last phone, everything about your PC is deleted.
- **What passes through:** like any website, Cloudflare sees the internet address (IP) your phone
  and PC connect from. The relay uses it only to limit floods of requests and does not store it.
- **On your phone:** the page remembers your paired PCs and your last 30 links in that browser
  only. You can clear them there.
- **On your PC:** the phones' names and keys and your last 10 links are kept encrypted with Windows
  DPAPI. You can clear the links at any time.

There is no account, no analytics and no advertising.

### AI apps (optional)

Off until you switch it on in PDM under More > AI apps. AI apps you connect can then ask PDM to
download files.

- **What an AI app sees:** the name, size, site and progress of the files *it* asked for, and the
  folder when the app chose it or you allowed that folder. It never sees your other downloads, full
  links, browser cookies or sign-ins, or licence.
- **Where that goes:** what an AI app sees may be sent to the company behind that app, under
  that company's privacy policy. Nothing about it is sent to us.
- **What PDM contacts:** switching the feature on downloads a small signed helper program from
  our update server. While the feature is on, PDM checks there for a newer one each time it starts.
- **On your PC:** the list of connected apps and what they asked for is kept encrypted with
  Windows DPAPI. You can clear it, disconnect each app, or switch the feature off.

## Questions

Open an issue at [github.com/vpbgkt/Perfect-Download-Manager/issues](https://github.com/vpbgkt/Perfect-Download-Manager/issues).
