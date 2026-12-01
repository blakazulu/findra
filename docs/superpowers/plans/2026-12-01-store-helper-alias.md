# Store helper alias Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Microsoft Store copy of Findra starts its elevated name helper, by registering the scheduled task against the package's execution alias instead of the versioned `WindowsApps` path.

**Architecture:** The package declares `findra.exe` as an execution alias. `HelperTask` gains one function that names the program the task should start: the alias inside a package, the running exe outside one. Every registration site and the stale-task check use it.

**Tech Stack:** .NET 10, xUnit, MSIX manifest (uap5).

**Spec:** `docs/superpowers/specs/2026-12-01-store-helper-alias-design.md`

## Global Constraints

- `dotnet build -warnaserror -t:Rebuild` has zero warnings; `dotnet test` passes.
- `CHANGELOG.md` gets its entry under `## [Unreleased]` in the same commit as the change (Keep a Changelog 1.1.0, written for a person reading release notes).
- No em-dashes or en-dashes in anything user-facing; no AI attribution in commit messages.
- Shipped comments name the thing, never a plan, task or review.
- Never run a dev build in a mode that writes to the real index.
- Outside a package nothing changes: the installer, winget and source builds register `Environment.ProcessPath` exactly as today.

## Review Focus

- A Store copy updated from a build whose task names the old versioned folder: `NeedsRewriting(oldVersionedPath, aliasPath, packaged: true, ...)` is true, so it moves to the alias once. Test in Task 1.
- After that move, a later Store update: recorded alias equals the target alias, so no rewrite and no UAC prompt. Test in Task 1.
- `Environment.ProcessPath` null inside a package: the target is still the alias (it does not depend on the running path). Test in Task 1.
- The alias in the manifest drifting from the name the code builds: a test ties `HelperTask.AliasName` to the manifest's `ExecutionAlias`. Test in Task 1.
- A source build beside an installed copy (not packaged): target is its own running path, and `OutsideAPackageOnlyAGoneProgramIsReplaced` keeps holding. Test in Task 1.

---

### Task 1: The alias and the path the task starts

**Files:**
- Modify: `packaging/store/Package.appxmanifest` (add `xmlns:uap5="http://schemas.microsoft.com/appx/manifest/uap/windows10/5"`, add `uap5` to `IgnorableNamespaces`, and inside the Findra `<Application>`'s `<Extensions>` a `uap5:Extension Category="windows.appExecutionAlias"` with `<uap5:AppExecutionAlias><uap5:ExecutionAlias Alias="findra.exe" /></uap5:AppExecutionAlias>`; update the manifest comment so it says why: Windows starts a Store-signed exe by path only when it is an alias, and the helper task starts it)
- Modify: `src/Findra/Startup/HelperTask.cs`
- Test: `tests/Findra.Tests/Startup/StoreCopyTests.cs`, `tests/Findra.Tests/Build/StorePackagingTests.cs`

**Interfaces:**
- Produces:
  - `public const string AliasName = "findra.exe";` on `HelperTask`
  - `public static string ExeForTask(string? running, bool packaged, string localAppData)`: packaged returns `Path.Combine(localAppData, "Microsoft", "WindowsApps", AliasName)`; otherwise `running ?? ""`.
  - `public static string ExeForThisCopy()`: `ExeForTask(Environment.ProcessPath, Packaged.IsPackaged, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))`.

- [ ] **Step 1: Write the failing tests** in `StoreCopyTests`:

```csharp
private const string Local = @"C:\Users\someone\AppData\Local";
private const string Alias = @"C:\Users\someone\AppData\Local\Microsoft\WindowsApps\findra.exe";

[Fact]
public void InsideAPackageTheTaskStartsTheAliasNotTheVersionedFolder()
{
    Assert.Equal(Alias, HelperTask.ExeForTask(New, packaged: true, Local));
    Assert.Equal(Alias, HelperTask.ExeForTask(null, packaged: true, Local));
}

[Fact]
public void OutsideAPackageTheTaskStartsTheRunningProgram()
{
    const string installed = @"C:\Program Files\Findra\findra.exe";
    Assert.Equal(installed, HelperTask.ExeForTask(installed, packaged: false, Local));
}

[Fact]
public void AStoreCopyMovesItsTaskToTheAliasOnceAndThenStaysThere()
{
    string target = HelperTask.ExeForTask(New, packaged: true, Local);
    Assert.True(HelperTask.NeedsRewriting(Old, target, packaged: true, exists: _ => true));
    Assert.False(HelperTask.NeedsRewriting(Alias, target, packaged: true, exists: _ => true));
}
```

and in `StorePackagingTests` (with `XNamespace Uap5 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/5"`):

```csharp
[Fact]
public void TheHelperTaskCanStartThePackagedExeThroughItsAlias()
{
    XElement ext = Manifest().Descendants(Uap5 + "Extension")
        .Single(e => (string?)e.Attribute("Category") == "windows.appExecutionAlias");
    Assert.Equal(HelperTask.AliasName,
        ext.Descendants(Uap5 + "ExecutionAlias").Single().Attribute("Alias")?.Value);
}
```

- [ ] **Step 2: Run** `dotnet test --filter "FullyQualifiedName~StoreCopyTests|FullyQualifiedName~StorePackagingTests"`. Expected: build fails, `ExeForTask` / `AliasName` not defined.

- [ ] **Step 3: Implement** `AliasName`, `ExeForTask`, `ExeForThisCopy` in `HelperTask.cs` per Interfaces, each with a doc comment saying why (Store-signed exes start by path only as aliases; the alias path does not move with updates). Add the manifest extension. Update the `NeedsRewriting` doc comment: inside a package its second argument is the alias, so a task written by an older version moves once.

- [ ] **Step 4: Run** the same filter. Expected: all pass. Then `dotnet test`: all pass.

- [ ] **Step 5: Commit** with the `CHANGELOG.md` entry under `### Fixed`: "Microsoft Store copy: name search works. The helper that builds the name index could never start in a Store install; Windows now starts it through the app's `findra` command. The first start after this update asks for permission once to move the helper there; later Store updates do not ask." Message: `Start the Store copy's name helper through an execution alias`.

### Task 2: Every registration uses it, and the record says so

**Files:**
- Modify: `src/Findra/App/App.axaml.cs:417` (`RewriteAStaleHelperTask`: target = `HelperTask.ExeForThisCopy()`, logged and registered instead of `running`; the log line keeps naming the running copy), `:715` (`RegisterAndStartHelper(HelperTask.ExeForThisCopy())`; `exe` stays for `Autostart.Set` on line 708), `:2108` (`HelperTask.Register(HelperTask.ExeForThisCopy())`)
- Modify: `src/Findra/Startup/CLAUDE.md` (the "Inside a Store package" bullet: the task names the alias `%LOCALAPPDATA%\Microsoft\WindowsApps\findra.exe` via `HelperTask.ExeForTask`, because a Store-signed exe is refused by path; and the accepted risk in one sentence: the alias is user-writable, so an unelevated process could swap it and be started elevated at sign-in; accepted by the owner on 2026-12-01)
- Modify: `docs/store.md` "Behaviour inside a package" item 1 (alias, evidence in one line, one prompt after the first update to this version and none after; the accepted risk paragraph)
- Modify: `packaging/store/CLAUDE.md` (the manifest bullet lists the `findra.exe` execution alias and why)
- Modify: `docs/end-to-end-checklist.md` and `docs/e2e-run-sheet.md` (one item each, matching their existing shape: "Store copy: after install and after a Store update, `findra --searchprobe` from a terminal reports the helper answering, and the card finds a file by name")
- Modify: `CHANGELOG.md` only if Task 1's entry needs a `- Documentation:` line for the docs

- [ ] **Step 1: Make the three call-site edits.**
- [ ] **Step 2: Run** `dotnet build -warnaserror -t:Rebuild` (zero warnings) and `dotnet test` (all pass, including `ReadmeTests`/`WebsiteTests`, which hold doc wording).
- [ ] **Step 3: Grep** `src` for `HelperTask.Register(` and confirm every call passes `ExeForThisCopy()`.
- [ ] **Step 4: Edit the docs** listed above.
- [ ] **Step 5: Commit**: `Register the helper task against the alias everywhere; record the trade-off`.
