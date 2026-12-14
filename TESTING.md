# Testing Talky

## Build the beta candidate

Use Visual Studio MSBuild with C# 12 support, the .NET Framework 4.8 targeting pack, NuGet CLI and PowerShell 7. Start in the solution directory. Set the following paths to a local SCP:SL 15.0 public beta server and its Harmony installation.

```powershell
$server = 'E:\Projects\AnomalyLabs\Server\scpsl-15_0_public-beta'
$env:SCPSL_MANAGED_DIR = Join-Path $server 'SCPSL_Data\Managed'
$env:HARMONY_DIR = Join-Path $server 'AppData\SCP Secret Laboratory\LabAPI\dependencies\global'
nuget restore Talky.sln
msbuild Talky.sln /t:Rebuild /p:Configuration=Release /p:Platform=x64 /p:DeployPlugin=false
```

Use the MSBuild property `ScpSlManagedDir` to override `SCPSL_MANAGED_DIR`. For Harmony, an explicit `HarmonyDir` takes precedence over `HARMONY_DIR`. Without either override, MSBuild looks for `0Harmony.dll` in the selected server's `LabAPI\dependencies\global` directory, then in `SCPSL_Data\Managed`, then in the legacy `ExiledDependenciesDir`. Rider can still use `ExiledDependenciesDir` to set the EXILED deployment destination.

- `build/reference-manifest.json` pins the game, LabAPI 2.0, ExMod.Exiled 10.0.0-beta1 and Harmony 2.4.3. Build verification checks hashes and package contents. A mismatch means you should check the input paths and versions before updating a pin.
- The publicized `Northwood.SCPSL-Publicized.dll` comes from the EXILED package. The stock `Northwood.SCPSL.dll` is the runtime test input. Keep the publicized assembly out of server directories.
- `Talky\bin\Release\Talky.dll` embeds `Talky.Core.dll` and `Talky.Exiled.Shim.dll.bin`. The EXILED solution configuration maps production projects to Release and copies the same bytes to `bin\EXILED`. Always build the solution. Debug is for development.
- Release packaging and validated deployment also verify the pinned MSBuild/Roslyn versions. Use `/p:TalkyVerifyToolchain=true` to check them in an ordinary build.

## Offline checks

Run each executable in a fresh process. A failed assertion returns a nonzero exit code. The native audio tests need the server's x64 `libopus-0.dll` on the process search path.

```powershell
$managed = $env:SCPSL_MANAGED_DIR
$harmony = $env:HARMONY_DIR
$env:PATH = (Join-Path $server 'SCPSL_Data\Plugins\x86_64') + ';' + $env:PATH
& .\Talky.Tests\bin\Release\Talky.Tests.exe
& .\Talky.AudioTests\bin\Release\Talky.AudioTests.exe
& .\Talky.PatchTests\bin\Release\Talky.PatchTests.exe $PWD.Path $managed $harmony "$managed\Northwood.SCPSL.dll"
pwsh -NoProfile -File .\build\test-artifact.ps1 -Configuration Release -ScpSlManagedDir $managed -HarmonyDir $harmony
& .\build\test-direct-member-il.ps1 -OutputSubdirectory Release
& .\build\test-no-reflective-access.ps1 -Configuration Release
```

The deterministic runner covers settings, motion, performance budgets and compatibility decisions. The audio suite exercises the game codec through 120 ms, stereo, malformed data, large packets and independent streams. The patch runner covers tracker lifetimes, cancelled events, calibration boundaries, silent tails, exact selector placement, safe fallback and owner-scoped cleanup. Every run checks the required CedMod prefix against a built-in test fixture. To exercise a matching CedMod build, append its DLL path as the fifth argument. Check the output for any desktop CLR limitation requiring a Unity run.

For the 15.0 beta, use the [LabAPI](https://github.com/CedModV2/CedMod/releases/tag/3.4.35-639327079009144384) and [EXILED](https://github.com/CedModV2/CedMod/releases/tag/3.4.35-639328033369921418) builds of CedMod 3.4.35. Both assets use the name `CedModV3.dll`. Store them separately and check their SHA-256 values against the release metadata before loading them.

For the contained Unity Mono probes, select the compiler from the MSBuild installation used above.

```powershell
$probe = @{
    MonoRuntimePath = Join-Path $server 'MonoBleedingEdge\EmbedRuntime\mono-2.0-bdwgc.dll'
    ScpSlManagedDir = $managed
    HarmonyDir = $harmony
    CscPath = Join-Path (Split-Path (Get-Command MSBuild.exe).Source) 'Roslyn\csc.exe'
}
& .\build\test-mono-access.ps1 @probe -OutputSubdirectory Release
& .\build\test-mono-harmony-load.ps1 @probe -ArtifactPath "$PWD\Talky\bin\Release\Talky.dll"
```

These probes run separately from the server. They exercise direct game-member access and typed Harmony binding, application and cleanup on the stock method. They do not enable the plugin or start a game loop.

## Live server checks

Use an isolated server with its own config, plugin directories, ports and logs. Keep a copy of the original files and hashes. Install **one** copy of `Talky.dll` and make Harmony 2.4.3 available as a dependency before Talky loads. Move old Talky assemblies outside the loader directories, even if renamed or disabled.

Before the first EXILED startup, set `exiled_directory_path` in `LabAPI\configs\<port>\Exiled Loader\config.yml` to the absolute path of the clone's `AppData\EXILED` folder. Set `enable_auto_updates: false` in that file. EXILED can otherwise load plugins from the Windows roaming profile and update them even with `gamedir_for_configs: true`. Check the `Exiled root path set to` line against the clone before counting any results.

1. Start with LabAPI only in `LabAPI\plugins\global`. Expect `[Talky] Was enabled.` and `mode=StockHarmony`. Stop the test server before changing plugins.
2. Install the exact same DLL under `EXILED\Plugins` with EXILED 10. Check for `Loaded plugin Talky@1.0.0` followed by `Talky v1.0.0 by TayTay has been enabled!` from EXILED. If the second line is missing, check `is_enabled` in the port config. With EXILED 10's `config_type: Separated`, edit `EXILED\Configs\Plugins\talky\<port>.yml` and `EXILED\Configs\Plugins\cm\<port>.yml`. The combined `<port>-config.yml` applies to `config_type: Default`.
3. Test fresh and upgraded configurations with both loaders. A previous `prefer_harmony_look_sync: false` should log one correction. The old key should disappear on save. The plugin should still use Harmony.
4. With EXILED loaded, try both Talky locations against both CedMod locations. Use one copy of each plugin per run. Verify `StockHarmony` when fake sync is off and `CedModFakeSync` when it is on. An incompatible helper or missing required prefix should disable head movement, leave no Talky patch on that path and preserve voice-driven faces. Confirm unrelated Harmony patches survive a disable and reload. Check that only one transpiler owned by `ca.taytay.talky.cedmod-sync` is active on the selected `GetNewSyncData` method. A CedMod `WriteAll` prefix can remain installed even when fake sync is off.
5. For FacilityMind's `talky-functional` scenario, enable `debug` only in the test profile. Use `performance.mode: Fixed`, `fixed_tier: Full`, `evaluation_window_seconds: 1` and `summary_log_interval_seconds: 0`. Use a nearby speaker and observer on walkable ground. Verify voice packets, samples, emotion writes, glances and serialized look changes, then repeat after role changes. Expect zero decode, selector, update and cleanup failures.
6. Run `voice-proximity-load` with 10, 20 and 30 fake players, 1, 2, 4 and 8 speakers and a silent control per population. Record server frame rate, playback lateness, delivered packets and failures separately. Compare builds with identical FacilityMind settings. Restore normal config and verify the default automatic governor with debug off.
7. With real clients, check visible head and mouth movement, manual aim, spectator behavior, role changes and audible proximity speech. Server counters alone cannot establish what a client sees or hears.

### Speech and disguises

- With the default idle face, play the same quiet, loud and silent samples as Class-D, Scientist, Facility Guard and Tutorial. Expect Happy, Scared and Neutral. A quiet-to-loud or loud-to-quiet change must persist for 75 ms and applies on the next speech tick. A shorter excursion cancels when the original level returns. Check that head movement responds immediately.
- Repeat as all four MTF ranks and all four Chaos roles. Verify that voice packets still arrive and Talky sends no emotion changes. Exclude the game's own Neutral resets on role assignment.
- Keep one SCP-953 hub alive while switching between Class-D, Scientist, Guard and the available military disguises. Wait for each transformation to finish before starting proximity audio. Confirm the active character model belongs to the original hub. Check that returning from a covered face restores the current expression during speech, silence or a reaction. The 15.0 beta has no Tutorial disguise.

## Release checks

Use `build/package-plugin.ps1` from a clean checkout. Keep the signature, origin, advisory coverage, reproducibility and artifact checks enabled. Review the package validation results and compare the candidate DLL hash with the exact DLL tested under both loaders before distribution. No game binaries, test harnesses, configuration files or extra Harmony copies belong in the plugin package.

Run these commands in PowerShell 7 with the paths above. Both configurations stage a single deployable `Talky.dll` with checksums, provenance, the SBOM and the advisory report.

```powershell
$msbuild = (Get-Command MSBuild.exe).Source
$package = @{
    ScpSlManagedDir = $env:SCPSL_MANAGED_DIR
    HarmonyDir = $env:HARMONY_DIR
    MSBuildPath = $msbuild
    CscPath = Join-Path (Split-Path $msbuild) 'Roslyn\csc.exe'
}
& .\build\package-plugin.ps1 -Configuration Release @package
& .\build\package-plugin.ps1 -Configuration EXILED @package
```

The 15.0 plugin policy requires a signed origin and a NuGet advisory query for every non-host reference. The 12 direct references map to four packages. The other 16 files are listed in [the pinned host inventory](build/host-inventory.scpsl-15.0.json). They include 13 game binaries, two byte-identical copies and the compile-only publicized game DLL. Packaging checks their hashes, matches game identities and validates the EXILED archive entries. These files have **no independent NuGet advisory coverage**. The report records this as `componentCoverage.complete = false` even when the plugin policy passes.

Use `-RequireIndependentCoverage` with `scan-advisories.ps1`, `package-plugin.ps1` or `validate-package.ps1` to require a direct package identity for every file. The current host inventory fails that stricter check. Unknown or changed inputs require review under either policy. For a server update, compare new binaries against the original server and signed archive, update the individual pins, then record the LF-encoded inventory file's SHA-256 in the reference manifest. Keep the host binaries outside the package.

Run `build\test-package-policy.ps1 -Configuration Release -PackageDirectory <staged-directory>` to exercise validation using disposable copies. `-AllowDirty` and `-AllowDirtyProvenance` are local test options. The deployment target requires clean Git provenance.
