# Dumpé (FilesScrubber)

A little gravedigger who digs through your drives every night and leaves a report of where your space went.

## Use it

| Double-click | What it does |
|---|---|
| **Install-App.bat** | Builds the installer from this folder and installs Dumpé on this PC: Start Menu entry, tray icon by the clock, starts with Windows, and a notification when each nightly report is ready. |
| **Publish Update.bat** | Builds the next version and publishes it through MeditechUpdater. Every PC with Dumpé updates itself within about 6 hours. |
| **Copy To Dropbox.bat** | Copies the last build to `Dropbox\Builds\FilesScrubber\latest`. |
| **Install-Nightly-Scan.bat** | One-time setup (or tray menu: **Nightly scan is off**). Scans every night at midnight, wakes the PC, stops by 5 AM. |
| **Open-Report.bat** | Opens the latest report with working buttons, without the tray app. Keep its window open while you use the report. |
| **Run-Scan-Now.bat** | Scans right now instead of waiting for midnight (or tray menu: **Scan now**). |

These three run the installed copy when Dumpé is installed, so every scan lands in the same `Reports\`.

## In the report

- **Overview:** free space per drive, how much each drive lost since last night, quick wins.
- **Space map:** a WinDirStat-style block map. Click a drive's box on the Overview to open its map. Click a block to see what it is, double-click to zoom in, **Esc** to go back up. **Right-click** a block to open its folder in Explorer, move, recycle or delete the file or its folder, jump to any folder above it, or list its big sub-folders and files. Removed items turn dark on the map.
- **What grew:** folders that got bigger since the last scan, past week and past month. This tells you *when* and *where* space went.
- **Biggest folders / files:** sortable, filterable lists. *What it is* explains each item and how safe it is to remove. The files view also shows what was added this week and big files you haven't touched in years.
- **Temp & caches:** Windows, browser, Adobe, GPU, dev and Dropbox caches, crash dumps and Recycle Bins. **Clean** deletes only files older than a day.
- **Programs:** installed programs with their size and when you last ran them. Filter by "Not used lately".

Buttons: **📂** shows the item in Explorer. **Move** moves it to another drive and can leave a link so programs still work. **Recycle** sends it to the Recycle Bin. **Delete** removes it permanently. **Uninstall** starts the program's uninstaller.
Core Windows and user folders are blocked. Every action is written to `Reports\actions.log`.

## Settings: `config.json`

- `drives`: `"auto"` means all local drives, fullest first. Network drives are skipped. You can also give a list such as `["C:","D:"]`.
- `stopHour` / `maxHours`: when to give up (5 AM, or after 5 hours).
- `excludePaths`: folders to skip (for example a huge archive folder) so the scan finishes in time.
- `minFolderMB`: the smallest folder the report tracks.
- `unusedProgramDays`, `oldFileYears`, `recentDays`: what counts as "unused", "old" and "new".
- `moveTarget`: default destination for **Move**.

Reports, logs and history are saved in `Reports\`. The last 30 reports are kept.

## Installing and updates

- Installed copies live in `%LOCALAPPDATA%\Programs\FilesScrubber` (per user, no admin). `Reports\` and `config.json` there are kept across updates.
- New PCs install from http://192.168.1.201/Meditech/updates/apps/FilesScrubber/FilesScrubber-Setup.exe once a version is published.
- Updates come from MeditechUpdater (`app\FilesScrubber.csproj` compiles in its `MeditechUpdate.cs`). The tray app checks a minute after start and every 6 hours, and installs a new version when no scan is running and the report hasn't been opened for 20 minutes. The tray menu's **Version** line shows the status; click it to check now. Log: `%LOCALAPPDATA%\FilesScrubber\tray.log`.
- `lib\dumpe\` holds Dumpé's poses and the Fraunces heading font (SIL Open Font License, `OFL.txt`). Each report embeds them, so it looks the same opened from a file or from the tray.
- Builds happen in `E:\build\FilesScrubber` (`packaging\build-installer.ps1`), never in Dropbox. Publishing (`packaging\publish-update.ps1`) needs the signing key and releases token described in the MeditechUpdater README.
