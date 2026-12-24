# Changelog

All notable changes to Zelora Tune are documented here. The project follows [Semantic Versioning](https://semver.org/).

## [2.0.0.8] - 2026-12-24

### Fixed

- **CommandCenter reported "Zelora Tune is not running" while it was.** The control pipe closed for good after its first
  client, because the app had not granted itself the right to open a further instance. The pipe now stays open for as long
  as the app runs, its name never disappears between two clients, and if the name is taken at startup the app keeps
  trying instead of giving up.
- The "Allow control from CommandCenter" description no longer runs up against its switch.

## [2.0.0.7] - 2026-12-24

### Added

- **Control from CommandCenter.** A local named pipe (`ZeloraTune.Remote.v1`) lets the CommandCenter agent turn game
  mode and work mode on and off and run a quick boost, so the phone app can do it with one tap. The pipe is reachable
  only from this PC (network logons are denied), only by the signed-in user and SYSTEM, accepts just these three
  commands plus a status query, and answers with one JSON line. It refuses every command until
  Settings → Performance booster → "Allow control from CommandCenter" is turned on (off by default).

## [2.0.0.6] - 2026-12-24

### Added

- **Services page.** A new module lists every Windows service with its state, startup type and account, with search
  and views for running, third-party and Zelora Tune–added services. Services can be started, stopped and restarted;
  system and security services are never stopped and Microsoft services ask first.
- **Add a program as a Windows service.** Register a real service executable directly, or run a normal program
  through Zelora Tune's service host (installed copy only): the program runs hidden as Local System, is restarted
  with a growing pause if it exits, stops with the service (job object) and logs its output to
  `%ProgramData%\ZeloraTune\ServiceLogs`. Startup type, description, restart-on-failure and "start now" are set in the
  form, and a program that standard users could replace is flagged before it is registered. Only services added with
  Zelora Tune can be removed, and updates stop and restart hosted services; uninstalling removes them.

### Changed

- **Game mode** pauses more idle services (diagnostics, remote registry, scanners, wallet/SMS/sensor services, browser
  and vendor updaters) and holds the stopped services Disabled for the session so triggers cannot start them again.
  Their original startup types are journaled and restored when game mode ends, or on the next launch after a crash.

## [2.0.0.5] - 2026-12-22

### Added

- **Window transparency.** Settings › General has a "Window transparency" switch and an opacity bar (40–100 %,
  default 80 %). It makes the window background see-through on its own, even when Windows' transparency effects are
  turned off, and replaces the glass effect while it is on. It is off by default.

### Changed

- **The app is now called "Zelora Tune".** The "with AI" suffix is gone from the window, tray, Start menu and desktop
  shortcuts, "Apps & features", reports and the download files (`ZeloraTune-<version>-win-x64.exe`). Updating
  replaces the old "Zelora Tune with AI" shortcuts; the program folder and settings stay where they were.
- **System health gauge colors.** The health score uses the same levels as the other gauges: green for Good, yellow
  for Fair, red for Poor.
- **System theme surfaces.** The System theme uses Windows' own neutral grays (#202020 dark, #F3F3F3 light) behind
  the Windows accent color.
- A disabled slider stays visible (dimmed) on every theme.

## [2.0.0.4] - 2026-12-22

### Added

- **GPU gauge.** The Dashboard shows the graphics card's load next to CPU, memory and disk, with its name and a
  history line. The load is the busiest GPU engine, the way Task Manager reports it; when Windows exposes no GPU
  counters the gauge says so.

### Changed

- **Gauges show the level by color.** The CPU, memory, disk and GPU gauges are green when the load is fine, yellow
  when it gets high and red when it is critical, in every theme: CPU, memory and GPU turn yellow from 70 % and disk
  from 80 %, and all of them turn red from 90 %. The system health score keeps the theme's accent.

## [2.0.0.3] - 2026-12-22

### Changed

- **Clearer Dashboard.** System health is the one featured panel at the top, full width, with a larger score and its
  suggestions. CPU, memory, disk and start-up/uptime sit below it in one compact row, and the reference panels
  (drives, disk health, temperatures, network, cleanup summary, hardware, security) follow under "System details".
- **Calmer window background.** The colored glows behind the window are gone; the theme's colors stay in the accent.
- **Borderless cards.** Cards no longer have an outline; they stand apart from the window by their surface tone and a
  soft shadow.

## [2.0.0.2] - 2026-12-21

### Added

- **Sort the startup list.** Speed & Startup → Startup has clickable column headers above the list: Status, Name
  and Impact. Click one to sort by it, click it again to flip the direction: enabled first or disabled first, A → Z
  or Z → A, high impact first or low impact first. The active header shows the current direction. Rows that tie
  (same status or impact) stay in name order, and switching an app on or off does not make the list jump.

### Changed

- **Square corners.** Cards, buttons, inputs, menus, dialogs, badges and the storage treemap have square corners.
- **Cards lift on hover.** Pointing at a card raises it slightly and casts a soft shadow.
- **New tray menu.** The right-click menu of the tray icon has a stripe in the theme's accent gradient on the left
  and the links on the right, over a faint wash of the theme's colors; both follow the selected theme. The logo
  header opens the app, in place of the separate "Open" row.

## [2.0.0.1] - 2026-12-21

### Changed

- **The System theme follows the Windows accent color.** Pick a color in Windows Settings → Personalization →
  Colors → Accent color, and the app's selected items, buttons, switches, badges, glow and CPU gauge change to it
  at once, without a restart. Backgrounds stay the app's own light or dark colors, following Windows' mode. On bright
  accents (yellow, light green) buttons and badges use a deeper shade so text stays readable. The other themes do
  not change.

## [2.0.0.0] - 2026-12-21

### Changed

- **New look.** New app logo and icon. The default themes (System, Light, Dark) take their colors from the logo:
  blue and violet for the accent, and cyan, magenta and green for charts, gauges and highlights.
- **New module icons.** Every module in the sidebar and on its page title has a new, colored icon.
- **Compact settings.** Settings now lists its sections on the left and shows one section at a time, with tighter rows.
- **About has its own page.** About moved out of Settings into its own button at the bottom of the sidebar. It shows
  the version, updates, installation, license and the list of features.
- The setup window uses the new logo in place of the old banner picture.

## [1.7.0.4] - 2026-12-21

### Changed

- **Updating closes and reopens the running app.** The setup screen ("Update"), a silent `--install` and the in-app
  GitHub update now close every running copy of the installed app: the window, the tray icon, copies in other users'
  sessions and a running scheduled cleanup. Each copy is first asked to exit the way the tray's "Exit" does, so game or
  work mode restores the services it stopped and unsaved settings are written. A copy still running after 30 seconds
  is ended. The new version opens when the update is done. Before, the setup screen asked you to close the app yourself,
  and an in-app update failed silently while another copy was open. The exit request is specific to the installed
  executable's path, so a portable copy elsewhere is left alone. Only administrators can send it.

## [1.7.0.3] - 2026-12-21

### Security

- **Per-user data moved into the admin-only folder.** The installed copy kept its settings, cleanup history, restart
  reasons and disabled-service list in `%APPDATA%\ZeloraTune`, a folder the user's non-elevated processes can write.
  Because the app runs with administrator rights, its writes there (temporary file, atomic replace, preserved copies of
  corrupt or newer settings) could be redirected with junctions or object-manager links into an arbitrary file write as
  administrator, and what it read back was attacker-controlled. The data now lives in
  `%ProgramData%\ZeloraTune\Users\<SID>` (Administrators and SYSTEM only). Existing files are copied over once, opened
  without following links (hard links refused, 4 MB limit); the old folder is never written to.
- **Game and work mode cannot be used to stop security software.** The service lists come from settings; whatever they
  contain, the app now also refuses Defender for Endpoint, Security Center, System Guard, credential, Group Policy,
  BitLocker, Windows Hello, Sysmon and core broker services, and every service Windows starts as a protected
  (anti-malware) process — this covers third-party antivirus and EDR products. Lists carried over from the old settings
  file are dropped, so the defaults apply until you choose again.
- **Translation overrides are trusted only from the admin-only folder.** Partial `{culture}.json` files that override
  the bundled texts — including confirmation dialogs — are read from the protected per-user folder
  (`…\Users\<SID>\Locales`) instead of `%APPDATA%`, so a non-elevated process can no longer rewrite what a warning says.

### Added

- **Updates from GitHub.** Settings → About shows the update status with "Check for updates" and "Update"; a quiet check
  runs 20 seconds after start (can be switched off: Settings → General → "Check for updates automatically"). The
  installed copy downloads the executable for its architecture from this project's GitHub release into the admin-only
  folder, installs it only when its size and SHA-256 match the release's `SHA256SUMS.txt`, then closes, updates in place
  and reopens. Only HTTPS downloads from this repository's release URLs are accepted; nothing is installed without
  asking. A portable copy opens the release page instead.
- `build/publish.ps1` writes `SHA256SUMS.txt` next to the executables.

## [1.7.0.2] - 2026-10-24

### Changed

- **Disk Doctor: salvage and repair right on the scan tab.** After a scan, a "Problem areas" list under the sector map
  shows every bad, degraded and slow area (worst first) with a "Salvage" button per row (finds the file stored there and
  copies its readable data elsewhere) and a "Repair bad sectors" button for all of them (chkdsk /r on the volume that holds
  them, progress and result shown in place; hard disks only). The selected cell has a "Repair this area" button too.
  Areas fixed by a completed repair turn cyan on the map.
- **Disk Doctor remembers every disk.** Scan results, the sector map, problem areas, S.M.A.R.T. data and the speed test
  are kept per disk: switching to another disk and back shows them again (S.M.A.R.T. is not read twice).
- **Scans go on in the background.** The disk list stays usable during a scan; another disk can be opened and scanned
  at the same time, and the list shows "scanning 42 %" / "scanned" next to each disk. Cancel stops only the disk on screen.

### Added

- **Disk Doctor speed test** on the Health tab: sequential read/write and 4K random read/write (MB/s and IOPS) with a
  temporary 256 MB / 1 GB / 4 GB file on the chosen volume, bypassing the Windows cache (`NO_BUFFERING` +
  `WRITE_THROUGH`). The file is opened delete-on-close, so it is removed even when the test is cancelled; the test does
  not start without enough free space. Results are included in the HTML/PDF/JSON report.

### Fixed

- The scan progress shown on screen could stay behind when a scan paused on a slow area (redraws are throttled; the
  last update is now always shown shortly after).

## [1.7.0.1] - 2026-10-24

### Changed

- **System drive space warning at 10 %**: the health score reports the system drive as low on space below 10 % free
  (was 20 %) and as critical below 5 % (was 10 %).

### Fixed

- **Disk Doctor closed the app when a scan started**: the sector map was drawn while most cells were still unread
  (empty) and failed on them. Unread cells are now drawn as "not read yet"; a test draws a partly scanned map.

## [1.7.0] - 2026-10-24

### Added

- **Disk Doctor** (sidebar, under Storage) for every physical disk:
  - **Health & S.M.A.R.T.**: ATA attributes with current/worst/threshold/raw values and a plain-language explanation
    of 32 common attributes, the NVMe health log (temperature, endurance used, data written/read, spare, unsafe
    shutdowns, media errors), Windows' own health status, the volumes' dirty bit and an overall verdict with findings.
    Temperature warnings above 55 °C (hard disks) and 70 °C (SSD/NVMe).
  - **Surface scan**: the physical disk is read with `FILE_FLAG_NO_BUFFERING` (cache bypassed), sampled (minutes) or
    every sector (hours), and drawn live on a sector map of up to 2,500 cells colored by read response — optimal
    (< 50 ms), slow (50–150 ms), degraded (> 150 ms), bad (read failed, pulsing). A failed read is retried sector by
    sector to log the exact unreadable LBAs. Live read speed with a sparkline, temperature, LBA counter, elapsed time
    and ETA. Clicking a cell shows its LBA range, byte offset, latency and — on NTFS — the file stored there
    (`FSCTL_LOOKUP_STREAM_FROM_CLUSTER`).
  - **Data salvage**: copies every readable byte of a damaged file to another folder (several passes, sector by sector
    around errors; unreadable sectors are zero-filled and listed). The source is only read.
  - **Repair & file system**: `chkdsk /scan` online on any drive, with live output; bad sector repair (`chkdsk /r`) on
    hard disks only — scheduled for the next start for the Windows volume (like chkdsk does, cancellable) with the
    restart prompt. Write-based repair is locked on SSD/NVMe to avoid needless flash wear. Zelora Tune never writes raw
    sectors: remapping happens when the file system rewrites the bad area.
  - **Diagnostic report** as HTML (with the sector map), PDF and JSON.
- **Restart prompt after system-wide changes** (previously listed under 1.6.1, now released with 1.7.0).

## [1.6.1] - 2026-10-24

### Added

- **Restart prompt after system-wide changes**: a "Restart needed" banner above every page, with the reasons, when a
  change only takes full effect after a restart — debloat tweaks that set policies or services (telemetry, sponsored
  apps, Copilot, Recall, widgets, Cortana, OneDrive) and hidden startup services switched off, files the junk cleaner or
  force uninstall delete at the next restart, uninstallers that ask for a restart (exit code 3010/1641), services removed
  by force uninstall and restored backups that contain services. "Restart now" asks first, then restarts after a
  30-second countdown that can still be cancelled (`shutdown /r` / `shutdown /a`); "Later" hides it until the next such
  change. The request survives closing the app and clears itself once the computer has restarted.
- Debloat tweaks that need a restart say so under their description.

## [1.6.0] - 2026-10-22

### Added

- **Debloater & Privacy page** (sidebar, between Speed & startup and Uninstaller) with five tabs:
  - **Pre-installed apps**: removable Store apps from a fixed catalog, marked "safe to remove" or "Windows ecosystem".
    Removal is for the current user, optionally also stops Windows installing them for new accounts, takes a restore
    point first and offers "Open in Store" to reinstall. The Store, App Installer (winget), VCLibs, UI.Xaml, .NET and
    Windows App Runtime frameworks are hard-locked: never listed and refused even if passed in.
  - **Telemetry, tracking & ads**, **AI, widgets & annoyances**, **UI & performance**: 24 tweaks (telemetry services
    and tasks, advertising ID, Bing in Start, lock screen tips, suggestions, error reporting, sponsored app installs,
    Copilot, Recall, widgets, Cortana, OneDrive, classic context menu, file extensions, hidden files, This PC,
    Game DVR, mouse acceleration, Ultimate Performance plan, hibernation, SysMain, search indexing). Every tweak reads
    its live state (registry, service start type, task, power plan) — applied, Windows default, partly applied or not
    on this Windows version — shows a Safe / Moderate / Advanced badge and its side effect, and reverts to the Windows
    default it documents. Switches are pending changes; "Apply changes" applies and reverts them together after a
    restore point and a backup of every registry key and service they modify (restorable from Backups).
  - **Hidden startup items**: third-party services that start with Windows and boot/logon scheduled tasks, which Task
    Manager's Startup list does not show. Switching a service off sets it to manual start.
  - Presets (Safe / Recommended, Gaming & low latency, Strict / Minimalist) only flip switches (Strict also ticks the
    safe-to-remove apps); nothing changes until the user confirms.
  - "Restart Explorer" after UI tweaks: Explorer is restarted with the user's normal rights, never elevated.

### Changed

- **Speed & startup lists exactly what Task Manager's Startup apps shows**: Run keys, Startup folders and — new —
  Store app startup tasks. Services and scheduled tasks moved to the Debloater page's Hidden startup items tab.
- Microsoft apps installed like any other (OneDrive, Edge, Store apps) are no longer hidden as Windows components;
  only Microsoft programs in the Windows folder are.

### Fixed

- **Store apps kept starting after being switched off**: e.g. the ChatGPT desktop app starts through its Store startup
  task, which the startup page did not list; a service whose display name is "ChatGPT" (the Codex sandbox service)
  was shown instead, so switching it off changed nothing. Store startup tasks are now listed and switched like
  Settings and Task Manager do, and service rows name the service.
- **OneDrive missing from the startup list** while Task Manager showed it enabled (it was hidden as a Microsoft
  component).

## [1.5.0.2] - 2026-10-22

### Fixed

- **Game mode could not be switched on**: closing background apps called `user32!PostMessage`, which does not exist
  (the export is `PostMessageW`), so turning game mode on failed with "Unable to find an entry point". A new test checks
  every native import against the real DLL exports.

## [1.5.0.1] - 2026-10-19

### Fixed

- **Filter bar overlap**: in a narrow column (e.g. the duplicate finder on a 1280-pixel-wide window) the search box was
  squeezed under the Filters button. The bar now puts the search box on its own row there and the controls below it.

## [1.5.0] - 2026-10-19

### Added

- **Filtering and sorting on every list the user chooses from**: Smart cleanup (all four tabs), duplicate groups, junk
  categories, registry issues, large files, startup entries, installed apps, leftovers, the force-uninstall review and
  backups. Depending on the list: multi-word search (accent-insensitive, "fotograf" finds "fotoğraf"), size range
  (KB/MB/GB), date presets or a custom range, chips (reason, risk, file type, hive, confidence, impact, location…),
  ticked / not ticked, sort field and direction. A counter shows "12 / 340 shown"; one click clears everything. Select
  all / none act on what is shown.
- **Smart cleanup criteria are now the user's**: installer, archive, partial-download, large-file and build-output
  ages and sizes, picture similarity, blur and screenshot thresholds — on the page and in Settings. Every forgotten
  file shows the rule it matched next to its own age ("unused for 212 days · rule: 90+ days in Downloads"). A
  Downloads folder moved to another drive or into OneDrive is recognized.
- **Full installation folder**: installing now lays out the complete application (ZeloraTune.exe, its assemblies and
  native libraries, translations, license texts) in Program Files instead of copying the single executable; updates
  replace it in place and remove only files an earlier version installed (`install.manifest`). The downloaded
  executable stays a single portable file. Release builds: `build/publish.ps1`.
- **Exit full screen**: Esc and F11 leave full screen (F11 also enters it), a button appears where the caption buttons
  were, and the window never comes back from the tray in full screen.

### Fixed

- **Registry cleaner removed entries the user had unticked** when they sat inside a ticked key (deleting a key deletes
  everything in it). Such keys are now kept and reported; unticking a category also unticks the issues already found
  in it, and the confirmation says how many ticked issues are not visible right now.
- **Startup manager "access denied"**: scheduled tasks are switched through the Task Scheduler API (schtasks re-registered
  the whole task and was refused for tasks running as another account); services whose Service Control Manager entry
  refuses changes get their start type set in the registry. Entries protected by their own software (e.g. antivirus
  self-protection) are marked "Protected" with an explanation instead of failing.

## [1.4.0] - 2026-10-19

### Added

- **Recycle Bin** in the junk cleaner: its size on every drive, emptied through the shell (like Explorer's "Empty
  Recycle Bin"), never file by file — the `$Recycle.Bin` folders stay protected for every other deletion. Not
  pre-selected: these are the user's own deletions.
- **Many more browsers**: Chrome Beta/Dev/Canary, Chromium, Edge Beta/Dev/Canary, Brave Beta/Nightly, Vivaldi,
  Yandex, Naver Whale, Cốc Cốc, Epic, Comodo Dragon, Cent Browser, Iridium, Slimjet, 360 Chrome, Thorium,
  Avast/AVG/CCleaner Secure Browser, Torch, Sidekick; Opera, Opera GX, Opera Air, Opera Beta/Developer; Firefox,
  Waterfox, LibreWolf, Floorp, Zen, Pale Moon, SeaMonkey, Mercury; and the Internet Explorer / legacy Edge cache.

### Fixed

- **Opera GX (and current Opera versions) were not detected**: they keep their profile in a `Default` sub-folder
  (and side-panel profiles in `_side_profiles`); only the old layout was recognized.
- Opera's code and GPU caches live in the roaming profile and were never cleaned; caches are now collected from both
  the roaming and the local profile folders, plus Opera's browser-wide `Cache` and `System Cache`.

## [1.3.0] - 2026-10-19

### Added

- **Registry Cleaner** page: finds registry entries left by removed programs that point at files, folders or programs
  that no longer exist — missing shared DLLs, obsolete "Apps & features" entries, App Paths, startup entries, Explorer's
  program name cache, Windows Installer folders, firewall rules, and (advanced, not pre-selected) file types, COM
  classes and services. Each entry shows the key's contents before it is fixed; fixing creates a restore point,
  backs everything up and can be undone from the Backups page. Only references that are certainly broken on a local
  fixed drive are reported (network/removable drives, access-denied and relative paths are never judged; 32-bit
  registry entries are resolved like a 32-bit program would; system components in the Windows folder are skipped).
- **Force uninstall wizard** for programs whose uninstaller is missing or fails: optionally runs the program's own
  uninstaller, then a deep analysis (registration, Windows Installer records, registry keys and values — App Paths,
  file types, context-menu commands, COM classes, Run entries, shared DLLs —, files, services, scheduled tasks,
  firewall rules, Store app data, running processes). A **registry review screen** lists every key and value with
  its contents; files and other items have their own tabs. Removal ends the processes, backs everything up and
  deletes it; locked files can be deleted at the next restart.

### Security

- **Registry protection policy**: hive roots, structural keys (Software, Classes, CLSID, Run, Uninstall, App Paths…)
  and sealed system trees (SYSTEM, SAM, SECURITY, Windows NT, Policies, Cryptography…) can never be deleted by any
  module, whatever the user's settings — in every spelling and registry view (HKCR, HKU\SID, WOW6432Node).

## [1.2.1] - 2026-10-19

### Fixed

- **Game mode** did almost nothing on many PCs: its default list only knew a few apps. It now also closes messengers
  (WhatsApp, Telegram, Signal…), Phone Link and nearby sharing, widgets, remote-access windows and more updater tray
  apps, and stops more background services (printing, link tracking, media sharing, updaters, diagnostics). Voice
  chat, browsers and gaming-gear software stay open.
- Store (MSIX) apps closed by game mode are now started again through the shell when it ends.
- Services are stopped and restarted in parallel, so switching game mode takes seconds instead of up to a minute; a
  service that is slow to stop is still restarted afterwards.
- The game mode switch no longer jumps back while it is working, and any error is shown on the card.
- Smart cleanup no longer offers screenshots of the same app as "similar photos" or as "blurry photos".

### Added

- Website screenshot set (`ZELORA_SCREENSHOTS=<folder> dotnet test`): every screen in Turkish and English and the
  dashboard in every theme, at 2× resolution, with fictional demo data.

## [1.2.0] - 2026-10-18

### Added

- **Smart cleanup** page, powered by on-device image analysis — nothing is uploaded, no model is downloaded:
  - **Similar photos:** bursts, resized and lightly edited copies are grouped (perceptual hash); the sharpest, largest
    shot is marked "Best" and always kept.
  - **Blurry photos** (Laplacian variance) and **screenshots** (name, folder, screen resolution, camera data,
    image structure), each with a confidence.
  - **Forgotten files:** old installers and archives in downloads, unfinished downloads, "(1)" copies, large unused
    files, build folders of projects untouched for months.
  - Nothing is marked automatically; "Mark suggestions" works per tab, removal asks first and always uses the
    Recycle Bin. Cleanups appear in the dashboard history.
- Smart cleanup is also in the tray menu and on the About page.

### Changed

- The application is now called **Zelora Tune with AI** (window, tray, setup, shortcuts, "Apps & features"). The
  executable, the program folder and the data folders keep their names, so an existing installation updates in place
  and keeps its settings; the old "Zelora Tune" shortcuts are replaced.

## [1.1.5] - 2026-10-18

### Added

- **Health score (0–100)** on the dashboard: free space, reclaimable junk, start-up load, boot time, drive health,
  security (antivirus, firewall, UAC, pending restart, update age), uptime and maintenance. Every lost point is listed
  with a **Fix** button that opens the right page.
- **Drive health (S.M.A.R.T.):** status, SSD life remaining, temperature, power-on hours and uncorrected errors.
- **Start-up & uptime:** last boot duration with a chart of recent boots, uptime and a restart hint.
- **Temperatures:** graphics card (NVIDIA, via the driver's NVML), drives and ACPI thermal zones — only sources Windows
  exposes without kernel drivers; missing sensors are stated plainly.
- **Network:** live download/upload rates with charts, connection type, IP address and link speed.
- **Hardware & system:** device, processor, graphics card(s) with VRAM and driver, memory (slots, speed), motherboard,
  BIOS, Windows version.
- **Security summary:** antivirus, firewall, UAC, Secure Boot, Windows Update, last restore point.
- **Cleanup summary:** total space reclaimed and recent cleanups.

### Fixed

- The junk cleaner now notices browsers and profiles installed while the app is running.

## [1.1.1] - 2026-10-18

### Added

- **Themes:** five designed color themes besides System/Light/Dark — Sunset Ocean (orange · ocean blue · gray),
  Forest, Neon Night, Sakura and Nordic — chosen from a swatch gallery in Settings and applied instantly.
- **Setup screen:** choose the language (the screen switches at once), the installation folder (default Program
  Files; other folders are locked down like Program Files) and the theme the app starts with, previewed live.
  `--install-dir=<folder>`, `--language=<culture|system>` and `--theme=<name>` for scripted use.
- **Tray menu:** opens every page and Settings directly, and is drawn by the app so it follows the selected theme.

### Changed

- Reopening the window from the tray (or starting the app again) always shows the dashboard.

### Fixed

- Choosing "system language" after another language now really switches back to the Windows display language.

## [1.1.0] - 2026-10-18

### Changed

- The application is now called **Zelora Tune** everywhere: `ZeloraTune.exe`, `%APPDATA%\ZeloraTune`,
  `%ProgramData%\ZeloraTune`, the `ZeloraTune` Task Scheduler folder and the source projects (`ZeloraTune.*`).
- **One executable for everything.** The first start of a downloaded `ZeloraTune.exe` asks whether to install it
  (Program Files, Start menu, "Apps & features", optional desktop shortcut) or run it portable (settings in
  `ZeloraTune.Data` next to the exe). Running a newer exe offers to update the installed copy. Scripted use:
  `--install [--desktop-shortcut]`, `--portable`, `--uninstall [--quiet]`. Translations and license texts are
  embedded; nothing ships next to the exe.
- **Game mode** moved to Settings as a one-click switch. Besides stopping non-essential services it now closes
  unimportant background apps (cloud sync, chat, updaters; editable list) and starts them again — with the user's
  normal rights and their original command line — when game mode is switched off, the app exits, or at the next
  launch after a crash. Work mode stays on the Speed & Startup page.
- Settings → About tab with the new logo, feature overview, version, installation type and license information.
- New logo and application icon.
- Startup checks the real requirement (Windows 10 2004+) and explains it in the UI language; the .NET runtime and
  graphics libraries are inside the executable, so nothing has to be downloaded.

### Security

The app always runs elevated, so anything a non-elevated process can change must never be trusted:

- Quarantine backups, the boost journal and temporary task definitions moved from the user profile to an admin-only
  folder (`%ProgramData%\ZeloraTune`, ownership verified at startup, fail-closed). Previously a non-elevated
  process could tamper with a backup and have it "restored" with admin rights, or get any service started.
- The single-file runtime no longer unpacks native libraries into `%TEMP%` (DLL planting): the executable
  restarts itself with the extraction folder inside the admin-only folder before any native code loads.
- Uninstall commands from per-user registrations (HKCU) and uninstallers stored in user-writable folders run with
  the user's normal rights instead of admin rights.
- Scheduled cleanup and launch at sign-in (which start the app elevated without a prompt) are only registered for
  an executable in an admin-protected location, i.e. the installed copy.
- Shredding refuses hard links and symbolic links, checked on the opened handle, so it can never overwrite the
  contents of another file.
- Task Scheduler XML is no longer written to `%TEMP%` between creation and import.

## [1.0.3] - 2026-10-18

### Added

- About page in Settings with the new logo.

## [1.0.1] - 2026-10-18

### Changed

- The application was renamed to **Sero Cleaner** (`SeroCleaner.exe`).
- Copyright holder: Sero Yazılım.
- New filled vector icons for Storage, Junk Cleaner, Duplicate Finder, Speed & Startup, Uninstaller and Settings
  (sidebar and dashboard), sharp at every DPI.
- On first launch the UI language follows the Windows display language (previously the OS install language);
  Turkish is used when the display language is not one of the five supported languages.
- Release packages are a single compressed `ZeloraTune.exe` without debug symbols or XML documentation.

## [1.0.0] - 2026-10-18

First public release for Windows 10 (2004+) and Windows 11, x64 and ARM64.

### Added

- **Dashboard:** live CPU, memory and disk gauges with history, drive overview, last cleanup,
  quick scan and boost actions.
- **Storage optimizer:** parallel folder analysis with treemap, folder table, large files and small-file clusters;
  SSD/HDD detection with TRIM or defragmentation and fragmentation analysis.
- **Junk cleaner:** system, browser (per profile), application and developer cache categories with risk levels;
  saved passwords and bookmarks protected by default; locked-file handling (skip, close owner, delete on reboot).
- **Duplicate finder:** three-stage hash pipeline (xxHash64 → xxHash128 / BLAKE3 / SHA-256), hard-link aware,
  smart selection rules, image preview; recycle bin, permanent, shred or move-to-folder removal.
- **Speed & startup:** startup manager for Run keys, Startup folders, scheduled tasks and services with impact
  estimates; memory booster; Game and Work modes with crash-safe service recovery.
- **Uninstaller:** desktop (Win32/MSI) and Store apps, batch and silent uninstall, force removal, leftover scan
  with confidence levels.
- **Safety engine:** quarantine vault with one-click restore and retention, automatic restore points before
  risky changes, protected system locations and user exclusions.
- **Backups & restore page:** quarantined backups and Windows restore points.
- **Automation:** scheduled and low-disk-space cleanups through Task Scheduler (`--scheduled-clean`,
  `--low-disk-check`), launch at sign-in, tray mode.
- **Settings:** eight sections with auto-save, import/export and reset.
- **Localization:** Turkish (primary), English, German, French and Italian, switchable live; user overrides from
  `%APPDATA%\ZeloraTune\Locales`.
- Apache License 2.0 with third-party notices shown in Settings → About.
