#!/bin/bash
# Copyright 2026 Sero Yazılım
# SPDX-License-Identifier: Apache-2.0
#
# Same as run.ps1, for Linux/macOS hosts with Docker or Podman:
#   Linux/docker/run.sh [build] [arch] [test]
set -euo pipefail
REPO=$(cd "$(dirname "$0")/../.." && pwd)
OUT="$REPO/artifacts/linux"
DOCKER=${DOCKER:-$(command -v docker || command -v podman)}
STEPS=("$@")
[ ${#STEPS[@]} -gt 0 ] || STEPS=(build arch test)
mkdir -p "$OUT"

declare -A IMAGES=([ubuntu]=ubuntu:24.04 [debian]=debian:trixie [mint]=linuxmintd/mint22.2-amd64 [fedora]=fedora:43 [arch]=archlinux:latest)

for step in "${STEPS[@]}"; do
    case "$step" in
        build)
            "$DOCKER" build -q -t zeloratune-build -f "$REPO/Linux/docker/Dockerfile.build" "$REPO/Linux/docker"
            "$DOCKER" run --rm -v "$REPO:/src:ro" -v "$OUT:/out" -v zeloratune-nuget:/nuget zeloratune-build bash /src/Linux/docker/inside-build.sh ;;
        arch)
            "$DOCKER" run --rm -v "$REPO:/src:ro" -v "$OUT:/out" archlinux:latest bash /src/Linux/docker/inside-arch-package.sh ;;
        test)
            status=0
            for distro in ubuntu debian mint fedora arch; do
                "$DOCKER" run --rm -v "$REPO:/src:ro" -v "$OUT:/out" "${IMAGES[$distro]}" bash /src/Linux/docker/inside-test.sh "$distro" || status=1
            done
            exit $status ;;
    esac
done
