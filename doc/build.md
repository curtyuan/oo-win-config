# Build

## Development Build

```powershell
dotnet build oo-win-config.sln
```

Development output uses the normal .NET project output directory:

```text
src/OoWinConfig/bin/Debug/net8.0-windows/
```

## Publish

```powershell
dotnet publish src/OoWinConfig/OoWinConfig.csproj -c Release
```

Output is the default .NET publish directory:

```text
src/OoWinConfig/bin/Release/net8.0-windows/publish/
  OoWinConfig.exe
  data/
    profiles/
    remote-profiles/
```

`scripts/package-release.ps1` zips that directory into `artifacts/oo-win-config.zip`.

## Install

The app is portable: snapshots and settings live in `data/` next to the exe, so do not use it daily
from a build output folder. Install or update it here (close the app first):

```powershell
dotnet publish src/OoWinConfig/OoWinConfig.csproj -c Release -o "$env:LOCALAPPDATA\Programs\oo-win-config"
```

## Visual Smoke Capture

Build normally, then run the app with automation capture flags:

```powershell
src/OoWinConfig/bin/Debug/net8.0-windows/OoWinConfig.exe --capture-ui --exit-after-capture
```

Capture a specific view:

```powershell
src/OoWinConfig/bin/Debug/net8.0-windows/OoWinConfig.exe --capture-ui --view snapshot-map --exit-after-capture
```

The app renders the main window, captures the WPF client area, writes a PNG under:

```text
data/debug/screenshots/
```

Then it exits. This is intended for local visual smoke checks after UI changes.

## Comparison Checks

Run the dependency-free comparison checks:

```powershell
dotnet run --project tests/OoWinConfig.ComparisonChecks/OoWinConfig.ComparisonChecks.csproj
```

These cover file status, snapshot ordering, current file/directory comparison, line alignment,
Unicode/BOM text, binary and large-file handling, and invalid snapshot paths. All fixtures are temporary.

## Remote Checks

```powershell
dotnet run --project tests/OoWinConfig.RemoteChecks/OoWinConfig.RemoteChecks.csproj
```

These cover OS detection, connection error messages, host aliases, remote profile files, and saving a
collected archive (unsafe names, notes, manifest), and the restore plan. SSH is faked, so no remote host is needed; the shell
script itself is only exercised by connecting to a real Linux host.
