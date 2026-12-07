# WinRack

Open-source (`Apache-2.0`) Windows 11/10 developer workbench combining Scoop app management, `vfox` SDK management, zero-resident `Win + R` launcher shortcuts, and a synchronous `--json` CLI for AI & terminal workflows.

Website: https://winrack.chonkybird.com

## Solution Layout

- `src/ChonkyBird.WinRack.Core`: Core business domains (`Scoop`, `Vfox`, `Launcher`, `Orchestration`, `Foundation`) with zero UI/MVVM dependencies.
- `src/ChonkyBird.WinRack.Presentation`: UI-free ViewModels and presentation abstractions.
- `src/ChonkyBird.WinRack.App`: Unpackaged WinUI 3 desktop host (`WinRack.App.exe`).
- `src/ChonkyBird.WinRack.Cli`: Synchronous headless CLI (`winrack.exe`) sharing the `.NET 11` runtime.
- `tests/`: xUnit v3 + Microsoft.Testing.Platform and ArchUnitNET test projects.

## Build & Test

Requires **.NET 11 SDK (`11.0.100`)** on Windows.

```powershell
dotnet build WinRack.slnx -c Release -p:Platform=x64 -m:1 -nr:false
dotnet test --project tests/ChonkyBird.WinRack.Core.Tests/ChonkyBird.WinRack.Core.Tests.csproj -c Release
dotnet test --project tests/ChonkyBird.WinRack.Presentation.Tests/ChonkyBird.WinRack.Presentation.Tests.csproj -c Release
dotnet test --project tests/ChonkyBird.WinRack.Cli.Tests/ChonkyBird.WinRack.Cli.Tests.csproj -c Release
dotnet test --project tests/ChonkyBird.WinRack.Architecture.Tests/ChonkyBird.WinRack.Architecture.Tests.csproj -c Release
```
