# Changelog

All notable changes to Perfect Download Manager are documented here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).
PDM uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [Unreleased]

### Planned
- AI-powered smart categorization (Claude API integration)
- Natural language download interface
- AI safety analysis for download URLs
- Code signing for the installer
- AUMID for native Windows 11 toast notifications

---

## [1.6.0] - 2026-12-30

### Added
- **Send links from your phone.** Pair a phone once by scanning a code (the arrow next to Add download > Send links from
  phone), then share a link on the phone and PDM shows it on the PC. You choose which links to open: pages open in the
  browser, files in PDM. The last 10 links are kept. Links are encrypted so only the PC can read them, and expire after a
  time you choose. See [docs/PHONE-LINKS.md](docs/PHONE-LINKS.md)
- **AI apps.** Claude Desktop, Claude Code, Codex, Cursor, VS Code and other MCP apps, and the new `perfectdm` command,
  can ask PDM to download files. PDM asks you first. Off until you switch it on (**AI apps** in the toolbar), and the helper it needs
  is downloaded only then. See [docs/AI-APPS.md](docs/AI-APPS.md)
- **Copy link.** Right-click any download, finished or not, to copy its link. The toolbar button copies the links of all
  ticked downloads

### Fixed
- You can choose where each download is saved: every window that adds one now has **Save to** with a **Change** button
- The toolbar fits small windows: with a download selected, the search box and **More** were partly or wholly outside the
  window

### Changed
- Finished downloads carry the Windows "from the internet" mark, as files from a browser do. Windows may now warn before
  it opens a downloaded program, and Office opens downloaded documents in Protected View

---

## [1.5.5] - 2026-12-12

### Security
- Updated `System.Net.Http.WinHttpHandler` (the HTTP stack every download uses) from 10.0.0 to
  10.0.16 for CVE-2026-133287 / GHSA-8965-ccpx-x224, a .NET information-disclosure vulnerability

### Changed
- The sidebar's Premium card shows just the plan and the licence owner; the "Thank you for
  supporting PDM" line is gone

---

## [1.5.4] - 2026-12-08

### Fixed
- Updates failed silently whenever the browser was open: the browser keeps `pdm-native-host.exe`
  running, the updater could not overwrite it, rolled back and restarted the old version with no
  message, so "Update now" seemed to do nothing until a retry happened to work
  - The updater now extracts to a staging folder and swaps each file in by renaming the old one
    aside, which Windows allows even for a running exe or loaded DLL. If any file cannot be swapped,
    every swapped file is renamed back, so an install is never left half-updated (the old rollback
    copied files back and could itself fail on the same locked file)
  - The update package ships the native host as `pdm-native-host.exe.pdm-new`, so even the updater in
    1.5.3 and earlier, which still runs for this one update, installs it; the app swaps the new host
    in on its next start and removes leftovers once nothing uses them
  - The outcome is reported in the app: "PDM updated", or why the update was not installed, instead
    of a text file on the Desktop
  - The `Perfect Download Manager.backup` folder (about 57 MB) left behind by failed updates is removed

---

## [1.5.3] - 2026-12-08

### Added
- Downloads that need your sign-in. With the browser extension's new optional *Use my browser
  sign-in for downloads* setting (extension 1.4.0), a captured download carries the browser's
  cookies for the link and its user-agent, as IDM's integration does, and PDM uses them to fetch
  files only a signed-in user can get: private Google Drive / OneDrive / Dropbox files, members
  areas, company and self-hosted file portals. No cloud-provider APIs are involved
  - Each download that needs a sign-in gets its own HTTP client with its own cookie jar; WinHTTP
    sends each cookie only to the host and path it belongs to, re-checked on every redirect, so a
    site's sign-in never follows a redirect to a CDN or storage host
  - The probe tries the cookies with PDM's user-agent, then with the browser's, then without any
    sign-in, so every file that downloaded before still downloads the same way
  - The sign-in is kept DPAPI-encrypted (current Windows user) while a download is unfinished, so it
    resumes after a restart, and is deleted when the download completes, is cancelled or removed.
    Cookie values are never logged
  - Cookies the server refreshes during a transfer are kept for the next resume, and **Refresh from
    browser** replaces an expired sign-in with the browser's current one
  - Failures name the cause: "Your browser sign-in for this site has probably expired", with the fix
- Native messaging host protocol 3: passes the browser's cookies and user-agent through to the app

### Fixed
- The sidebar's Premium card no longer cuts off a long licence name or the thank-you line: the
  text wraps inside the card instead of running past its edge (also applied to the Community and
  Trial cards)

---

## [1.5.0] - 2026-11-19

### Added
- First-run welcome for new installs that makes the browser extension easy to find: it explains the
  one-time setup in plain steps and has an "Add browser extension" button that opens the wizard.
  Existing installs are never shown it
- A gentle "Connect your browser" card in the sidebar that stays until the extension hands PDM its
  first download, then disappears for good. Existing installs never see it
- The Browser Setup wizard now shows numbered steps and a clear "Add to Chrome/Edge/Brave" button
- Premium badge supporter flair: a heart and "Thank you for supporting PDM" under the owner's name

### Changed
- PDM now opens as **PDM Community**: every feature, up to 8 connections per download (the default
  stays 8), no trial, no time limit, no key. The 14-day trial and the 2-connection, one-at-a-time
  free tier are gone, and so are the "Upgrade" pop-ups and the speed notice in the download popup
- A valid Premium key shows **Premium** with the owner's name in the sidebar. Premium never gets
  less than Community; a Premium licence that ends, is revoked or moves to another PC falls back to
  Community (not to a reduced tier) and the warning bar says why
- Community installs no longer contact the licensing server at start-up (no trial anchor)
- The sidebar plan badge is clickable: Community opens the PDM WhatsApp channel, Premium opens the
  license details. The channel is also in the ⋯ menu and the License window
- Settings: the connections box offers at most what the plan allows (1-8 in Community) instead of
  accepting values that were silently capped
- The trial model is still in the code behind one switch (`EditionPolicy.Current`); see
  `docs/EDITIONS.md`

### Fixed
- Typing a wrong licence key in the License window dropped the whole app to the 2-connection tier
  and showed "License invalid" until restart, even during a valid trial or licence
- Website: the Professional/Enterprise buttons and several README links pointed to a `/pricing`
  page that does not exist (404); they now go to the support page

---

## [1.4.1] - 2026-11-03

### Fixed
- Browser captures: the "New download detected" prompt and the download popup now open in front of
  the browser every time. The prompt used to open behind the browser (Windows does not let a
  background app take the foreground), and the popup's always-on-top pin was cleared again as soon
  as it was set, so the browser covered it moments later and it looked as if the link had not been
  caught. Both now stay on top until you click another window
- Browser captures no longer bring the whole PDM window along: the prompts used to be dialogs owned
  by the main window, so Windows raised the dashboard with them. They are now their own windows, and
  "Show existing" on a duplicate opens that download's popup instead of the dashboard
- Clicking the link again while a prompt is open brings that prompt back to the front; the retry used
  to be dropped without any feedback
- When the browser has to start PDM, it starts in the tray: you see only the download prompt, not the
  main window. Open the main window from the tray icon or by launching PDM again
- Launching PDM while it is already running shows the running window again (the lookup used the old
  window title, so a second launch did nothing)
- A browser download that fails to start, or a refreshed link that fails to restart, now shows a message in front of you
  instead of a notification inside the main window, which you usually could not see at that moment
- "Save for later" on a captured download no longer reports "Download could not be saved" after
  saving it
- The tray icon's Open no longer crashes PDM after the main window was closed while a download popup
  kept PDM running

---

## [1.4.0] - 2026-10-24

Download engine rework. Root causes, measurements and design: `docs/DOWNLOAD-ENGINE-PERFORMANCE.md`
and `research/`.

### Fixed
- Download speed: all connections now open as soon as a download starts (8 by default, like IDM). The
  previous "add one connection every 2 s if throughput rises 15%" probe took 14+ s to reach 8 connections
  and often stopped at 3-6 for good, which caused the lower (13-16 MB/s vs IDM's 18-20 MB/s) and
  unstable speed
- Speed collapsing to KB/s near 90-99%: connections that finish no longer quit while another connection
  still has work. They take over the part of the range that would finish last, sized by each
  connection's measured speed, so a slow connection's remainder is shared out instead of finishing alone
- A connection that stops sending is taken over within seconds (its unread range is handed to an idle
  connection), and the stall watchdog for resumable downloads is 20 s instead of 60 s
- Servers that limit connections per client (HTTP 429/503 for the extra ones): PDM now settles on the
  connections the server accepts and only occasionally tries one more, instead of retrying refused
  connections for the whole download
- Lower CPU use, and speed that holds up through brief disk stalls: the 8 KiB reads the Windows HTTP
  stack returns are now gathered into 512 KiB disk writes instead of one write per read. CPU per
  downloaded byte fell about 2.6x, and the buffer that keeps connections reading while the disk catches
  up now holds its intended 128 MiB instead of 2 MiB
- Resume offset could be recorded ahead of the bytes actually written when a segment was retried while
  earlier writes were still in flight
- Download popup: the downloaded counter and progress bar now move smoothly between updates. They sat
  on the previous update (about half a second behind) because the interpolation compared milliseconds
  with 100-nanosecond ticks
- ETAs of a day or more no longer wrap around in the download list and the CLI (30 hours showed as
  06:00:00)
- PDFs and documents sent from the browser no longer fail with "That link points to a web page". Files
  behind a sign-in, a session cookie or a JavaScript check (for example PubMed Central's "Preparing to
  download ..." page) give PDM an HTML page where the browser gets the file. PDM now checks before
  accepting a browser download and answers `needs_browser`, and the extension (1.3.1) downloads the file
  in the browser instead of losing it. The native host passes such answers through instead of
  treating them as "PDM not running" and relaunching PDM for 30 s
- A "Pipe is broken" warning was logged every time the browser extension checked whether PDM was
  running. When that check disconnected very quickly, the capture pipe also paused for 500 ms, so a
  download sent straight after it could miss PDM

### Changed
- Download options: `InitialConnections`, `RampUpInterval` and `MinSplitDuration` removed;
  `MinSplitSize` 4 MiB -> 128 KiB; `StallTimeout` 60 s -> 20 s; `RefusedConnectionRetryDelay` added
- Installer 49 MB -> 19.5 MB: the update launcher (`pdm-update.exe`) is now NativeAOT, 2 MB instead of a
  36 MB copy of the whole .NET runtime. Installer files use maximum compression
- `build/publish-aot-dist.ps1`: when the Visual C++ build tools are missing it builds a trimmed
  self-contained version (about 26 MB installer) instead of failing, and it puts `vswhere.exe` on PATH
  so NativeAOT links on a fresh Build Tools install

---

## [1.3.2] - 2026-10-01

### Added
- NativeAOT publish pipeline — runtime-free distribution (no .NET SDK required on end-user machine)
- Avalonia UI migration path documented in `docs/MIGRATION-AVALONIA-NATIVEAOT.md`
- AOT gate in CI: real 2 MB download smoke test on clean Windows 2022 and Windows Latest runners
- Nightly stress soak (150 random seeds) for download engine concurrency correctness

### Fixed
- Dual speed smoothing — eliminated jitter on large parallel downloads
- ETA smoothing — IDM-style weighted average, no more jumpy countdowns
- Download path handling for filenames with special characters

### Changed
- Switched default publish to NativeAOT (removed old framework-dependent path)
- CI matrix now covers both `windows-2022` and `windows-latest`

---

## [1.3.1] - 2026-08-15

### Added
- Professional ETA display with IDM-style smoothing algorithm
- Visual progression demo mode for UI testing
- Admin portal: reseller management and DHRU API integration
- Backend licensing: per-IP trial rate limiting (DynamoDB fixed-window counter)
- Update anti-rollback: client rejects older manifests even if validly signed

### Fixed
- Single-instance detection race on fast double-launch
- Speed cap not applying on resume after pause
- Category filter not persisting across app restarts

---

## [1.3.0] - 2026-06-01

### Added
- **Open Source Community Edition** — all features free under MIT License
- Premium Support Plans — Supporter and Enterprise tiers (support-only, no feature gating)
- `SUPPORTERS.md` — recognition for premium supporters
- Browser extension: cancels download before Chromium's filename barrier (fix for "Ask where to save" conflict)
- Post-download hook: configurable command invoked with file path (e.g., virus scan)
- Quiet-hours scheduler: pause and resume downloads on a time window

### Changed
- Licensing model: Community Edition has no trial or expiry; premium is support-only
- README rewritten to reflect open source positioning

---

## [1.2.0] - 2026-03-10

### Added
- Stage 7: Auto-update service with ECDSA P-256 signed manifests
- Stable and Beta release channels
- SHA-256 package verification before promoting from `.part`
- Update anti-rollback via persisted highest-seen version

### Security
- DLL search-path hardening: `SetDefaultDllDirectories` called before any native dependency resolves
- Clock-rollback guard: monotonic watermark prevents winding system clock to extend trial

---

## [1.1.0] - 2025-12-01

### Added
- Stage 6: Licensing scaffolding — trial, grace period, hardware binding, DPAPI store
- Machine fingerprint from SMBIOS firmware UUID + Windows machine GUID (SHA-256'd)
- Canary token: key-swap detection at startup
- Authenticode self-integrity check via `WinVerifyTrust`
- Debugger detection background monitor

---

## [1.0.0] - 2025-09-01

### Added
- Stage 1: Core download engine — async, multi-connection, resumable
  - Probe: single-byte range request
  - Plan: `SegmentPlanner` with configurable connection count
  - Transfer: concurrent segments, token-bucket throttle, transient retry
  - Finalize: atomic rename, size verification
- Stage 2: SQLite catalog (WAL, parameterized SQL, indexed by status/category)
  - `DownloadManager` orchestration with `MaxSimultaneousDownloads`
  - Mid-flight restore as Paused on shutdown
- Stage 3 + 5: WPF desktop UI
  - WPF-UI FluentWindow with Mica, Light/Dark/System theme
  - Downloads grid with progress, speed, ETA, connections, status
  - Drag-and-drop, system tray, single-instance, balloon notifications
  - Serilog rolling logs (daily rotation, 14-file retention)
  - Settings: theme, folders, connections, speed cap, proxy, schedule, overwrite policy
- Stage 4: Browser integration (Chrome/Edge/Brave extension)
- xUnit test suite: 81 tests across Core, Infrastructure, Licensing, Updater

---

[Unreleased]: https://github.com/vpbgkt/Perfect-Download-Manager/compare/v1.3.2...HEAD
[1.3.2]: https://github.com/vpbgkt/Perfect-Download-Manager/compare/v1.3.1...v1.3.2
[1.3.1]: https://github.com/vpbgkt/Perfect-Download-Manager/compare/v1.3.0...v1.3.1
[1.3.0]: https://github.com/vpbgkt/Perfect-Download-Manager/compare/v1.2.0...v1.3.0
[1.2.0]: https://github.com/vpbgkt/Perfect-Download-Manager/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/vpbgkt/Perfect-Download-Manager/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/vpbgkt/Perfect-Download-Manager/releases/tag/v1.0.0
