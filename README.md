# LetMeIn

[![build](https://github.com/swizes/LetMeIn/actions/workflows/build.yml/badge.svg)](https://github.com/swizes/LetMeIn/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

A small Windows app that gets Discord working on networks where it is blocked by
DPI and DNS filtering. It runs [ByeDPI](https://github.com/hufrea/byedpi) as a
local proxy, finds settings that work on your connection, and starts Discord
through it. Discord only. No driver, no admin rights, no installer.

## Quick start

1. Install Discord (the normal per-user install in `%LocalAppData%\Discord`).
2. Download `LetMeIn.exe` from the [Releases](../../releases) page and run it.
3. Click **Find settings automatically**. LetMeIn tries several ByeDPI argument
   sets and keeps the first one that reaches every Discord host it needs. If none
   reaches them all, it keeps the best one and says which hosts failed and why.
   Do this while the proxy is stopped; it asks before stopping a running proxy.
4. Start it with one of three buttons:
   - **Start** starts the proxy only. Open Discord yourself, as usual.
   - **Open Discord** just launches Discord (it warns if the proxy isn't running).
   - **Start + open Discord** does both. If Discord is already open, LetMeIn asks
     before closing it so it can restart through the proxy.

While the proxy runs, closing the window just hides LetMeIn in the system tray.
**Stop**, or **Exit** from the tray icon's menu, shuts the proxy down and
restores your Windows proxy setting.

### Other blocked sites

Tick **Also bypass blocks in browsers** (or **Bypass in browsers** in the tray
menu) to send all HTTPS browsing through ByeDPI and DNS-over-HTTPS; untick it
when you are done. It helps with blocks by DNS or by site name (DPI). It cannot
help when the server's IP address is blocked or the site refuses visitors from
your country; those need a VPN. Some sites may misbehave while it is on, and
other programs that use the Windows HTTPS proxy are affected too. Reload the
page after switching.

### Run it permanently

Tick **Run in the background when Windows starts (tray icon)**. From then on
LetMeIn starts at login with no window, starts the proxy with your saved
settings, and you open Discord normally from its own shortcut. No need to open
LetMeIn each time. **Start** does the same thing for the current session
without touching the startup setting. If Discord was already open when
the proxy started, restart Discord.

If Discord also starts with Windows and gets there first, LetMeIn restarts it
once the proxy is ready, minimized if that is how it was. When you press
**Start** yourself with Discord already open, it asks first, because a restart
ends any voice call. Untick **Restart Discord if it was open before the proxy
was ready** to turn both off.

Each run is also logged to `%LocalAppData%\LetMeIn\log.txt`.

## How it works

```
Discord ──► front proxy 127.0.0.1:1080 ──► ByeDPI 127.0.0.1:1081 ──► internet
            (SOCKS5 + HTTP CONNECT,
             DNS-over-HTTPS lookups)
```

- **ByeDPI** (`ciadpi.exe`) is downloaded from its GitHub releases on first run
  into `%LocalAppData%\LetMeIn\bin`.
- **Front proxy.** Some ISPs answer DNS queries for Discord hosts with
  block-page addresses, and ByeDPI trusts the system resolver. The front proxy
  accepts SOCKS5 and HTTP CONNECT, resolves hostnames over DNS-over-HTTPS
  (`https://1.1.1.1/dns-query`), and hands ByeDPI the real IP address.
- **Discord** is started with `--proxy-server=socks5://127.0.0.1:1080`.
- **System proxy, scoped to Discord.** Discord 1.0.9273 and later runs its
  update check in-process and reads only the Windows proxy setting. While
  LetMeIn runs it sets, in
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings`:
  - `ProxyServer` = `https=127.0.0.1:<port>`, which is what Discord's updater reads;
  - `AutoConfigURL` = `http://127.0.0.1:<port>/proxy.pac`, a small PAC script
    that LetMeIn serves itself. Browsers (Chrome, Edge) follow it, and it sends
    only Discord's domains to the proxy and everything else **DIRECT**, so
    normal browsing, your own DNS settings and QUIC are untouched.

  The previous values are saved to `%LocalAppData%\LetMeIn\proxy-backup.txt` and
  restored on stop, or on the next launch after a crash. Any other program that
  uses the Windows proxy for HTTPS is sent through LetMeIn, which passes
  non-Discord connections straight through.

## Build from source

Needs only Windows 10 or 11. The build uses the .NET Framework compiler that
ships with Windows.

```powershell
.\build.ps1
```

The result is `dist\LetMeIn.exe`. The code is C# 5 compatible on purpose, so it
builds with the stock compiler and no SDK.

```
src/LetMeIn/
  Program.cs       entry point
  MainForm.cs      UI, tray, startup setting, ByeDPI management, settings search, system proxy
  FrontProxy.cs    SOCKS5 / HTTP CONNECT proxy with DNS-over-HTTPS; serves the PAC script
  Updater.cs       checks GitHub Releases, verifies and swaps in a new exe
  Native.cs        Win32 helpers (non-inheritable sockets, kill-with-parent job)
  AssemblyInfo.cs  product metadata (version is generated from VERSION)
assets/            app icon (icon.png source, icon.ico generated)
tools/             helper scripts
VERSION            current version
```

## Updating

LetMeIn checks GitHub Releases shortly after it starts and tells you when a new
version exists; the link under the buttons then reads **Update to vX.Y.Z**. You
can also click **Check for updates** (or use the tray menu) at any time. An
update downloads the new `LetMeIn.exe`, verifies the SHA-256 published with the
release, replaces the exe in place and restarts, resuming the proxy if it was
running. Nothing is installed without your click.

The startup check contacts `api.github.com` and sends no personal data. Untick
**Check GitHub for updates when LetMeIn starts** to turn it off. The checksum
protects against corrupted downloads; it comes from the same release as the
exe, so it does not replace trusting this repository.

## Windows SmartScreen ("Run anyway")

`LetMeIn.exe` is not code-signed, so the first run of a freshly downloaded copy
shows "Windows protected your PC". Click **More info**, then **Run anyway**. To
avoid the prompt, right-click the exe, open **Properties** and tick **Unblock**
(or run `Unblock-File .\LetMeIn.exe` in PowerShell) before the first run.
Updates installed by LetMeIn itself do not trigger it, and starting LetMeIn
with Windows never does.

## Releases and versioning

LetMeIn follows [Semantic Versioning](https://semver.org/). The single source of
truth is the `VERSION` file; `build.ps1` stamps it into the exe (shown in the
window title) and the changes for each version are listed in
[CHANGELOG.md](CHANGELOG.md).

To publish a release:

1. Add a `## [x.y.z] - date` section to `CHANGELOG.md` and put `x.y.z` in `VERSION`.
2. Commit, then tag and push: `git tag vx.y.z` and `git push origin vx.y.z`.
3. The `release` workflow builds the exe and creates the GitHub release with
   `LetMeIn.exe`, its SHA-256 file and the changelog section as notes. It fails
   if the tag does not match `VERSION` or the changelog entry is missing.

The app icon lives in `assets/`; `tools/make-icon.ps1` regenerates
`assets/icon.ico` from `assets/icon.png`.

## Limitations

- **Voice chat (UDP) is not proxied.** Text, login and updates go through
  LetMeIn. Voice chat worked on the connection it was tested on without any
  help, but an ISP that also blocks Discord's voice servers is not covered.
- Tested on one ISP connection and Discord 1.0.9273 only. Other ISPs may need
  different ByeDPI settings, which the automatic search covers in part.
- The exe is unsigned, so SmartScreen or antivirus software may warn about it.
  It changes the Windows proxy setting, which some security tools flag.
- Needs access to `https://1.1.1.1` for DNS-over-HTTPS.

## Troubleshooting

- **"Only one usage of each socket address..."** or busy ports: versions before
  0.3.1 could leave the local proxy port (1080) held after a restart, because
  child processes such as Discord inherited the socket. Update to 0.3.1 or
  later: LetMeIn now keeps its sockets private and automatically picks the next
  free ports (it logs which). On an old version, fully quit Discord and LetMeIn,
  then start LetMeIn again.
- **Discord stays on "Checking for updates" or says "Update failed":** run
  **Find settings automatically** and use a result that reaches every host.
  The log (`%LocalAppData%\LetMeIn\log.txt`) lists which hosts failed and why.

## What LetMeIn changes on your PC

- While the proxy runs it sets `https=127.0.0.1:<port>` and a PAC script
  address as your Windows proxy settings (previous values are restored on Stop
  or Exit, or on the next launch after a crash). If you already use a proxy or
  PAC script, LetMeIn says so in the log and replaces it only while it runs.
- The optional startup checkbox adds one value, `LetMeIn`, under
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
- Everything else lives in `%LocalAppData%\LetMeIn` (ByeDPI, settings, log).

To uninstall: untick the startup box, choose **Exit**, then delete
`LetMeIn.exe` and the `%LocalAppData%\LetMeIn` folder.

## Privacy

LetMeIn has no telemetry and the author collects nothing. The only network
connections it makes besides the Discord traffic you asked for are:

- `github.com` to download ByeDPI on first run, and `api.github.com` plus
  `github.com` to check for and download updates. The update check can be
  switched off with the checkbox.
- `1.1.1.1` (Cloudflare DNS-over-HTTPS) to look up the addresses of Discord's own
  domains, so your ISP's DNS cannot redirect them. Only Discord hostnames are
  sent there; other connections use your normal DNS. While **bypass in browsers**
  is on, the names of all sites you open over HTTPS are sent there.

## Credits

Built on [ByeDPI](https://github.com/hufrea/byedpi) by hufrea. Inspired by
[SplitWire-Turkey](https://github.com/cagritaskn/SplitWire-Turkey).

## License

[MIT](LICENSE)
