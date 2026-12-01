# Publishing Findra to the Microsoft Store

> **Status: published.** Findra is listed at https://apps.microsoft.com/detail/9p78z9kt48pr
> (Store ID `9P78Z9KT48PR`, publisher Liraz Shaka Amir), with a release date of 30 September 2026,
> 11:53 UTC, after submission 1 failed certification on scaling (5b) and was resubmitted.
> `allowElevation` was accepted. The README, the front page and the install page link the
> listing. From here each release reaches the Store through the routine in "Updating the Store
> copy" below; the listing can trail the releases page.

## The decision

Recorded 22 September 2026, the day the packaging was prepared.

**Findra will be published to the Microsoft Store.** The Store is the shelf Windows users
trust by default, it handles updates itself, and a listing there is the third distribution
channel beside the installer on the releases page and the winget catalogue - not a replacement
for either.

**As MSIX, not as the EXE installer.** The Store takes both. The EXE route requires an
Authenticode certificate, because the Store does not re-sign EXE/MSI installers; Findra is
unsigned today and its signing story (SignPath) is not arranged. MSIX packages are re-signed
by Microsoft after certification, so the unsigned artefact this repository honestly produces
is exactly what the MSIX route accepts. One caveat that follows: the MSIX build and the
installer build are two artefacts of one release, and the Store copy is updated through the
Store, never by the in-app update check.

**The one declared risk is accepted.** `allowElevation` is a restricted capability, and the
Store's review can refuse it. It is declared anyway, because without it the packaged app
cannot raise the single UAC prompt that registers the names-helper task, and a Findra without
name search is not Findra. The justification argues the architecture Microsoft's own guidance
recommends (unelevated UI, one small elevated helper), and if review refuses anyway, the
fallback is a Store build with name search disabled - recorded in the risk section below, not
decided in advance of an actual refusal.

**Registration is free.** Individual developer accounts carry no registration fee since
September 2025. The account is personal (an individual account can never become a company
account later), and identity verification is a government ID plus a selfie.

## Why MSIX and not the EXE

The Store takes two shapes of desktop app: an MSIX package, or a classic EXE/MSI installer.
The EXE route was considered and rejected on one fact: the Store does not re-sign EXE/MSI
installers, so that route requires an Authenticode certificate Findra does not have. MSIX
packages are re-signed by Microsoft after certification, so the unsigned artefact this
repository can honestly produce is exactly what the MSIX route wants.
(Source: https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements)

## What the repository now contains

- `packaging/store/Package.appxmanifest` - the package definition. Desktop bridge
  (`Windows.FullTrustApplication`, mediumIL), the Store tiles under `packaging/store/Assets`,
  a `windows.startupTask` for the sign-in autostart, and two restricted capabilities:
  `runFullTrust` and `allowElevation`.
- `packaging/store/Assets/` - the seven tile images the manifest names, drawn by
  `build/Make-Icon.mjs` from the same geometry as every other copy of the mark.
- `build/Make-Msix.ps1` - packs one architecture (`-Rid win-x64|win-arm64`) or bundles the two
  (`-Bundle`). Refuses to run while the identity placeholders survive.
- `.github/workflows/store.yml` - builds, tests, packs both architectures and bundles, on
  `workflow_dispatch` only. A person starts it, same rule as the winget catalogue.

## The steps, in order

### 1. Developer account: ALREADY EXISTS

The Microsoft account liraz1234@hotmail.com already holds an active developer account - it
publishes Scalpel PDF today. No registration, no ID verification, no fee. The account-level
identity values are already in the manifest:

- Package/Identity/Publisher: `CN=8B3919EF-5B9D-4935-A322-FC9435A969F6`
- Package/Properties/PublisherDisplayName: `Liraz Shaka Amir`

The steps below are kept for the record; the account they describe creating is this one.

### 1a. (record) Developer account (free)

Registration is free for individuals since September 2025 - no fee for either account type.
(Sources: https://learn.microsoft.com/en-us/windows/apps/publish/partner-center/open-a-developer-account ,
https://blogs.windows.com/windowsdeveloper/2025/09/10/free-developer-registration-for-individual-developers-on-microsoft-store/)

1. Go to https://storedeveloper.microsoft.com and click **Get started for free**.
2. Choose **Individual developer**. (An individual account cannot later be converted to a
   company account - that requires a new registration.)
3. Sign in with a Microsoft account, or create one.
4. Identity verification: a government-issued ID and a selfie, captured on a phone, in good
   light, from the original document.
5. Complete the profile details.
6. Continue to the Partner Center dashboard. If the Apps & Games tile does not appear
   immediately, wait about five minutes and refresh.

### 2. Reserve the name

In Partner Center: Apps and Games > New app > MSIX or PWA app, and reserve the name **Findra**.
Reservation is what mints the package identity.

### 3. Copy the identity values into the manifest

Partner Center > the app > Product management > App identity shows three values:

- **Package/Identity/Name** (e.g. `12345YourName.Findra`)
- **Package/Identity/Publisher** (a `CN=...` string)
- **Package/Properties/PublisherDisplayName**

Done 2026-09-22: "Findra" reserved; Name is `LirazShakaAmir.Findra`, PFN
`LirazShakaAmir.Findra_6wbaw9fmp3y9t`, Store ID `9P78Z9KT48PR`. All three values are final
in the manifest; `build/Make-Msix.ps1` refuses to pack while any placeholder survives, and
none do.

### 4. Build the bundle

Actions > store > Run workflow. The artefact `store-msixbundle` holds
`findra_<version>.msixbundle` (x64 + arm64, unsigned - Microsoft re-signs after certification).

### 5. The submission

Apps and Games > Findra > Start submission. What each page needs:

| Page | What to put |
|---|---|
| Pricing and availability | Free, all markets, public audience. |
| Properties | Category: **Productivity**. Privacy policy URL: `https://findra-search.netlify.app/privacy`. Website: `https://findra-search.netlify.app/`. Support contact: the GitHub issues URL. |
| Age ratings | The IARC questionnaire; nothing in Findra pushes it above the lowest band. |
| Packages | Upload the `.msixbundle` from step 4. |
| Store listing | The text below. Screenshots: at least one is required, four or more recommended, PNG at 1366x768 or larger for Desktop, up to 10. The four in `packaging/store/listing/` are exactly 1366x768. Store logos: the 1:1 app tile icon at 300x300 (`packaging/store/listing/AppTileIcon300.png`) is strongly recommended - without it the Store falls back to the package icon. (Source: https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/screenshots-and-images) |
| Submission options | The **restricted capability justification** for `allowElevation` - text below. Notes for certification: the app registers one elevated scheduled task after one UAC prompt; everything else runs as the user. |

(Source for the checklist: https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/create-app-submission)

### 5a. Submission 1 state (22 September 2026)

Saved in Partner Center, submission id `1152921505701952194`:

| Page | State |
|---|---|
| Pricing and availability | **Complete.** Free (USD 0), all 240 markets incl. future markets, public audience, discoverable, publish as soon as it passes certification, no trial. |
| Properties | **Complete.** Category Productivity (secondary: Utilities > tools). Privacy: "Yes, my product uses personal information" with `https://findra-search.netlify.app/privacy`. Website `https://findra-search.netlify.app/`, support contact the GitHub issues URL. |
| Age ratings | **Complete.** IARC questionnaire, every content question answered No; generated ESRB Everyone / PEGI 3 (lowest band). IARC Terms of Use acknowledged. |
| Store listing (en-US) | **Complete.** Description, short description, the six product features, copyright, license-terms URL and keywords exactly as in the text below; "What's new" left blank for the first submission. Four Desktop screenshots (1366x768 PNG from `packaging/store/listing/`) uploaded in the order firstrun, results, advanced, settings, each with its one-line caption from this page. Store logos filled: 1:1 app tile icon 300x300 (`AppTileIcon300.png`), 1:1 box art 1080x1080 and 9:16 poster art 720x1080 (both drawn by Make-Icon.mjs from the same mark geometry). |
| Submission options | **Complete.** Publishing hold left at the default (publish when certified). Notes for certification filled - for MSIX products the field lives on the product-level Additional Testing Information page, not in the submission's Submission options section. The restricted-capability justification for `allowElevation` (text below) was pasted into the Restricted capabilities field that appeared in Submission options after the package upload. |
| Packages | **Complete.** `findra_0.3.1.0.msixbundle` (275.9 MB, shown as v2026.922.1406.0 Neutral) uploaded by the owner in his own browser on 22 September 2026 - it exceeded the 25 MB upload cap of the automation browser bridge. Device families: only Windows 10/11 Desktop checked, plus the default "future device families" box. Package validation passed. |

What remains before release: the owner reviews the submission and clicks Submit.
Submit was deliberately not clicked during the fill.

### 5b. Certification 1: failed on scaling (25 September 2026)

Submission 1 (0.3.1) came back with one finding, **10.1.2.10 Functionality**: "Products must be
fully accessible on devices using common resolution scaling values", observed on a Lenovo Legion 5
15ACH6 at 1920x1080, 125% and above, OS build 26100.4946. `allowElevation` was not raised.

The cause: the first-run screen is 928 layout units, 1160 physical pixels at 125%, taller than the
screen; it has no title bar, so its two buttons sat below the bottom edge and Findra could not be
set up. The welcome page and the fully grown card overflowed from 150%. Fixed in **0.4.1**: every
window shrinks as a whole to fit the screen it opens on (`ScreenFit`), held by `ScreenFitTests` at
100-175% on 1080p.

Resubmission: upload `findra_0.9.0.0.msixbundle` on the Packages page (replacing 0.3.1), set
"What's new in this version" from the 0.9.0, 0.8.0, 0.7.2, 0.7.1, 0.7.0, 0.6.3, 0.6.2, 0.6.1, 0.6.0, 0.5.1, 0.5.0, 0.4.3, 0.4.2, 0.4.1 and 0.4.0 CHANGELOG sections, and add to the notes for
certification: "Fixed 10.1.2.10: every window now shrinks to fit the display at 125% scaling and
above on 1920x1080, including the first-run screen whose buttons were below the screen edge."

### 5c. Published (30 September 2026)

The resubmission passed certification, `allowElevation` included, and the listing went live
with a release date of 30 September 2026, 11:53 UTC. The fallback below was not needed.

### 5d. The next upload: 0.9.1

Upload `findra_0.9.1.0.msixbundle` on the Packages page (replacing 0.9.0) and set "What's new in
this version" from the 0.9.1 CHANGELOG section. The package now declares the `findra.exe` execution
alias. Then run checklist item 71 on the copy the Store delivers.

### 6. Certification

Certification reads the restricted-capability justification and can take longer for it. If
`allowElevation` is refused, the submission fails with feedback - the fallback is below.

## The one real risk: allowElevation

Findra's name search needs the NTFS change journal, which needs an elevated process exactly
once, registered as a scheduled task after one UAC prompt. A packaged process may not raise
that prompt without the restricted `allowElevation` capability, and restricted capabilities are
reviewed by a person who can say no.
(Sources: https://learn.microsoft.com/en-us/windows/uwp/packaging/app-capability-declarations ,
https://stefanwick.com/2018/10/06/app-elevation-samples-part-2/)

The justification to paste into Submission options:

> Findra searches files by name by reading the NTFS master file table, which requires
> administrator rights exactly once. The interface runs unelevated; one scheduled task,
> registered after a single UAC prompt, starts a small helper at logon that holds the name
> index. allowElevation is declared so the packaged app can raise that one prompt. No other
> feature uses elevation.

The split is the architecture Microsoft's own guidance recommends - the UI at user integrity,
the admin work in a separate process - which is the strongest version of this case.

If review refuses anyway: the packaged build can ship with name search disabled and content
search (which needs no elevation) intact, and the Store listing would say so. That is a code
change, a smaller product, and the reason the attempt order is: submit as-is first.

## Behaviour inside a package

A packaged Findra does three things differently, each decided by `Packaged.IsPackaged`
(`GetCurrentPackageFullName`), and each tested in `StoreCopyTests`:

1. **The scheduled task starts the package's execution alias.** A packaged exe lives under
   `C:\Program Files\WindowsApps\<package>_<version>_...`, and Windows refuses to start an exe in a
   Store-signed package by that path (0x80070005, even elevated) unless the package declares it
   as an execution alias. Found on 2026-12-01: until then the Store copy's helper never started,
   so it had no name search and read nothing. The manifest declares `findra.exe` as an alias, and
   inside a package `HelperTask.ExeForTask` registers `%LOCALAPPDATA%\Microsoft\WindowsApps\
   findra.exe`, which also stays put across updates. At every start `HelperTask.RecordedExe`
   reads the task's command back from its XML, and `HelperTask.NeedsRewriting` re-registers it
   when it names anything else: inside a package any difference (a task an older version wrote
   against its versioned folder moves once, with one UAC prompt; declined, the next start asks
   again), outside one only a program that is gone (so a source build beside the installed copy
   never takes the task over).

   **The accepted risk.** The alias is a file in the user's own profile, and any process running
   as the user can replace it. The task runs it elevated at every sign-in, so malware running
   unelevated as the user could swap it and gain administrator rights without a UAC prompt. The
   owner accepted this on 2026-12-01 over the alternative, a Store copy that finds files by
   walking folders without elevation (slower, and new change-following work for system drives).
   The installer's copy is unaffected: its task starts a path only an administrator can change.

   **It outlasts an uninstall.** Removing an MSIX runs none of Findra's code, so the task stays
   registered after the Store copy is uninstalled. Windows removes the alias, but the folder stays
   writable by the user, so any unelevated process can put a plain `findra.exe` there and have it
   started elevated at every sign-in, after the person believes Findra is gone. Before the alias
   the leftover task named the WindowsApps folder and was harmless. The way out is to run
   `findra --uninstall` in a terminal before removing the app in Settings > Apps (one UAC prompt;
   its elevated relaunch also goes through the alias, because Windows refuses `runas` on the
   WindowsApps path too). Once the app is gone, it takes an administrator terminal:
   `schtasks /delete /tn "Findra names helper" /f`.
2. **The Store updates a Store copy.** `InstallSource` records `store` for any packaged copy,
   whatever an earlier copy wrote down. `UpdateCheck.CheckAsync` sends nothing for it, manual or
   not; the update window opens on its own step ("The Microsoft Store updates Findra", with
   Open Store: `StoreListing.PageUri`); About says the Store keeps it up to date and drops the
   check-for-updates switch, which would change nothing.
3. **Autostart is the package's startup task.** `Autostart.RunKey` is the `windows.startupTask`
   (`Autostart.PackageTaskId`, `FindraStartup` in the manifest) through the StartupTask API. An
   entry the person switched off under Startup apps cannot be turned back on from inside Findra;
   Windows refuses, the switch reads off again, and the log says where to turn it on.

Still untested on a real package: all three run only inside an installed MSIX, which the
end-to-end checklist covers; the Store has now certified a build, so they can be checked on a copy
installed from the listing.

## Store listing text

**Short description** (also the manifest Description):

> Fast, private desktop search for Windows.

**Description:**

> Findra finds your files by name in milliseconds, reading the NTFS master file table directly
> and keeping it live from the change journal. USB sticks, memory cards and drives in other
> formats are searched by name too, for as long as they are plugged in. A capsule sits on your desktop; a global hotkey
> brings it up from anywhere and it unfolds into a card of results.
>
> It can also search inside your files: the words in documents (scanned PDFs included), what a
> photo shows, and what was said in a recording, and find the files that look or read like one
> you pick. That part is off until you turn it on, and the models it needs are
> optional downloads you choose from a screen inside the app - none of them required.
>
> Nothing about your files, your searches or your machine leaves it. There is one exception,
> disclosed on the first screen and switchable off: an anonymous check for a newer version, at
> most once a day.
>
> Free and open source (Apache-2.0).

**App features:**

- Find any file by name in milliseconds
- Searches 1.7 million names in about five seconds
- Search inside documents, photos and recordings - optional, off by default
- A capsule on the desktop, one hotkey from anywhere
- No account, no cloud, no analytics, no telemetry
- Free and open source (Apache-2.0)

**Keywords:** search, files, desktop, ntfs, offline, privacy

**Copyright:** Copyright (c) 2026 blakazulu

**Additional license terms:** https://github.com/blakazulu/findra/blob/main/LICENSE

## The images, ready in packaging/store/listing/

- `AppTileIcon300.png` - the 1:1 app tile icon at exactly 300x300, drawn by Make-Icon.mjs from
  the same geometry as the package tiles.
- `screenshot-results.png`, `screenshot-settings.png`, `screenshot-firstrun.png`,
  `screenshot-advanced.png` - 1366x768 each: the real `--searchshot` renders from `docs/shots/`,
  centred on the plate background with no scaling, because none of the committed renders is
  large enough for the Store on its own (the largest is 820x928). If screenshots captured in
  situ on a real desktop are ever preferred, replace these; the size floor is the only rule.

Suggested captions (200 characters each, optional): "Results unfold from the capsule - names in
milliseconds", "Every capability is a choice, and off means off", "The first screen says exactly
what the app does and what it never does", "Advanced search: content, photos and speech when you
ask for them".

## The standing workflow, end to end

Once the first submission is live, a new release reaches the Store like this:

1. Tag the release as usual. The `release` workflow publishes the installer to GitHub; the
   `winget` workflow updates the catalogue. Neither touches the Store.
2. Run the `store` workflow by hand (Actions > store > Run workflow). It builds, tests, packs
   both architectures and uploads `findra_<version>.msixbundle` as an artefact. The version in
   the bundle is the tag's version with the Store's fourth part appended - it can never
   disagree with Directory.Build.props, because Make-Msix.ps1 reads the number from there.
3. Partner Center > Findra > Start submission (or update the existing one): upload the new
   bundle on the Packages page, refresh "What's new in this version" from the CHANGELOG
   section, and submit for certification.
4. Certification runs and the Store publishes the update. Microsoft re-signs the package with
   its own certificate; users on the Store copy get the update from the Store, not from
   Findra's update check.

The identity values in the manifest are permanent for the app - step 3 of the initial steps
below happens once, and the workflow above never repeats it.

## Sources

- Open a developer account: https://learn.microsoft.com/en-us/windows/apps/publish/partner-center/open-a-developer-account
- Free individual registration announcement: https://blogs.windows.com/windowsdeveloper/2025/09/10/free-developer-registration-for-individual-developers-on-microsoft-store/
- MSIX package requirements (re-signing, identity): https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements
- Submission checklist: https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/create-app-submission
- Capability declarations and restricted-capability review: https://learn.microsoft.com/en-us/windows/uwp/packaging/app-capability-declarations
- Store policies: https://learn.microsoft.com/en-us/windows/apps/publish/store-policies
