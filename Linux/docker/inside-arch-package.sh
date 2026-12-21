#!/bin/bash
# Copyright 2026 Sero Yazılım
# SPDX-License-Identifier: Apache-2.0
#
# Runs inside archlinux:latest: builds zeloratune-<ver>-1-x86_64.pkg.tar.zst from /out/PKGBUILD + stage-x64.tar.gz.
set -euo pipefail
pacman -Sy --noconfirm --needed base-devel >/dev/null
id builder >/dev/null 2>&1 || useradd -m builder
rm -rf /tmp/pkg && mkdir /tmp/pkg
cp /out/PKGBUILD /out/zeloratune.install /out/stage-x64.tar.gz /tmp/pkg/
chown -R builder /tmp/pkg
# Dependencies are only checked at install time (-d), so the build needs no network beyond base-devel.
su builder -c "cd /tmp/pkg && makepkg -f -d --noconfirm"
cp /tmp/pkg/*.pkg.tar.zst /out/
ls -la /out/*.pkg.tar.zst
