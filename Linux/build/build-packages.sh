#!/bin/bash
# Copyright 2026 Sero Yazılım
# SPDX-License-Identifier: Apache-2.0
#
# Builds the Linux release on a Linux machine or in the .NET SDK container (see build-in-docker.ps1 / .sh):
#   artifacts/linux/zeloratune_<ver>-1_<arch>.deb        Ubuntu, Debian, Linux Mint
#   artifacts/linux/zeloratune-<ver>-1.<arch>.rpm        Fedora (and openSUSE)
#   artifacts/linux/zeloratune-<ver>-linux-<arch>.tar.gz  portable single executable (any distribution)
#   artifacts/linux/stage-<arch>.tar.gz                   staged file tree, input of the Arch Linux package (PKGBUILD)
#
# Usage: Linux/build/build-packages.sh [x64] [arm64]

set -euo pipefail

REPO=$(cd "$(dirname "$0")/../.." && pwd)
LINUX="$REPO/Linux"
OUT="${OUT:-$REPO/artifacts/linux}"
WORK="${WORK:-/tmp/zeloratune-build}"
ARCHES=("$@")
[ ${#ARCHES[@]} -gt 0 ] || ARCHES=(x64)

VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$REPO/Directory.Build.props" | head -n1)
[ -n "$VERSION" ] || { echo "version not found" >&2; exit 1; }
PROJECT="$LINUX/src/ZeloraTune.App.Linux/ZeloraTune.App.Linux.csproj"

mkdir -p "$OUT" "$WORK"
echo "== Zelora Tune with AI $VERSION for: ${ARCHES[*]}"

deb_arch() { case "$1" in x64) echo amd64 ;; arm64) echo arm64 ;; esac; }
rpm_arch() { case "$1" in x64) echo x86_64 ;; arm64) echo aarch64 ;; esac; }

for ARCH in "${ARCHES[@]}"; do
    RID="linux-$ARCH"
    ROOT="$WORK/$ARCH"
    rm -rf "$ROOT"
    mkdir -p "$ROOT"

    echo "== $RID: install layout"
    dotnet publish "$PROJECT" -c Release -r "$RID" -p:InstallLayout=true \
        --artifacts-path "$ROOT/obj-layout" -o "$ROOT/layout" -nologo -v minimal

    echo "== $RID: portable executable"
    dotnet publish "$PROJECT" -c Release -r "$RID" -p:PublishSingleFile=true \
        --artifacts-path "$ROOT/obj-single" -o "$ROOT/single" -nologo -v minimal

    # ---------- staged file system tree (shared by every package) ----------
    STAGE="$ROOT/stage"
    install -d "$STAGE/usr/lib/zeloratune" "$STAGE/usr/bin" "$STAGE/usr/share/applications" \
        "$STAGE/usr/share/icons/hicolor/256x256/apps" "$STAGE/usr/share/polkit-1/actions" "$STAGE/usr/share/metainfo" \
        "$STAGE/usr/share/doc/zeloratune" "$STAGE/usr/share/licenses/zeloratune"
    cp -a "$ROOT/layout/." "$STAGE/usr/lib/zeloratune/"
    rm -rf "$STAGE/usr/lib/zeloratune/ZeloraTune.Data"
    echo "$VERSION" > "$STAGE/usr/lib/zeloratune/version"
    install -m 0755 "$LINUX/packaging/common/zeloratune-helper" "$STAGE/usr/lib/zeloratune/zeloratune-helper"
    # A copy, not a link: polkit matches the program path, and the script checks its own name.
    install -m 0755 "$LINUX/packaging/common/zeloratune-helper" "$STAGE/usr/lib/zeloratune/zeloratune-helper-read"
    install -m 0755 "$LINUX/packaging/common/zeloratune" "$STAGE/usr/bin/zeloratune"
    install -m 0644 "$LINUX/packaging/common/zeloratune.desktop" "$STAGE/usr/share/applications/zeloratune.desktop"
    install -m 0644 "$REPO/src/ZeloraTune.App/Assets/logo.png" "$STAGE/usr/share/icons/hicolor/256x256/apps/zeloratune.png"
    install -m 0644 "$LINUX/packaging/common/tr.com.ozgunsero.zeloratune.policy" "$STAGE/usr/share/polkit-1/actions/tr.com.ozgunsero.zeloratune.policy"
    install -m 0644 "$LINUX/packaging/common/tr.com.ozgunsero.zeloratune.metainfo.xml" "$STAGE/usr/share/metainfo/tr.com.ozgunsero.zeloratune.metainfo.xml"
    install -m 0644 "$REPO/LICENSE" "$STAGE/usr/share/licenses/zeloratune/LICENSE"
    install -m 0644 "$REPO/NOTICE" "$REPO/THIRD-PARTY-NOTICES.txt" "$STAGE/usr/share/doc/zeloratune/"
    install -m 0644 "$LINUX/README.md" "$STAGE/usr/share/doc/zeloratune/README.Linux.md"
    chmod 0755 "$STAGE/usr/lib/zeloratune/ZeloraTune"
    find "$STAGE" -type d -exec chmod 0755 {} +
    tar -C "$STAGE" --owner=0 --group=0 -czf "$OUT/stage-$ARCH.tar.gz" .

    # ---------- .deb (Ubuntu / Debian / Linux Mint) ----------
    if command -v dpkg-deb >/dev/null; then
        DEB="$ROOT/deb"
        rm -rf "$DEB"
        cp -a "$STAGE" "$DEB"
        install -d "$DEB/DEBIAN"
        SIZE=$(du -sk "$DEB" | cut -f1)
        sed -e "s/@VERSION@/$VERSION/" -e "s/@ARCH@/$(deb_arch "$ARCH")/" -e "s/@SIZE@/$SIZE/" \
            "$LINUX/packaging/deb/control" > "$DEB/DEBIAN/control"
        install -m 0755 "$LINUX/packaging/deb/postinst" "$DEB/DEBIAN/postinst"
        install -m 0755 "$LINUX/packaging/deb/postrm" "$DEB/DEBIAN/postrm"
        dpkg-deb --root-owner-group -Zxz --build "$DEB" "$OUT/zeloratune_${VERSION}-1_$(deb_arch "$ARCH").deb"
    else
        echo "!! dpkg-deb not found: .deb skipped"
    fi

    # ---------- .rpm (Fedora / openSUSE) ----------
    if command -v rpmbuild >/dev/null; then
        RPMTOP="$ROOT/rpm"
        rm -rf "$RPMTOP"
        mkdir -p "$RPMTOP"/{BUILD,RPMS,SOURCES,SPECS,SRPMS,BUILDROOT}
        sed -e "s/@VERSION@/$VERSION/" "$LINUX/packaging/rpm/zeloratune.spec" > "$RPMTOP/SPECS/zeloratune.spec"
        rpmbuild -bb --target "$(rpm_arch "$ARCH")" \
            --define "_topdir $RPMTOP" --define "stage_dir $STAGE" \
            "$RPMTOP/SPECS/zeloratune.spec"
        find "$RPMTOP/RPMS" -name '*.rpm' -exec cp {} "$OUT/" \;
    else
        echo "!! rpmbuild not found: .rpm skipped"
    fi

    # ---------- portable tar.gz ----------
    PORT="$ROOT/portable/zeloratune-$VERSION"
    rm -rf "$ROOT/portable"
    mkdir -p "$PORT"
    install -m 0755 "$ROOT/single/ZeloraTune" "$PORT/ZeloraTune"
    install -m 0644 "$REPO/src/ZeloraTune.App/Assets/logo.png" "$PORT/zeloratune.png"
    install -m 0644 "$REPO/LICENSE" "$REPO/NOTICE" "$REPO/THIRD-PARTY-NOTICES.txt" "$PORT/"
    install -m 0644 "$LINUX/README.md" "$PORT/README.Linux.md"
    tar -C "$ROOT/portable" --owner=0 --group=0 -czf "$OUT/zeloratune-$VERSION-linux-$ARCH.tar.gz" "zeloratune-$VERSION"
done

# Arch Linux: the PKGBUILD packages the staged tree (built in an Arch container by build-arch.sh).
sed -e "s/@VERSION@/$VERSION/" "$LINUX/packaging/arch/PKGBUILD" > "$OUT/PKGBUILD"
cp "$LINUX/packaging/arch/zeloratune.install" "$OUT/"
( cd "$OUT" && sha256sum stage-*.tar.gz > stage.sha256 )

echo "== done:"
ls -la "$OUT"
