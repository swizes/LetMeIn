# DiscordRoute

A small Windows app that gets Discord working on networks where it is blocked
by DPI / DNS filtering. It launches [ByeDPI](https://github.com/hufrea/byedpi)
as a local proxy, finds argument settings that work on your connection, and
starts Discord through it. Discord only; no driver and no admin rights needed.

## Usage

1. Install Discord (per-user install in `%LocalAppData%\Discord`).
2. Run `DiscordRoute.exe`.
3. Click **Find settings automatically**. It tries several ByeDPI argument sets
   and keeps the first one that reaches discord.com, gateway.discord.gg,
   cdn.discordapp.com, updates.discord.com and the update download host.
4. Click **Start + open Discord**. If Discord is already open it asks to close it.

Keep the app open while you use Discord. **Stop** or closing the app shuts the
proxy down and restores your Windows proxy setting.

## How it works

- `ciadpi.exe` (ByeDPI) is downloaded from its GitHub releases on first run
  into `%LocalAppData%\DiscordRoute\bin`.
- A small front proxy inside the app (127.0.0.1:1080) accepts SOCKS5 and
  HTTP CONNECT. It resolves hostnames over DNS-over-HTTPS (Cloudflare,
  `https://1.1.1.1/dns-query`) because some ISPs return block-page addresses
  from their own DNS, then forwards to ByeDPI using the real IP.
- Discord is started with `--proxy-server=socks5://127.0.0.1:1080`.
- Discord 1.0.9273+ runs its update check in-process and reads only the Windows
  proxy setting. While the app runs it sets `https=127.0.0.1:1080` in
  `HKCU\...\Internet Settings` (backing up the old values to
  `%LocalAppData%\DiscordRoute\proxy-backup.txt`) and restores them on stop or
  next launch after a crash. While running, HTTPS traffic of other Windows apps
  also goes through the proxy.

## Build

Requires Windows 10/11 only (uses the .NET Framework compiler that ships with Windows).

```powershell
.\build.ps1
```

The result is `dist\DiscordRoute.exe`.

## Limitations

- **Voice chat (UDP) is not handled** yet; text, login and updates are.
- Tested only on one Turkish ISP connection with Discord 1.0.9273.
- The exe is unsigned, so SmartScreen or antivirus software may warn about it.
- Needs access to `https://1.1.1.1` for DNS-over-HTTPS.

## Credits

Built on [ByeDPI](https://github.com/hufrea/byedpi) by hufrea. Inspired by
[SplitWire-Turkey](https://github.com/cagritaskn/SplitWire-Turkey).
