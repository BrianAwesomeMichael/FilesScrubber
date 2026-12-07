# Dumpé

A little gravedigger who digs through your drives every night and leaves a report of where your space went.

## Use it

Open **Dumpé** from the Start Menu. Your latest report opens in one window. Close the window to quit.

| Double-click | What it does |
|---|---|
| **Install-App.bat** | Builds and installs Dumpé on this PC. |
| **Publish Update.bat** | Builds and publishes the next version through MeditechUpdater. |
| **Copy To Dropbox.bat** | Copies the last build to `Dropbox\Builds\Dumpe\latest`. |
| **Install-Nightly-Scan.bat** | Sets up the midnight scan. You can also click **Set it up** in the sidebar. |
| **Open-Report.bat** | Opens the latest report in Dumpé. |
| **Run-Scan-Now.bat** | Scans now and opens the report when it’s ready. |

The nightly scan wakes the PC, stops by 5 AM, and sends a Windows notification when the report is ready. Click the notification to open Dumpé.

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

- Dumpé installs to `%LOCALAPPDATA%\Programs\Dumpe` for your Windows account. The app is `Dumpe.exe`.
- Version 0.2.0 brings `Reports\` and `config.json` over from the old install folder. If **Nightly scan is off** appears after upgrading, click **Set it up** to point the schedule at the new folder.
- Click the version in the sidebar to check for updates. Dumpé updates when the scan has finished and the window is minimized or has been idle for 20 minutes. The app log is `%LOCALAPPDATA%\Dumpe\app.log`.
- Builds go to `E:\build\Dumpe`. The installer is `Dumpe-Setup-<version>.exe`. Publishing requires the MeditechUpdater signing key and releases token.
