# Copyright 2026 Sero Yazılım
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
    Builds, packages and tests the Linux version in Docker (Docker Desktop on Windows).
.DESCRIPTION
    1. build   - unit tests + .deb / .rpm / tar.gz in the .NET 10 SDK container
    2. arch    - Arch Linux package (.pkg.tar.zst) with makepkg in archlinux:latest
    3. test    - installs the package in clean Ubuntu 24.04, Debian 13, Linux Mint 22.2, Fedora 43 and Arch Linux
                 containers and runs the checks of inside-test.sh (files, helper guard, zeloratune --diagnose, removal)
    Output: artifacts\linux (packages, test-<distro>.json reports).
.EXAMPLE
    ./Linux/docker/run.ps1
.EXAMPLE
    ./Linux/docker/run.ps1 -Steps test -Distros fedora,arch
#>
param(
    [ValidateSet('build', 'arch', 'test')]
    [string[]] $Steps = @('build', 'arch', 'test'),
    [ValidateSet('ubuntu', 'debian', 'mint', 'fedora', 'arch')]
    [string[]] $Distros = @('ubuntu', 'debian', 'mint', 'fedora', 'arch')
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$out = Join-Path $repo 'artifacts\linux'
New-Item -ItemType Directory -Force $out | Out-Null

$docker = (Get-Command docker -ErrorAction SilentlyContinue).Source
if (-not $docker) {
    $candidate = Join-Path $env:LOCALAPPDATA 'Programs\DockerDesktop\resources\bin\docker.exe'
    if (Test-Path $candidate) { $docker = $candidate; $env:Path = (Split-Path $candidate) + ';' + $env:Path }
    else { throw 'docker was not found. Install and start Docker Desktop.' }
}

$images = @{
    ubuntu = 'ubuntu:24.04'
    debian = 'debian:trixie'
    mint   = 'linuxmintd/mint22.2-amd64'
    fedora = 'fedora:43'
    arch   = 'archlinux:latest'
}

function Invoke-Docker([string[]] $arguments) {
    & $docker @arguments
    if ($LASTEXITCODE -ne 0) { throw "docker $($arguments[0]) failed ($LASTEXITCODE)" }
}

if ($Steps -contains 'build') {
    Write-Host '== build image'
    Invoke-Docker @('build', '-q', '-t', 'zeloratune-build', '-f', (Join-Path $PSScriptRoot 'Dockerfile.build'), $PSScriptRoot)
    Write-Host '== unit tests + .deb/.rpm/tar.gz'
    Invoke-Docker @('run', '--rm', '-v', "${repo}:/src:ro", '-v', "${out}:/out", '-v', 'zeloratune-nuget:/nuget',
        'zeloratune-build', 'bash', '/src/Linux/docker/inside-build.sh')
}

if ($Steps -contains 'arch') {
    Write-Host '== Arch Linux package'
    Invoke-Docker @('run', '--rm', '-v', "${repo}:/src:ro", '-v', "${out}:/out", 'archlinux:latest', 'bash', '/src/Linux/docker/inside-arch-package.sh')
}

if ($Steps -contains 'test') {
    $results = [ordered]@{}
    foreach ($distro in $Distros) {
        Write-Host "== test: $distro ($($images[$distro]))"
        & $docker run --rm -v "${repo}:/src:ro" -v "${out}:/out" $images[$distro] bash /src/Linux/docker/inside-test.sh $distro
        $results[$distro] = if ($LASTEXITCODE -eq 0) { 'PASSED' } else { 'FAILED' }
    }

    Write-Host ''
    Write-Host '== summary'
    $results.GetEnumerator() | ForEach-Object { Write-Host ("{0,-8} {1}" -f $_.Key, $_.Value) }
    if ($results.Values -contains 'FAILED') { exit 1 }
}
