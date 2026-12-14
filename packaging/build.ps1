<#
.SYNOPSIS
    Builds Termyn's release artefacts: the installer, the portable zip and the debug symbols.

.DESCRIPTION
    Publishes the app framework-dependent with ReadyToRun, then packages it two ways. Both need the
    .NET 10 Desktop Runtime on the target machine; neither bundles it, which is what keeps the
    download small and lets the runtime be serviced independently. The symbols go in a zip of their
    own, so neither package carries them.

    The version comes from -Version, which CI passes from the release tag. It's passed to dotnet
    publish as well, so the stamped assembly, the filenames and the release tag can't disagree.
    Left off, the build takes the 0.0.0 placeholder in Directory.Build.props — fine for checking
    the packaging works, and named so nobody mistakes it for a release.

.PARAMETER Version
    The version to build. Plain numbers, up to four parts (e.g. 1.2.3). Stamps the assembly with
    the same number the filenames carry. Required for anything meant to be released.

.PARAMETER SkipTests
    Package without running the test suite first. For iterating on the packaging itself.

.PARAMETER RequireInstaller
    Fail rather than fall back to the zips alone when Inno Setup isn't installed. For CI and for
    building a release, where half the artefacts quietly going missing is worse than stopping.

.PARAMETER SignCommand
    A command line to Authenticode-sign one file with, where $f stands for the file. Given it, the
    script signs Termyn.exe before packaging — so the zip and the installer both carry a signed
    executable — and hands the same command to Inno for the installer and the uninstaller.

    Deliberately a command rather than a certificate: a publicly trusted signing key can't live in a
    file any more, so every real option is some cloud service behind a signtool it ships. Naming the
    command means changing service is a different string, not a different script.

.PARAMETER RegenerateIcon
    Redraw assets/termyn.ico from BrandIcon and exit, packaging nothing. Run this after changing the
    mark; the test that compares the committed file against the drawing will tell you when.

.EXAMPLE
    ./packaging/build.ps1
#>
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$SkipTests,
    [switch]$RequireInstaller,
    [string]$SignCommand,
    [switch]$RegenerateIcon
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$publish = Join-Path $artifacts 'publish'
$app = Join-Path $root 'src/Termyn.App.Windows/Termyn.App.Windows.csproj'

if ($RegenerateIcon) {
    # Through the built library rather than a copy of the drawing code, so what lands in the file is
    # by construction what the tray draws.
    $platform = Join-Path $root 'src/Termyn.Platform.Windows/Termyn.Platform.Windows.csproj'
    dotnet build $platform -c Release --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not build Termyn.Platform.Windows.' }

    $dll = Join-Path $root 'src/Termyn.Platform.Windows/bin/Release/net10.0-windows/Termyn.Platform.Windows.dll'
    $icon = Join-Path $root 'assets/termyn.ico'
    Add-Type -Path $dll
    [Termyn.Platform.Windows.BrandIcon]::WriteIcoFile($icon, $null)

    Write-Host "Wrote $icon"
    return
}

function Get-ProductVersion {
    param([string]$Override)

    # An override wins so the packaging job in CI can carry the release tag through. Not given,
    # asked of MSBuild rather than parsed out of the props file, so this is the version that
    # actually stamped the assembly even if a project overrides it.
    $version = if ($Override) {
        $Override
    } else {
        (dotnet msbuild $app -getProperty:Version -nologo).Trim()
    }

    if (-not $version) { throw 'Could not read <Version> from the project.' }

    # Caught here rather than by the installer compiler, which rejects a pre-release VersionInfoVersion
    # with an error pointing at a line in the .iss — after the whole test suite has already run.
    if ($version -notmatch '^\d+(\.\d+){1,3}$') {
        throw "Version '$version' is not plain numbers; the installer cannot stamp it."
    }
    return $version
}

function Find-InnoSetup {
    $candidates = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c) { return $c }
    }
    return $null
}

function Assert-Signed {
    param([string]$Path)

    # Whether a signature is on it, not whether this machine trusts one. Trust is the verifier's
    # question and depends on their root store — a build machine asking it would fail on a test
    # certificate while telling us nothing about whether the signing step actually ran, which is
    # the thing that can silently not happen.
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if (-not $signature.SignerCertificate) {
        throw "$Path came back from signing with nothing on it (status: $($signature.Status))."
    }
}

function Invoke-Sign {
    param([string]$Path)

    # $f substituted the way Inno substitutes it — quoted — so one template works here and in the
    # installer compiler rather than needing two spellings of the same command.
    $line = $SignCommand.Replace('$f', '"' + $Path + '"')

    & $env:ComSpec /c $line
    if ($LASTEXITCODE -ne 0) { throw "Signing failed for $Path." }

    Assert-Signed $Path
}

$version = Get-ProductVersion -Override $Version
Write-Host "Termyn $version" -ForegroundColor Cyan

# Not a failure: CI packages every pull request this way to check the packaging still works. It's
# only a release that must never carry the placeholder, and releases always come with -Version.
if ($version -eq '0.0.0') {
    Write-Warning 'No -Version given, so these are 0.0.0 dev builds. Pass -Version for anything meant to be released.'
}

if (-not $SkipTests) {
    Write-Host 'Running tests...' -ForegroundColor Cyan
    dotnet test --solution (Join-Path $root 'Termyn.slnx')
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; not packaging.' }
}

# A stale publish directory silently ships whatever the last build left in it.
#
# -LiteralPath throughout: without it a square bracket anywhere in the path above this script makes
# these paths wildcard patterns that match nothing, and the guard against that stale directory
# quietly stops guarding.
if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }
New-Item -ItemType Directory -Path $publish -Force | Out-Null

Write-Host 'Publishing...' -ForegroundColor Cyan

# The version passed to publish as well, or the assembly is stamped with the 0.0.0 placeholder and
# the filenames wrap something whose about box and update check read as a dev build. Not given,
# publish reads the same props Get-ProductVersion just did, and the two agree by construction.
$publishArgs = @('publish', $app, '-c', 'Release', '-o', $publish, '--nologo', '--verbosity', 'quiet', '-p:DebugType=portable')
if ($Version) { $publishArgs += "-p:Version=$version" }

dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

# Moved out before either package is made, since both take everything in the publish directory.
$symbols = Join-Path $artifacts 'symbols'
if (Test-Path -LiteralPath $symbols) { Remove-Item -LiteralPath $symbols -Recurse -Force }
New-Item -ItemType Directory -Path $symbols -Force | Out-Null
Get-ChildItem -LiteralPath $publish -Filter '*.pdb' -File | Move-Item -Destination $symbols

# An empty zip would upload as happily as a full one.
if (-not (Test-Path -LiteralPath (Join-Path $symbols 'Termyn.pdb'))) {
    throw 'Publish wrote no symbols for Termyn itself.'
}

# Before either package is made, so the zip and the installer both carry a signed executable. The
# zip has no wrapper of its own to sign, so this is the only signature its users ever see.
if ($SignCommand) {
    Write-Host 'Signing the executable...' -ForegroundColor Cyan
    Invoke-Sign (Join-Path $publish 'Termyn.exe')
}

$zip = Join-Path $artifacts "Termyn-$version-portable.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }

# Through .NET rather than Compress-Archive, which takes its paths as wildcard patterns and can't be
# talked out of it — a square bracket anywhere above this checkout and it fails inside itself with a
# null it won't name. This takes a directory and means the directory.
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip)
Write-Host "  portable  $zip" -ForegroundColor Green

$symbolsZip = Join-Path $artifacts "Termyn-$version-symbols.zip"
if (Test-Path -LiteralPath $symbolsZip) { Remove-Item -LiteralPath $symbolsZip -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory($symbols, $symbolsZip)
Write-Host "  symbols   $symbolsZip" -ForegroundColor Green

$iscc = Find-InnoSetup
if (-not $iscc) {
    # Fine on a laptop, where the zip is usually what you were after. Not fine anywhere a release
    # comes from: a build that ships half of what it was asked for, and says so only in a warning
    # nobody reads, is worse than one that stops.
    if ($RequireInstaller) {
        throw 'Inno Setup 6 not found and -RequireInstaller was given. Looked in Program Files, Program Files (x86) and LocalAppData.'
    }

    Write-Warning 'Inno Setup 6 not found, so only the zips were built.'
    Write-Warning 'Install it with:  winget install JRSoftware.InnoSetup'
    return
}

Write-Host 'Building the installer...' -ForegroundColor Cyan
# Both facts passed in, so the script has no second home for either. What it publishes and
# what it packages cannot drift apart.
$isccArgs = @("/DAppVersion=$version", "/DPublishDir=$publish")

if ($SignCommand) {
    # The name matches SignTool=termyn in the .iss, which is also what turns SignedUninstaller on —
    # so this one flag covers the installer and the uninstaller it will later write.
    $isccArgs += '/DSign'
    $isccArgs += "/Stermyn=$SignCommand"
}

$isccArgs += (Join-Path $PSScriptRoot 'Termyn.iss')

& $iscc $isccArgs | Out-String -Stream |
    Where-Object { $_ -match 'error|warning' } | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }

# Asked for rather than assumed. A compiler that returns nought having written the installer
# somewhere else leaves an empty artefact upload and a release with a zip in it.
$setup = Join-Path $artifacts "Termyn-$version-setup.exe"
if (-not (Test-Path -LiteralPath $setup)) {
    throw "The installer compiled but $setup is not there."
}

if ($SignCommand) { Assert-Signed $setup }

Write-Host "  installer $setup" -ForegroundColor Green

Get-Item $zip, $symbolsZip, $setup | ForEach-Object {
    '{0,-40} {1,8:N0} KB' -f $_.Name, ($_.Length / 1KB)
}
