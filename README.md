# eFix iOS Restore

**Free Windows app to reinstall iOS on an iPhone stuck on the Apple logo or in Recovery Mode — without erasing the owner's data.**

Made by [eFix](https://efix-wa.com) — phone, tablet, computer & console repair in Silverdale, WA.

It's a friendly front end for [idevicerestore](https://github.com/libimobiledevice/idevicerestore) (libimobiledevice): no typing commands, just plug in the phone and click.

## Features
- Detects the iPhone in normal, Recovery or DFU mode and shows model, iOS version, serial and ECID
- **Update — keep data** (default) or **Erase — factory restore** (requires typing ERASE)
- Downloads the latest iOS Apple is still signing, or use your own `.ipsw` file
- Progress in plain English ("Installing iOS… 75%") plus a full live log
- Tells you what to try next when a restore fails
- Put a phone into / out of Recovery Mode with one click
- Keeps the PC awake during a restore and saves a log for every job

## Download
Grab **eFix iOS Restore.exe** from the [Releases](../../releases/latest) page. It's a single file — no install needed.

> Windows may show a SmartScreen warning because the app isn't code-signed: **More info → Run anyway**.

## One-time setup
1. **Apple drivers** — install the **Apple Devices** app from the Microsoft Store (or iTunes).
2. **Restore tools** — put Windows builds of these libimobiledevice tools (with all their `.dll` files) in a `tools` folder next to the app, or pick their folder with **Tools folder…**:
   - `idevicerestore.exe`, `irecovery.exe`, `idevice_id.exe`, `ideviceinfo.exe`
   - `ideviceenterrecovery.exe` (optional)

   Official builds come from the libimobiledevice projects' GitHub **Actions** (Windows/mingw64 artifacts), or build them with MSYS2. Use a recent idevicerestore — new iPhones need it.

## How to use
1. Plug the iPhone in (good cable, rear USB port, no hub).
2. If it's stuck on the logo, put it in Recovery Mode (the app shows the button steps).
3. Leave **Update — keep data** + **Download latest signed iOS** selected and click **Start restore**.
4. If asked which firmware, pick the newest (usually `1`). Don't unplug until it finishes.

Logs: `%LOCALAPPDATA%\eFix iOS Restore\logs` · Firmware cache: `%LOCALAPPDATA%\eFix iOS Restore\firmware-cache`

## ⚠️ Important
"Update" keeps data in most cases, but **no restore is a guarantee** — damaged storage can still mean data loss. Tell the device owner before you start. If Update fails, try it again before ever choosing Erase. Use at your own risk; see the license.

## Build from source
.NET 8 SDK on Windows:
```
dotnet publish src/EfixRestore.csproj -c Release -o publish
```
Every push to `main` builds the `.exe` automatically, and pushing a `v*` tag publishes a release (GitHub Actions → **build**).

## Credits & license
- Restores are done by [libimobiledevice / idevicerestore](https://libimobiledevice.org) (LGPL-2.1), which this app runs but does not include.
- Not affiliated with or endorsed by Apple. iPhone and iOS are trademarks of Apple Inc.
- This app: MIT License © 2026 EFIX, LLC.
