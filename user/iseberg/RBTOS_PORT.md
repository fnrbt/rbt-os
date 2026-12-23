# Iseberg on `Avalonia.RbtOs` Port Notes

## Upstream Source

- Repository: `https://github.com/adamdriscoll/iseberg` (MIT, see [LICENSE](LICENSE))
- Upstream commit SHA: `d2e723f4f8ed4e08db28a89f09a783e40aed001c`
- Imported without `.git` (not a nested repository).

## Resolved Package Versions

- `Avalonia`: `12.1.3`
- `Avalonia.Skia`: `12.1.3`
- `Avalonia.HarfBuzz`: `12.1.3`
- `Avalonia.Themes.Fluent`: `12.1.3`
- `Avalonia.AvaloniaEdit`: `12.0.0`
- `SkiaSharp`: `3.119.4`
- `SkiaSharp.NativeAssets.Linux.NoDependencies`: `3.119.4` (with `SkiaSharp.NativeAssets.Linux` excluded via `ExcludeAssets="all"` so `libSkiaSharp.so` has zero `libfontconfig.so.1` dependency)
- `HarfBuzzSharp`: `8.3.1.3`
- `HarfBuzzSharp.NativeAssets.Linux`: `8.3.1.3`
- `Microsoft.PowerShell.SDK`: `7.6.6` (in-process; `IsebergCompact` intentionally disabled so no `pwsh` subprocess is spawned)

## Porting Changes

1. **Avalonia 12.1.3 + `Avalonia.RbtOs` platform integration:**
   - Replaced `Avalonia.Desktop` and debug `AvaloniaUI.DiagnosticsSupport` in [src/Iseberg/Iseberg.csproj](src/Iseberg/Iseberg.csproj) with a `<ProjectReference>` to `user/avalonia/Avalonia.RbtOs/Avalonia.RbtOs.csproj`, `Avalonia.Skia` `12.1.3`, `Avalonia.HarfBuzz` `12.1.3`, `SkiaSharp.NativeAssets.Linux.NoDependencies` `3.119.4`, `SkiaSharp.NativeAssets.Linux` `3.119.4` (`ExcludeAssets="all"`), and `HarfBuzzSharp.NativeAssets.Linux` `8.3.1.3`.
   - Replaced `.UsePlatformDetect()` in [src/Iseberg/Program.cs](src/Iseberg/Program.cs) with `.UseRbtOs(...)` using `ClassicDesktopStyleApplicationLifetime` and `RbtOsPlatform.RunMainLoop()`. Defaults to native `Surface/1` transport at `1024x680` (fits comfortably in `1280x800` with `wm2` chrome); supports `RBT_ISEBERG_HEADLESS=1` for `InMemoryRbtOsSurfaceTransport`.

2. **Embedded fonts (zero Fontconfig):**
   - `Avalonia.RbtOs` embeds `LiberationSans-{Regular,Bold}.ttf` and `LiberationMono-{Regular,Bold}.ttf`, mapping common monospace names (`Liberation Mono`, `DejaVu Sans Mono`, `Cascadia Mono`, `Consolas`, `Courier New`, `Lucida Console`, `Menlo`, `monospace`, etc.) to `Liberation Mono` and proportional UI text to `Liberation Sans`.
   - Updated UI/editor/console defaults to `Liberation Sans` / `Liberation Mono` in [DesktopTheme.cs](src/Iseberg/DesktopTheme.cs), [UserSettings.cs](src/Iseberg.Core/UserSettings.cs), [ThemeFile.cs](src/Iseberg.Core/ThemeFile.cs), [WorkbenchControl.axaml](src/Iseberg/WorkbenchControl.axaml), [WorkbenchControl.axaml.cs](src/Iseberg/WorkbenchControl.axaml.cs), [Dialogs.cs](src/Iseberg/Dialogs.cs), [SnippetWindow.cs](src/Iseberg/SnippetWindow.cs), [CommandHelpWindow.cs](src/Iseberg/CommandHelpWindow.cs), and [OptionsWindow.axaml.cs](src/Iseberg/OptionsWindow.axaml.cs).

3. **Offline, single-window, and desktop-API guards:**
   - Disabled automatic `ReleaseUpdateChecker` HTTP fetches and persistence (`EnablePersistence = !onRbtOs`, `EnableUpdateChecks = !offline`, `ShowErrorDialogs = !onRbtOs`) in [MainWindow.cs](src/Iseberg/MainWindow.cs) when running on `Avalonia.RbtOs` or with `RBT_ISEBERG_OFFLINE=1`.
   - Added `Dialogs.IsSingleWindowPlatform` guards in [Dialogs.cs](src/Iseberg/Dialogs.cs), [WorkbenchControl.axaml.cs](src/Iseberg/WorkbenchControl.axaml.cs), [WorkbenchControl.Files.cs](src/Iseberg/WorkbenchControl.Files.cs), [WorkbenchControl.Host.cs](src/Iseberg/WorkbenchControl.Host.cs), [WorkbenchControl.Remoting.cs](src/Iseberg/WorkbenchControl.Remoting.cs), [WorkbenchControl.Debugger.cs](src/Iseberg/WorkbenchControl.Debugger.cs), [WorkbenchControl.Persistence.cs](src/Iseberg/WorkbenchControl.Persistence.cs), and [WorkbenchControl.Updates.cs](src/Iseberg/WorkbenchControl.Updates.cs) for secondary modal `Window`s, `StorageProvider` pickers, `Clipboard`, and `Launcher`.
   - Guarded `Process.GetCurrentProcess().StartTime` in [WorkbenchControl.Persistence.cs](src/Iseberg/WorkbenchControl.Persistence.cs) against minimal `/proc` environments.
   - Guarded [StartTerminalCommand.cs](src/Iseberg.Core/StartTerminalCommand.cs) (`Start-IsebergTerminal`) to throw `PSNotSupportedException` when `RBT_OS=1` or `RBT_SYS_SURFACE_MAP` is set.

4. **Host smoke test:**
   - Added [tests/Iseberg.RbtOs.Tests/IsebergRbtOsSmokeTests.cs](tests/Iseberg.RbtOs.Tests/IsebergRbtOsSmokeTests.cs) verifying in-process PowerShell 7.6.6 initialization, command execution (`1 + 2`, `$PSVersionTable.PSVersion.ToString()`, string output), Avalonia 12.1.3 rendering, and PNG capture.

## Notes for Wiring `CapVfs` / `$rbt` Later

- In [src/Iseberg.Core/PowerShellSession.cs](src/Iseberg.Core/PowerShellSession.cs):
  - `PowerShellSession` constructor (lines 50-91) builds `InitialSessionState.CreateDefault2()`, registers built-in cmdlets (`Show-IsebergCommand`, `Start-IsebergTerminal`, `*-IseSnippet`, `*-ExecutionPolicy`), and calls `RunspaceFactory.CreateRunspace(host, initialState)`. This is the right place to register a custom `CapVfs` `PSDrive` provider or rbt-os cmdlets into `initialState.Providers` / `initialState.Commands`.
  - `InitializeAsync()` (lines 118-135) calls `runspace.Open()`, sets `$PROFILE` (note: line 129 uses `typeof(PSObject).Assembly.Location`, which can be empty in single-file/custom hosts — guard with fallback if needed on rbt-os), and binds `$psISE` via `runspace.SessionStateProxy.SetVariable("psISE", iseObjectModel)`. This is the natural spot to bind `$rbt` (via `runspace.SessionStateProxy.SetVariable("rbt", ...)`) once the rbt-os capability object is ready.
