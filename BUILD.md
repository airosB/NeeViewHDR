# Building NeeViewHDR

NeeViewHDR builds only on Windows (x64).

## Prerequisites

| Tool | Needed for | Install |
| --- | --- | --- |
| .NET 10 SDK | All builds | `winget install --id Microsoft.DotNet.SDK.10` |
| Visual Studio 2022 or Build Tools 2022, with the "Desktop development with C++" workload | The x86 Susie server (built with Native AOT) | Visual Studio Installer |
| PowerShell 7 (`pwsh`) | Release package | `winget install --id Microsoft.PowerShell --source winget` |
| [pandoc](https://pandoc.org/) | Release package (generates README.html) | `winget install --id JohnMacFarlane.Pandoc` |
| [NetBeauty2](https://github.com/nulastudio/NetBeauty2) (`nbeauty2`) | Release package (moves DLLs into `Libraries`) | `dotnet tool install -g nulastudio.nbeauty` |
| Git | Release package (version number and revision) | |

After installing a tool, restart the terminal app (Windows Terminal, VS Code, etc.) so that `PATH` is reloaded. Opening a new tab or a new `pwsh` inside it may still use the old `PATH`.
To reload `PATH` in the current session instead:

```powershell
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
```

### Notes on the C++ workload

The Susie server is linked with the MSVC linker, so keep Visual Studio 2022 (or Build Tools 2022) updated.
With an older MSVC, the link fails with `LNK2019` errors for `__ltof3`, `__ultof3` or `__dtoul3_legacy`.
MSVC 14.29 (Visual Studio 2019) and 14.33 failed, and 14.44 worked.

If both Visual Studio 2019 and 2022 are installed, the build uses the newest instance that has the C++ tools.
An unfinished install of Visual Studio 2022 may still be used, so make sure the installer has completed before building.

## Debug / Release builds

Run from the repository root.

```powershell
dotnet build NeeView\NeeView.csproj -c Release
```

You can also open `NeeView.sln` in Visual Studio.

## ReadyToRun (R2R) build

R2R is enabled only by the publish profile, so a normal build does not use it.
Use this build when you measure startup time, because it compiles code the same way as the release package.

```powershell
dotnet publish NeeView\NeeView.csproj -c Release -p:PublishProfile=FolderProfile-x64.pubxml -o artifacts\r2r
```

To use Susie plugins, also publish the x86 Susie server into the same folder:

```powershell
dotnet publish NeeView.Susie.Server\NeeView.Susie.Server.csproj -c Release -p:PublishProfile=FolderProfile-x86.pubxml -o artifacts\r2r\Libraries\Susie
```

The builds above use `NeeView\NeeView.settings.json` as it is, so they show the "Dev" badge in the menu bar.

## Release package for GitHub Releases

Run in PowerShell 7 (`pwsh`), from the `MakePackage` folder. Windows PowerShell 5.1 cannot run this script.

```powershell
cd MakePackage
pwsh -NoProfile -File .\MakePackage.ps1 -Target Zip
```

This creates the following files in `MakePackage`:

- `NeeView46.3-hdr.1.zip`: self-contained (includes the .NET runtime)
- `NeeView46.3-hdr.1-fd.zip`: framework-dependent (requires the .NET Desktop Runtime)

The script rewrites the settings file to `"PackageType": "Zip"` and `"Watermark": false`, so the package has no "Dev" badge.
The version becomes `46.3-hdr.N` (see `NeeViewHdrRevision` in `NeeView.props`), and the file and folder names in `MakePackage` have the same `-hdr.N` suffix.

Notes:

- Do not use the `Alpha`, `Beta` or `Dev` targets for releases, because their version suffix replaces `-hdr.N`.
- The build number comes from the commit count, and the revision from `HEAD`. Commit your changes before building.
- The script waits once at "Press Enter to continue".
- The script runs `git fetch` twice to find the latest Alpha / Beta tags. If the remote uses SSH, you may be asked for the passphrase of your SSH key twice.
- Do not use `-continue` after a failed build. It reuses the existing `NeeView46.3-hdr.N-*` folders, which may be incomplete.
- Unless `-continue` is used, the script also copies the framework-dependent build to `MakePackage\NeeView`.
- The script cleans up only the files and folders of the current version. Delete outputs of older versions (for example `NeeView46.3.zip` from before the `-hdr.N` suffix) by yourself.
