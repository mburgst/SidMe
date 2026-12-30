# SidPlayFpNet

This directory is a local NuGet source for the two managed SID packages.
The packages and source archive come from [SidPlayFpNet 0.1.0-alpha.10](https://github.com/mburgst/SidPlayFpNet/releases/tag/v0.1.0-alpha.10).
See [NOTICE.md](NOTICE.md) for the upstream versions and attribution.
Published players include the matching source archive and licence notices.

To update the dependency, replace both packages and the matching source zip
together. Verify the three SHA-256 digests against the upstream release,
refresh the licence files and the three lines in `SHA256SUMS`, then update
`SidPlayFpNetVersion` in `Directory.Build.props`. Run the SID engine and cache checks.
The PCM hashes in `ManagedEngineChecks.cs` were measured with the original
SidMe 1.5.9 Windows x64 renderer. Investigate differences against that
reference before accepting any new hashes.
