# Building against a local libpalaso (opt-in, off by default)

`SIL.Core`, `SIL.WritingSystems`, `SIL.Core.Desktop`, and `SIL.Lexicon` are pinned directly (`SilVersions.props`) above the 17.0.0 versions `SIL.LCModel` requests. `SIL.Core` and `SIL.WritingSystems` use 18.0.0-beta0043 to recover abandoned machine-wide SLDR mutexes. The `SIL.Core.Desktop` pin selects L10NSharp 10.0.0-beta0004, which ships a `netstandard2.0` asset and removes NU1701. The `SIL.Lexicon` pin keeps that dependency on the same LibPalaso release. The local library script still overrides only Core and WritingSystems.

To build against a local libpalaso checkout instead — e.g. to pick up a fix before it ships in a package — pack it and point Motif at the result:

```
$env:LOCAL_NUGET_REPO = '/path/to/local-nuget-packages'
./tools/Manage-LocalLibraries.ps1 -PalasoPath /path/to/libpalaso
./build.ps1
```

`Manage-LocalLibraries.ps1` packs only `SIL.Core` and `SIL.WritingSystems` (not the whole libpalaso solution), writes the produced version into `SilVersions.props`, and clears any stale copy from the NuGet cache. `./build.ps1` prints a line when `LOCAL_NUGET_REPO` is active. With it unset (the default), nothing changes — CI never sets it, and neither does an unconfigured dev machine. To revert: `git checkout SilVersions.props` and unset `LOCAL_NUGET_REPO`.
