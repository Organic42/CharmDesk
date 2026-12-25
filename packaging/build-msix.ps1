<#
.SYNOPSIS
    Builds two copies of the CharmDesk MSIX package into _out:
      CharmDesk_<version>_x64_STORE.msix  unsigned - upload this one to Partner Center
      CharmDesk.msix                      signed with a local test certificate - install this one
                                          on your own PC to test

.NOTES
    Self-contained on purpose: the Store does not install the .NET Desktop Runtime for an MSIX,
    so a framework-dependent package would not start on a PC that doesn't happen to have it.
    Partner Center signs the uploaded package itself during certification.
    See the notice at the top of Package.appxmanifest before changing Identity/Publisher.
#>

$ErrorActionPreference = "Stop"

$repoRoot   = Resolve-Path (Join-Path $PSScriptRoot "..")
$srcProj    = Join-Path $repoRoot "src\CharmDesk\CharmDesk.csproj"
$stagingDir = Join-Path $PSScriptRoot "_staging"
$outDir     = Join-Path $PSScriptRoot "_out"
$msixPath   = Join-Path $outDir "CharmDesk.msix"

# Resolve the installed Windows SDK dynamically rather than pinning an exact version - a
# hardcoded "...\bin\10.0.26100.0\x64" path breaks the moment someone builds this on a machine
# with a different SDK release installed, which CI never catches since it only runs
# dotnet build/publish and never this script.
$sdkRoot = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
if (-not (Test-Path $sdkRoot)) {
    throw "Windows 10/11 SDK not found under '$sdkRoot'. Install it via the Visual Studio Installer (Windows App SDK / Windows 10 or 11 SDK workload) and re-run this script."
}
$sdkVersionDir = Get-ChildItem $sdkRoot -Directory |
    Where-Object { $_.Name -match '^10\.' -and (Test-Path (Join-Path $_.FullName "x64\makeappx.exe")) } |
    Sort-Object Name -Descending |
    Select-Object -First 1
if (-not $sdkVersionDir) {
    throw "No Windows SDK version under '$sdkRoot' has makeappx.exe/signtool.exe (x64). Install the Windows 10/11 SDK's app certification/signing tools."
}
$sdkBin     = Join-Path $sdkVersionDir.FullName "x64"
$makeappx   = Join-Path $sdkBin "makeappx.exe"
$signtool   = Join-Path $sdkBin "signtool.exe"
Write-Host "Using Windows SDK $($sdkVersionDir.Name) ($sdkBin)" -ForegroundColor DarkGray

$certSubject = "CN=DA524898-B8B3-4F9F-8851-8835755138A5" # must match Package.appxmanifest's Identity/Publisher
$pfxPath    = Join-Path $PSScriptRoot "CharmDesk-test.pfx"
$pfxPassword = "charmdesk-local-test"

Write-Host "== 1/5: Publishing CharmDesk (self-contained, packaged flavor) ==" -ForegroundColor Cyan
if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Path $stagingDir | Out-Null
# PackagedBuild=true switches to the Windows SDK TFM so Windows.ApplicationModel.StartupTask
# is available - see the comment block in CharmDesk.csproj. Only the MSIX build needs it.
dotnet publish $srcProj -c Release -r win-x64 --self-contained true -p:PackagedBuild=true `
    -p:PublishReadyToRun=true -p:DebugType=None -p:DebugSymbols=false -o $stagingDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Content files have been seen to go missing from publish output on this machine, and a charm
# without its image is not something to find out about from a Store review.
$charmSrc = Join-Path $repoRoot "charms"
$missing = Get-ChildItem $charmSrc -Recurse -File | Where-Object {
    -not (Test-Path (Join-Path $stagingDir ("charms\" + $_.FullName.Substring($charmSrc.Length + 1)))) }
foreach ($f in "CharmDesk.exe", "coreclr.dll", "wpfgfx_cor3.dll") {
    if (-not (Test-Path (Join-Path $stagingDir $f))) { $missing += $f }
}
if ($missing) { throw "Payload incomplete, re-run (usually transient). Missing: $($missing -join ', ')" }

$appVersion = (Get-Item (Join-Path $stagingDir "CharmDesk.exe")).VersionInfo.FileVersion
$pkgVersion = ([xml](Get-Content (Join-Path $PSScriptRoot "Package.appxmanifest"))).Package.Identity.Version
if ($appVersion -ne $pkgVersion) { throw "Version mismatch: exe is $appVersion, Package.appxmanifest says $pkgVersion" }

Write-Host "== 2/5: Assembling package layout ==" -ForegroundColor Cyan
Copy-Item (Join-Path $PSScriptRoot "Package.appxmanifest") (Join-Path $stagingDir "AppxManifest.xml") -Force
Copy-Item (Join-Path $PSScriptRoot "Assets") (Join-Path $stagingDir "Assets") -Recurse -Force
# PDBs aren't part of the shipped package.
Get-ChildItem $stagingDir -Filter "*.pdb" -Recurse | Remove-Item -Force

Write-Host "== 3/5: Packing MSIX ==" -ForegroundColor Cyan
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $outDir | Out-Null
& $makeappx pack /d $stagingDir /p $msixPath /o
if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed" }
$storePath = Join-Path $outDir "CharmDesk_${pkgVersion}_x64_STORE.msix"
Copy-Item $msixPath $storePath

Write-Host "== 4/5: Preparing local test certificate ==" -ForegroundColor Cyan
$existingCert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $certSubject } | Select-Object -First 1
if (-not $existingCert) {
    Write-Host "Creating new self-signed cert ($certSubject)..."
    $existingCert = New-SelfSignedCertificate -Type Custom -Subject $certSubject `
        -KeyUsage DigitalSignature -FriendlyName "CharmDesk local test signing" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
}
$securePw = ConvertTo-SecureString -String $pfxPassword -Force -AsPlainText
Export-PfxCertificate -Cert $existingCert -FilePath $pfxPath -Password $securePw | Out-Null

# Trust it locally (CurrentUser store, no admin needed) so Add-AppxPackage will accept it.
$trustStore = New-Object System.Security.Cryptography.X509Certificates.X509Store("TrustedPeople", "CurrentUser")
$trustStore.Open("ReadWrite")
if (-not ($trustStore.Certificates | Where-Object { $_.Thumbprint -eq $existingCert.Thumbprint })) {
    $trustStore.Add($existingCert)
}
$trustStore.Close()

Write-Host "== 5/5: Signing package ==" -ForegroundColor Cyan
& $signtool sign /fd SHA256 /a /f $pfxPath /p $pfxPassword $msixPath
if ($LASTEXITCODE -ne 0) { throw "signtool sign failed" }

Write-Host ""
Write-Host "Upload to Partner Center: $storePath" -ForegroundColor Green
Write-Host "Signed for local testing:  $msixPath" -ForegroundColor Green
Write-Host "Install locally with:  Add-AppxPackage -Path `"$msixPath`"" -ForegroundColor Green
