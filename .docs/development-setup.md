> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# Development setup

The current POC targets the owner's **Jellyfin 12.0** test server. Jellyfin 12.4 was the original target; compatibility with it remains a later validation task.

## .NET SDK

Use the **.NET 10 SDK**. Jellyfin's [v12.4 SDK configuration](https://github.com/jellyfin/jellyfin/blob/v12.4/global.json) selects .NET 10 with minor-version roll-forward. Its [release notes](https://github.com/jellyfin/jellyfin/releases/tag/v12.4) also identify the .NET 10 runtime line.

This repository's `global.json` selects SDK **10.0.404**, with stable patch updates permitted within that feature band. SDK version numbers differ from runtime version numbers; a runtime-only installation is insufficient for compiling the plugin.

Microsoft's [official .NET 10 release metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json) supplied the Windows x64 installer and SHA-512 checksum used for setup on November 14, 2026.

From the project directory, verify SDK selection with:

```powershell
dotnet --version
dotnet --list-sdks
```

VS Code is sufficient for development. The plugin project references Jellyfin.Controller and Jellyfin.Model 12.0.0, targeting net10.0. See [plugin POC](plugin-proof-of-concept.md) for build and deployment instructions. The locally inspected 12.0.0 server uses .NET 10. Its installation was not changed; actual plugin loading remains a deployment check.
