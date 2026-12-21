# Copyright 2026 Sero Yazılım
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
    Builds the release executables.
.DESCRIPTION
    For each runtime: (1) publishes the install layout (the multi-file folder an installation lays out in Program
    Files), zips it, (2) publishes the portable single executable with that zip embedded, and copies it to
    <Output>\ZeloraTune-with-AI-<version>-<rid>.exe, and writes <Output>\SHA256SUMS.txt for the in-app updater.

    Code signing (optional): pass -CertificateThumbprint (a code-signing certificate in the CurrentUser\My or
    LocalMachine\My store, including a hardware token / EV certificate) or -CertificateFile (+ -CertificatePassword)
    for a .pfx. The project's own binaries in the install layout are signed before zipping, and the final executable
    is signed after bundling, all with an RFC 3161 timestamp so the signatures stay valid after the certificate
    expires. Without a certificate the build is unsigned, as before.
.EXAMPLE
    ./build/publish.ps1 -Output artifacts
.EXAMPLE
    ./build/publish.ps1 -CertificateThumbprint 0123456789ABCDEF0123456789ABCDEF01234567
#>
param(
    [string[]] $Runtime = @('win-x64', 'win-arm64'),
    [string] $Output = 'artifacts',
    [string] $Work = (Join-Path ([IO.Path]::GetTempPath()) 'ZeloraTune-publish'),
    [string] $CertificateThumbprint,
    [string] $CertificateFile,
    [securestring] $CertificatePassword,
    [string] $TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repo 'src/ZeloraTune.App'
[xml] $props = Get-Content (Join-Path $repo 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not [IO.Path]::IsPathRooted($Output)) { $Output = Join-Path $repo $Output }
New-Item -ItemType Directory -Force $Output | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem

$sign = [bool]($CertificateThumbprint -or $CertificateFile)
if ($sign) {
    $signTool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
    if (-not $signTool) { throw 'signtool.exe not found; install the Windows SDK.' }
    $signArgs = @('sign', '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256')
    if ($CertificateThumbprint) {
        $signArgs += @('/sha1', ($CertificateThumbprint -replace '\s', ''))
    }
    else {
        $signArgs += @('/f', (Resolve-Path $CertificateFile).Path)
        if ($CertificatePassword) {
            $signArgs += @('/p', [Net.NetworkCredential]::new('', $CertificatePassword).Password)
        }
    }
}

function Invoke-Sign([string[]] $Files) {
    if (-not $sign -or $Files.Count -eq 0) { return }
    & $signTool.FullName @signArgs @Files
    if ($LASTEXITCODE -ne 0) { throw 'Signing failed.' }
    & $signTool.FullName verify /pa /q @Files
    if ($LASTEXITCODE -ne 0) { throw 'Signature verification failed.' }
}

foreach ($rid in $Runtime) {
    $root = Join-Path $Work $rid
    if (Test-Path $root) { Remove-Item -Recurse -Force $root }
    $layout = Join-Path $root 'layout'
    $zip = Join-Path $root 'InstallPayload.zip'
    $single = Join-Path $root 'single'

    Write-Host "== ${rid}: install layout"
    dotnet publish $project -c Release -r $rid -p:InstallLayout=true --artifacts-path (Join-Path $root 'build-layout') -o $layout
    if ($LASTEXITCODE -ne 0) { throw "Install layout publish failed ($rid)." }
    # Only our own binaries; Microsoft/third-party DLLs already carry their publishers' signatures.
    Invoke-Sign @(Get-ChildItem $layout -Recurse -Include 'ZeloraTune*.exe', 'ZeloraTune*.dll' | ForEach-Object FullName)
    [IO.Compression.ZipFile]::CreateFromDirectory($layout, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

    Write-Host "== ${rid}: portable executable"
    dotnet publish $project -c Release -r $rid -p:PublishSingleFile=true "-p:InstallPayload=$zip" --artifacts-path (Join-Path $root 'build-single') -o $single
    if ($LASTEXITCODE -ne 0) { throw "Single-file publish failed ($rid)." }

    $target = Join-Path $Output "ZeloraTune-with-AI-$version-$rid.exe"
    Copy-Item (Join-Path $single 'ZeloraTune.exe') $target -Force
    Invoke-Sign @($target)
    Write-Host "-> $target$(if ($sign) { ' (signed)' } else { ' (unsigned)' })"
}

# Checksums for the in-app updater: it installs a download only when its SHA-256 matches this file (attach it to the
# GitHub release together with the executables).
$sums = Join-Path $Output 'SHA256SUMS.txt'
Get-ChildItem $Output -File -Filter "ZeloraTune-with-AI-$version-*.exe" | Sort-Object Name | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
} | Set-Content -Path $sums -Encoding ascii
Write-Host "-> $sums"
