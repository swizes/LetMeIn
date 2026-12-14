# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses
[Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.7.0] - 2026-12-14

### Removed
- The "Bypass blocks in browsers" toggle added in 0.6.0. LetMeIn is Discord only
  again: browsers send just Discord's domains through it.

## [0.6.0] - 2026-12-14

### Added
- "Bypass blocks in browsers" toggle (window and tray menu, off by default).
  While on, all HTTPS browsing goes through ByeDPI and DNS-over-HTTPS, not only
  Discord. Plain HTTP and local network addresses stay direct.

## [0.5.0] - 2026-12-12

### Added
- Restarts a Discord that was open before the proxy was ready: automatically at
  Windows startup, after asking when you press **Start**. A checkbox (on by
  default) turns this off. Updating LetMeIn does not restart Discord.

## [0.4.1] - 2026-12-12

### Fixed
- Internet access could be lost after **Stop** or **Exit**. If a LetMeIn that
  was killed had left its proxy in the Windows settings, the next run saved that
  as "your" setting and later restored it, pointing Windows at a proxy that was
  no longer running. LetMeIn now never saves or restores its own values, and
  clears its leftovers on start and stop.

## [0.4.0] - 2026-12-11

### Changed
- Browsers are no longer routed through LetMeIn. Besides the `ProxyServer`
  value that Discord's updater reads, LetMeIn now sets a PAC script (served at
  `http://127.0.0.1:<port>/proxy.pac`) that sends only Discord's domains to the
  proxy and everything else DIRECT. Chrome and Edge keep their own DNS (including
  Secure DNS) and QUIC for all other sites. Checked with Edge: a non-Discord
  site made no connection through LetMeIn, while discord.com loaded through it.
- The log warns when you already use a Windows proxy or PAC script that LetMeIn
  is about to replace while it runs.
- The saved Windows proxy backup now also covers `AutoConfigURL`. Backups made by
  older versions are still restored correctly.

## [0.3.2] - 2026-12-11

### Changed
- The settings search checks Discord's update CDN by bare host instead of a
  download path that contained a specific Discord version number.

## [0.3.1] - 2026-12-11

### Fixed
- "Only one usage of each socket address..." when starting the proxy. Child
  processes (Discord, ByeDPI, the new copy after an update) inherited LetMeIn's
  listening socket and kept port 1080 bound after LetMeIn closed it. LetMeIn's
  sockets are no longer inheritable.
- ByeDPI is now tied to LetMeIn's lifetime and is stopped by Windows if LetMeIn
  crashes or is killed, so it can no longer be left behind holding a port.

### Changed
- If the preferred ports (1080 and 1081) are busy, LetMeIn uses the next free
  ones and logs it, for the proxy, the system proxy setting, the Discord
  launch and the settings search.
- README: troubleshooting, what LetMeIn changes on your PC, privacy, and the
  voice-chat note.

## [0.3.0] - 2026-12-11

### Added
- In-app updates. LetMeIn checks GitHub Releases a few seconds after it starts
  (switch it off with the checkbox) and from a "Check for updates" link and the
  tray menu. When a newer version exists the link reads "Update to vX.Y.Z".
  Clicking it asks first, downloads the new exe, verifies its SHA-256, replaces
  itself and restarts, resuming the proxy if it was running. Nothing is ever
  installed without a click.

### Changed
- Three launch buttons: **Start** (proxy only), **Open Discord** (launch only)
  and **Start + open Discord**. The tray menu has Start, Open Discord and Stop.
- Wider window to fit the buttons.

## [0.2.0] - 2026-12-11

### Added
- App icon, embedded in the exe and used for the window and the tray.
- Tray icon. Closing the window hides LetMeIn while the proxy runs; Exit in the
  tray menu quits and restores the Windows proxy setting.
- Option to run in the background when Windows starts, with no window.
- "Start proxy only" button (later renamed "Start"): open Discord normally afterwards.
- Log file at `%LocalAppData%\LetMeIn\log.txt`.
- Version shown in the window title and the tray tooltip.

### Changed
- Only Discord domains go through ByeDPI; all other connections pass straight
  through the local proxy.
- The settings search now reports which hosts failed and why, keeps the best
  partial match when none passes everything, and warns when DNS-over-HTTPS is
  unreachable.
- The settings search asks before stopping a running proxy.
- Only one instance can run at a time.

## [0.1.0] - 2026-12-11

### Added
- First version: ByeDPI launcher for Discord with automatic settings search.
- Front proxy (SOCKS5 and HTTP CONNECT) with DNS-over-HTTPS lookups.
- Temporary Windows proxy setting so Discord's in-process updater works,
  restored on stop and after a crash.

[Unreleased]: https://github.com/swizes/LetMeIn/compare/v0.7.0...HEAD
[0.7.0]: https://github.com/swizes/LetMeIn/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/swizes/LetMeIn/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/swizes/LetMeIn/compare/v0.4.1...v0.5.0
[0.4.1]: https://github.com/swizes/LetMeIn/compare/v0.4.0...v0.4.1
[0.4.0]: https://github.com/swizes/LetMeIn/compare/v0.3.2...v0.4.0
[0.3.2]: https://github.com/swizes/LetMeIn/compare/v0.3.1...v0.3.2
[0.3.1]: https://github.com/swizes/LetMeIn/compare/v0.3.0...v0.3.1
[0.3.0]: https://github.com/swizes/LetMeIn/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/swizes/LetMeIn/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/swizes/LetMeIn/releases/tag/v0.1.0
