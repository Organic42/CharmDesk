# MSIX packaging

Builds CharmDesk as an MSIX package for local sideload testing and, eventually, Microsoft Store
submission. Requires the Windows 10/11 SDK (for `makeappx.exe` and `signtool.exe`).

## Build

```powershell
cd packaging
.\build-msix.ps1
```

This publishes CharmDesk self-contained, checks that nothing is missing and the versions match, and
writes two packages to `_out/`:

- **`CharmDesk_<version>_x64_STORE.msix`** - unsigned. Upload this one to Partner Center.
- **`CharmDesk.msix`** - the same package signed with a local test certificate (created on first
  run), for installing on your own PC.

It has to be self-contained: the Store doesn't install the .NET Desktop Runtime for MSIX apps, so a
framework-dependent package only starts on PCs that already happen to have it.

## Installing it locally

The build script signs with a certificate Windows doesn't trust by default - that's expected for
local testing and isn't a packaging problem. To actually install the built package, the signing
certificate needs to be added to the machine's Trusted Root store, which requires an elevated
PowerShell prompt:

```powershell
Import-Certificate -FilePath ".\CharmDesk-test.pfx" -CertStoreLocation Cert:\LocalMachine\Root
Add-AppxPackage -Path ".\_out\CharmDesk.msix"
```

(`Import-Certificate` doesn't take a PFX password directly - if prompted, use
`Import-PfxCertificate -FilePath .\CharmDesk-test.pfx -CertStoreLocation Cert:\LocalMachine\Root
-Password (ConvertTo-SecureString "charmdesk-local-test" -AsPlainText -Force)` instead.)

To uninstall: `Get-AppxPackage DelusionalWorks.CharmDesk | Remove-AppxPackage`

## Submitting to the Microsoft Store

The package identity is already the real one Partner Center issued for CharmDesk (publisher
Delusional_Works).

1. Bump the version in **both** `src/CharmDesk/CharmDesk.csproj` and `Package.appxmanifest`. Every
   submission needs a higher version, and the last of the four numbers must stay 0.
2. Run `build-msix.ps1`, then install and try `_out/CharmDesk.msix`.
3. Optional but recommended, from an **administrator** PowerShell:

   ```powershell
   & "${env:ProgramFiles(x86)}\Windows Kits\10\App Certification Kit\appcert.exe" test -appxpackagepath "<full path>\CharmDesk.msix" -reportoutputpath "$env:USERPROFILE\Desktop\wack.xml"
   ```
4. In [Partner Center](https://partner.microsoft.com/dashboard), open CharmDesk, start a submission,
   upload the `_STORE.msix`, and fill in the pages from `store-listing.md`.
