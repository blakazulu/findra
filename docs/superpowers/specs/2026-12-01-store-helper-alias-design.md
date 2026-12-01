# Store copy: start the name helper through an execution alias

Approved 2026-12-01.

## Why

On a Microsoft Store install the name helper never starts. The scheduled task starts
`findra.exe --names` by its absolute path under `C:\Program Files\WindowsApps\...`, and Windows
refuses to start an exe in a Store-signed package by path (0x80070005) unless the package
declares that exe as an execution alias. Findra's package declares none. Without the helper a
Store copy has no name search and reads nothing, because reading gets its file list from the
helper too.

Evidence: on the Store copy, `findra.exe` and `createdump.exe` are refused by path; in the
Store-signed App Installer package the aliased `winget.exe` and `WindowsPackageManagerServer.exe`
start by path and the unaliased `AppInstaller.exe` and `AuthenticationManager.exe` are refused;
sideloaded unsigned packages start by path either way. A sideloaded package started through its
alias by a `HighestAvailable` task ran at High integrity with Administrators enabled.

## Approaches

1. **Alias (chosen).** Declare `findra.exe` as an execution alias; inside a package the task
   starts `%LOCALAPPDATA%\Microsoft\WindowsApps\findra.exe`. Smallest change; name search on the
   Store copy works like the installer's.
2. Walk folders without elevation (the `WalkedVolume` way) in Store copies. No elevation at all,
   but a slow first build and new change-following work for system drives.
3. A Store build without name search. Does not work alone: reading depends on the helper.

## Accepted risk

The alias lives in the user's profile and any process running as the user can replace it. The
task runs it elevated at every sign-in, so malware running unelevated as the user could swap it
and gain administrator rights without a UAC prompt. The owner accepted this on 2026-12-01 for
the smaller fix. It is recorded in `docs/store.md` and `src/Findra/Startup/CLAUDE.md`.

## Design

- `packaging/store/Package.appxmanifest`: a `uap5:Extension` `windows.appExecutionAlias` on the
  Findra application with `<uap5:ExecutionAlias Alias="findra.exe" />`. `StorePackagingTests`
  checks it.
- `HelperTask.ExeForTask(running, packaged, localAppData)`: the alias path inside a package, the
  running exe outside one. Every registration (first run, Settings, the stale-task rewrite) and
  `NeedsRewriting` use it.
- Existing Store installs: the first start after the update sees the task naming the versioned
  folder, rewrites it to the alias (one UAC prompt). Later Store updates need no prompt because
  the alias path does not move.
- Side effect: `findra` becomes a terminal command on Store installs.

## Left to verify

The Store-signed case is proven only on a real Store install after the next submission:
`docs/end-to-end-checklist.md` gets that item.
