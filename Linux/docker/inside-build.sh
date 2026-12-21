#!/bin/bash
# Copyright 2026 Sero Yazılım
# SPDX-License-Identifier: Apache-2.0
#
# Runs inside the build container. /src = the repository (read-only use), /out = artifacts.
# The sources are copied first so the Windows build folders (bin/obj) are never shared with Linux builds.
set -euo pipefail

rm -rf /work/repo && mkdir -p /work/repo
tar -C /src \
    --exclude='./artifacts' --exclude='*/bin' --exclude='*/obj' --exclude='./.vs' \
    --exclude='./Source Code.tar.gz' --exclude='./Source code.zip' --exclude='*.user' \
    -cf - . | tar -C /work/repo -xf -
cd /work/repo

echo "== unit tests (Linux platform)"
dotnet test Linux/tests/ZeloraTune.Platform.Linux.Tests/ZeloraTune.Platform.Linux.Tests.csproj -c Release \
    --artifacts-path /work/test-build --logger "console;verbosity=normal" -nologo

echo "== packages"
OUT=/out WORK=/work/pkg bash Linux/build/build-packages.sh ${ARCHES:-x64}
