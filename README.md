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
   sets and keeps the first one that reaches every Discord host it needs.
4. Click **Start + open Discord**. If Discord is already open, LetMeIn asks
   before closing it.

Keep LetMeIn open while you use Discord. **Stop**, or closing the app, shuts the
proxy down and restores your Windows proxy setting.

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
- **System proxy.** Discord 1.0.9273 and later runs its update check in-process
  and reads only the Windows proxy setting. While LetMeIn runs it sets
  `https=127.0.0.1:1080` in `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings`.
  The previous values are saved to `%LocalAppData%\LetMeIn\proxy-backup.txt` and
  restored on stop, or on the next launch after a crash. While it runs, HTTPS
  traffic of other Windows apps also goes through the proxy.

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
  MainForm.cs      UI, ByeDPI management, settings search, system proxy
  FrontProxy.cs    SOCKS5 / HTTP CONNECT proxy with DNS-over-HTTPS
  AssemblyInfo.cs  version and product metadata
```

## Limitations

- **Voice chat (UDP) is not handled yet.** Text, login and updates work.
- Tested on one ISP connection and Discord 1.0.9273 only. Other ISPs may need
  different ByeDPI settings, which the automatic search covers in part.
- The exe is unsigned, so SmartScreen or antivirus software may warn about it.
  It changes the Windows proxy setting, which some security tools flag.
- Needs access to `https://1.1.1.1` for DNS-over-HTTPS.

## Credits

Built on [ByeDPI](https://github.com/hufrea/byedpi) by hufrea. Inspired by
[SplitWire-Turkey](https://github.com/cagritaskn/SplitWire-Turkey).

## License

[MIT](LICENSE)
