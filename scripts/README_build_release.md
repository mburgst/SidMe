# Release build script

Adds `scripts/build-release.ps1`.

Example Windows framework-dependent ZIP:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
.\scripts\build-release.ps1
```

Self-contained 7z:

```powershell
.\scripts\build-release.ps1 -Runtime win-x64 -SelfContained -Archive 7z
```

The default package is framework-dependent and needs the .NET 10 runtime installed
on the target machine. Use `-SelfContained` for one that does not.

The C64 ROMs are left out of the archive. Pass `-IncludeRoms` only if you have the
right to redistribute them.

Before packaging, the script checks that the native bridge is newer than its
sources and runs `tests/SidFpNet10Player.Checks` against the real payload, so an
ABI mismatch fails the release instead of shipping.

Output is written to:

```text
artifacts/release/
```

The script publishes the managed app in Release mode, copies the native bridge and libsidplayfp/libresidfp runtime DLLs into `native/`, stages the release into a top-level folder, and creates a `.zip` or `.7z`.
