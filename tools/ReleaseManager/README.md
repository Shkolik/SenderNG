# ReleaseManager

Release staging tool for SenderNG. From a clean checkout it publishes the app
(self-contained), stages a curated bundle plus optional plugin payloads into
`./output/`, zips them, and writes `SHA256SUMS.txt`. One command produces a
Windows, Linux or macOS release — the host OS by default, overridable with
`--platform`.

## Requirements

- .NET 9 SDK (≥ `9.0.100`, pinned by `global.json`)
- NuGet feeds configured: the feed URLs come from the repo's tracked
  `NuGet.config` (nuget.org only — no extra tokens needed)
- Run from the **repo root** (`SenderNG.sln` must be in the current directory)

### Linux runtime prerequisites (target machine)

Self-contained publish bundles the .NET runtime but **not** the distro's X11
libraries. Any Debian/Ubuntu machine that runs the Linux bundle — WSL2 for the
smoke test, or the real target — needs Avalonia's X11 dependencies:

```
sudo apt update
sudo apt install -y libx11-6 libice6 libsm6 libfontconfig1
```

Missing these shows up as an unhandled `System.DllNotFoundException` at startup,
e.g. `Unable to load shared library 'libICE.so.6'`. WSL2 needs them too, even
though WSLg supplies the display server.

## Pipeline

1. **Tests** (`dotnet test SenderNG.sln`) unless `--skip-tests` — failure aborts, exit 2.
2. **Publish app** self-contained for the target RID (`win-x64`, `linux-x64`,
   `linux-arm64`, `osx-arm64`, `osx-x64`; the host OS by default).
3. **Curate** into `output/<platform>/SenderNG` — drops `*.pdb`, `*.xml`,
   dev-only Avalonia diagnostic assemblies, and strips `Modules/` down to the
   SDK assemblies (`SenderNG.Modules.Common.dll`,
   `SenderNG.Modules.Common.Render.dll` and the Silk.NET `Core`/`Maths`/`OpenGL`
   DLLs).
4. **Build plugins** (when included) — one `dotnet publish` per plugin.
5. **Verify** the bundle: app exe, `SenderNG.dll`, `.deps.json`,
   `.runtimeconfig.json`, `SenderNG.Core.dll`, the SDK assemblies in `Modules/`
   (`SenderNG.Modules.Common.dll`, `SenderNG.Modules.Common.Render.dll`,
   `Silk.NET.Core.dll`, `Silk.NET.Maths.dll`, `Silk.NET.OpenGL.dll`), and the
   platform's native runtime binaries. No `*.pdb`, no dev-only Avalonia
   assemblies, no plugin module DLLs in the core `Modules/`.
6. **Package** — bundle zip, one zip per plugin, then `SHA256SUMS.txt` covering
   every shipped file. Skip zips with `--no-zip` (checksums still written).
7. **Summary** — platform, app version, plugin ids, file count, artifacts.

## Usage

```
dotnet run --project tools/ReleaseManager [options]
```

| Option | Meaning |
| --- | --- |
| `--include-plugins` | stage all 1st-party and manifest 3rd-party plugins |
| `--plugins <id,id>` | stage only the listed plugin ids (implies `--include-plugins`) |
| `--plugin <csproj>` | add an ad-hoc 3rd-party plugin (repeatable) |
| `--version <ver>` | override the app version read from the csproj |
| `--date <yyyyMMdd>` | date suffix for weekly builds; ignored with `--stable` |
| `--out <dir>` | output directory (default `./output`) |
| `--platform <name>` | target `win64`, `linux`, `linux-arm64`, `osx-arm64` or `osx-x64` (default: the host OS) |
| `--skip-tests` | do not run the test suite first |
| `--no-zip` | stage folders + checksums, no zips |
| `--verbose` | per-file detail |
| `-h`, `--help` | show help |

- Default (no flags): core app only, current host OS, zips on.
- `--platform` overrides the host, which is what makes `linux-arm64`
  cross-publishing possible from an x64 Linux host. Linux bundles build under
  WSL2 or a real Linux box. macOS bundles build on a Mac host; CI
  cross-publishes `osx-x64` from an arm64 `macos-latest` runner (release.yml).
- With **no arguments** in a terminal, ReleaseManager starts an interactive
  checklist (version, plugin toggles, zip choice). On a non-TTY it fails with
  exit 1 ("args required") instead of prompting.

## Output layout

```
output/
├── win64/                                  ← Windows run (linux/, linux-arm64/, osx-arm64/, osx-x64/ on those hosts)
│   ├── SenderNG/                           ← curated app bundle
│   │   ├── SenderNG.exe, *.dll, .deps.json, .runtimeconfig.json
│   │   ├── coreclr.dll, hostfxr.dll, …     ← natives hoisted flat (self-contained)
│   │   ├── Locale/**                       ← app locale catalogs
│   │   ├── Modules/                        ← SDK assemblies only (Model A):
│   │   │   ├── SenderNG.Modules.Common.dll
│   │   │   ├── SenderNG.Modules.Common.Render.dll
│   │   │   └── Silk.NET.{Core,Maths,OpenGL}.dll
│   │   └── LICENSE                          ← BSD 3-Clause text (from repo root)
│   ├── plugins/<plugin-id>/                ← one folder per included plugin
│   │   ├── SenderNG.Modules.<X>.dll        ← flat (the module's own assembly)
│   │   ├── README.txt                      ← install mapping into SenderNG/Modules/
│   │   └── <plugin-id>/                    ← Locale/<id>/ + any plugin-private/native libs
│   ├── SenderNG-<ver>-win64.zip
│   ├── SenderNG-plugin-<id>-<ver>-win64.zip
│   └── SHA256SUMS.txt                      ← <sha256>  <relative path> per file
```

- Linux zip suffix is `linux-x64` or `linux-arm64`; the Linux executable is
  `SenderNG` (no `.exe`).
- macOS zip suffix is `osx-arm64` or `osx-x64`; the macOS executable is
  `SenderNG` (no `.exe`).
- Installing a plugin = copy `plugins/<id>/*` straight into `Modules/`.
- **No `runtimes/` folder**: `dotnet publish` with a single RID (`--self-contained`)
  hoists native binaries flat to the bundle root. The verifier checks for the
  platform core CLR (`coreclr.dll` on win64, `libcoreclr.so` on linux,
  `libcoreclr.dylib` on macOS).

## Exit codes

`ExitCodes` in `Errors.cs` is the source of truth for these values; `ExitCodeSyncTests` verifies this table against it.

| Code | Meaning |
| --- | --- |
| 0 | success (or `--help`) |
| 1 | argument/validation error, unexpected error |
| 2 | test / build / publish failure |
| 3 | staging / verification failure |
| 4 | unsupported host OS |
| 130 | interactive abort (Ctrl-C) |

## Plugin sets

**1st-party** (hardcoded in `FirstPartyPlugins.cs`):

| id | project |
| --- | --- |
| `excellon` | `src/SenderNG.Modules.Excellon` |
| `hpgl` | `src/SenderNG.Modules.Hpgl` |
| `plotter` | `src/SenderNG.Modules.Plotter` |
| `plotter-gl` | `src/SenderNG.Modules.Plotter.GL` |
| `probing` | `src/SenderNG.Modules.Probing` |
| `heightmap-viewer` | `src/SenderNG.Modules.HeightMapViewer` |
| `sdcard` | `src/SenderNG.Modules.SdCard` |

The render SDK (`SenderNG.Modules.Common.Render.dll`) and the Silk.NET
`Core`/`Maths`/`OpenGL` DLLs ship flat in the core bundle's `Modules/` (Model A),
so `plotter-gl` no longer bundles its own private Silk.NET copy.

**3rd-party** (`tools/ReleaseManager/plugins.json`, empty by default):

```json
{
  "plugins": [
    { "id": "myplugin",
      "project": "../path/to/Plugin.csproj",
      "version": "1.2.0" }
  ]
}
```

`version` is optional (defaults to the plugin csproj `<Version>`, else `1.0.0`).
Missing/non-existent project, duplicate ids, or id collisions with the 1st-party
set → exit 1. Staging rules: the module's own assembly DLL goes flat; everything
else it owns goes under `<plugin-id>/` (locale + plugin-private dependencies).
Host-owned assemblies (`SenderNG.Core.dll`, `CNC.Core.dll`, the SDK assemblies
`SenderNG.Modules.Common.dll` / `SenderNG.Modules.Common.Render.dll`, the
Silk.NET `Core`/`Maths`/`OpenGL` DLLs and `Avalonia*.dll`) are never re-bundled,
so they only ever ship in the core `Modules/`. The same goes for every assembly
the staged core bundle already ships (the app root and `Modules/`): a plugin's
publish output carries its whole transitive closure (`System.Reactive.dll`,
`System.IO.Ports.dll`, `MicroCom.Runtime.dll`,
`Microsoft.Extensions.DependencyInjection.*.dll`, …), and those copies are
filtered out against the core bundle's assembly set. A plugin zip therefore
carries only its own DLL, its `Locale/` and dependencies the core does not
provide — the same layout the app's own build produces under
`Modules/<id>/` (Locale only).

## Runbook — Windows (win64 bundle)

1. From the repo root:
   ```
   dotnet run --project tools/ReleaseManager -- --include-plugins
   ```
   (Bare `dotnet run --project tools/ReleaseManager` shows the interactive
   checklist.)
2. Output: `output/win64/SenderNG`, `output/win64/plugins/<id>/`,
   `SenderNG-<ver>-win64.zip`, per-plugin zips, `SHA256SUMS.txt`.
3. Smoke test: run `output\win64\SenderNG\SenderNG.exe` → Connect → Demo; open
   an `.nc`, plot, probe-free sanity pass.
4. Copy to thumb drive: the self-contained bundle with the OpenGL/Silk.NET
   closure is large — copy the **zips** when speed matters and unzip on the
   destination.
   Optional verification: `Get-FileHash` against `SHA256SUMS.txt`.

## Runbook — Linux under WSL2 → thumb drive

> **Superseded for building.** The procedure below is the manual route, kept for
> reference and for the target-machine X11 setup in steps 1-4. To build the Linux
> release, use the script instead:
>
> ```powershell
> .\tools\build-linux-release.ps1
> # or the arm64 bundle (Raspberry Pi)
> .\tools\build-linux-release.ps1 -Platform linux-arm64
> ```
>
> It mirrors the source into WSL-native storage, runs `ReleaseManager` there, and
> stages the result on Windows in `output\linux` or `output\linux-arm64` —
> leaving `output\win64` alone.
> See "Linux release build (WSL2)" in the top-level `README.md`.
>
> Prefer the script because step 5 below copies the working tree to `~/SenderNG`
> and builds in place, so output lands at `~/SenderNG/output/linux` on the Linux
> side and has to be copied back by hand. The script also refuses to touch any
> directory it did not create, which is exactly the protection you want when a
> real clone is sitting at `~/SenderNG`.

1. **Install WSL2** (Windows 10 2004+ build 19041+, or Windows 11), in
   PowerShell (admin): `wsl --install`. Reboot; finish the Ubuntu setup. If
   already WSL1: `wsl --set-default-version 2`.
2. **Update:** `sudo apt update && sudo apt upgrade -y`
3. **Install .NET SDK 9 + git:**
   ```
   wget https://packages.microsoft.com/config/ubuntu/24.04/packages-microsoft-prod.deb -O packages-microsoft-prod.deb
   sudo dpkg -i packages-microsoft-prod.deb
   rm packages-microsoft-prod.deb
   sudo apt update
   sudo apt install -y dotnet-sdk-9.0 git
   ```
   The pinned `9.0.100` rolls forward within `latestFeature`, so any
   `9.0.100`-or-higher SDK on the 9.0 line is fine. Verify with `dotnet --version`.
4. **Install the runtime X11 packages** (needed for the WSLg smoke test and by
   the bundle on any Ubuntu target — see "Linux runtime prerequisites"):
   ```
   sudo apt install -y libx11-6 libice6 libsm6 libfontconfig1
   ```
5. **Bring in the working tree** (disposable copy; all real work stays on
   Windows):
   ```
   cp -r /mnt/c/Projects/Workshop/SenderNG ~/SenderNG
   cd ~/SenderNG
   find . -type d \( -name bin -o -name obj \) -exec rm -rf {} +
   ```
6. **Restore + sanity build:**
   ```
   dotnet restore
   dotnet build SenderNG.sln
   ```
7. **Release:**
   ```
   dotnet run --project tools/ReleaseManager -- --include-plugins
   ```
   The test gate runs the same filter as CI (the Hardware, GPU and Timing
   categories are excluded), so a headless WSL host needs no special handling.
   If the suite must be skipped for an unrelated reason, pass `--skip-tests`
   and rely on the WSLg smoke test below instead:
   ```
   dotnet run --project tools/ReleaseManager -- --include-plugins --skip-tests
   ```
   Output: `~/SenderNG/output/linux/`, or `~/SenderNG/output/linux-arm64/` with
   ReleaseManager's `--platform linux-arm64`. Optional smoke test via WSLg (renders
   on the Windows desktop): `./output/linux/SenderNG/SenderNG` → Connect → Demo.
   If "Permission denied" (bundle passed through a Windows filesystem):
   `chmod +x ./output/linux/SenderNG/SenderNG` — only the runner needs `+x`, no
   `777`.
   Serial connectivity is **not** testable under WSL2 (Windows COM ports are
   invisible to it; USB passthrough with usbipd-win would tie up the port). Test
   connection on the Windows bundle or a real machine instead.
8. **Copy to the thumb drive** (WSL2 auto-mounts Windows drives under
   `/mnt/<letter>`):
   ```
   ls /mnt/
   cp -r ~/SenderNG/output/linux /mnt/e/SenderNG-linux/
   ```
   Or browse `\\wsl$\<Distro>\home\<user>\SenderNG\output\linux` in Explorer.
   Note: exFAT/NTFS drives don't store Unix permissions — after copying the
   bundle off the drive onto a real Linux machine, run `chmod +x SenderNG`
   before first launch.
9. **Verify on the drive:**
   ```
   cd /mnt/e/SenderNG-linux && sha256sum -c SHA256SUMS.txt
   ```

## Runbook — macOS

Built on a Mac (or in CI on the `macos-latest` runner — `release.yml` builds
both flavors):

```
dotnet run --project tools/ReleaseManager -- --include-plugins --platform osx-arm64
# Intel Mac: --platform osx-x64
```

Output: `output/osx-arm64/SenderNG`, `output/osx-arm64/plugins/<id>/`,
`SenderNG-<ver>-osx-arm64.zip`, per-plugin zips, `SHA256SUMS.txt`.

The bundle is a plain folder (no `.app`) and unsigned: launch
`./output/osx-arm64/SenderNG/SenderNG` from a terminal, or use Finder's
right-click → Open once to clear Gatekeeper's quarantine
(`xattr -d com.apple.quarantine SenderNG`). Serial ports appear as
`/dev/cu.*`.

## Deferred

AppImage/Flatpak packaging (the linux layout is what `linuxdeploy` expects);
Windows→Linux cross-building (the csproj plugin staging selects natives by
build OS, not RID); code/plugin signing and macOS notarization.

Automated weekly uploads to GitHub Releases with auto-generated notes live in
`.github/workflows/release.yml`.
