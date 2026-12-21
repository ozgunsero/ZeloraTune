#!/bin/bash
# Copyright 2026 Sero Yazılım
# SPDX-License-Identifier: Apache-2.0
#
# Runs inside a clean distribution container: installs the package with the distribution's own package manager
# (which resolves the dependencies declared in the package), checks the installed files, the helper's verb guard
# and runs `zeloratune --diagnose` as a normal user and as root. Writes /out/test-<distro>.json.
set -uo pipefail
DISTRO=$1
FAIL=0
fail() { echo "FAIL: $*"; FAIL=1; }

echo "== $DISTRO: install"
case "$DISTRO" in
    ubuntu|debian|mint)
        export DEBIAN_FRONTEND=noninteractive
        apt-get update -qq >/dev/null
        apt-get install -y -qq /out/zeloratune_*_amd64.deb >/tmp/install.log 2>&1 || { tail -30 /tmp/install.log; fail "apt install"; }
        ;;
    fedora)
        dnf install -y -q /out/zeloratune-*.x86_64.rpm >/tmp/install.log 2>&1 || { tail -30 /tmp/install.log; fail "dnf install"; }
        ;;
    arch)
        pacman -Sy --noconfirm >/dev/null
        pacman -U --noconfirm /out/zeloratune-*-x86_64.pkg.tar.zst >/tmp/install.log 2>&1 || { tail -30 /tmp/install.log; fail "pacman -U"; }
        ;;
esac

echo "== $DISTRO: files"
for f in /usr/bin/zeloratune /usr/lib/zeloratune/ZeloraTune /usr/lib/zeloratune/zeloratune-helper /usr/lib/zeloratune/zeloratune-helper-read \
         /usr/lib/zeloratune/version /usr/lib/zeloratune/Locales/tr-TR.json /usr/lib/zeloratune/Locales.Linux/tr-TR.json \
         /usr/share/applications/zeloratune.desktop /usr/share/polkit-1/actions/tr.com.ozgunsero.zeloratune.policy \
         /usr/share/icons/hicolor/256x256/apps/zeloratune.png; do
    [ -e "$f" ] || fail "missing $f"
done
[ "$(stat -c '%u %a' /usr/lib/zeloratune/zeloratune-helper)" = "0 755" ] || fail "helper must be root-owned 0755"

echo "== $DISTRO: helper guard"
/usr/lib/zeloratune/zeloratune-helper no-such-verb >/dev/null 2>&1; [ $? -eq 2 ] || fail "unknown verb must be rejected (2)"
/usr/lib/zeloratune/zeloratune-helper-read drop-caches >/dev/null 2>&1; [ $? -eq 4 ] || fail "reader must refuse write verbs (4)"
/usr/lib/zeloratune/zeloratune-helper pkg-remove 'bad;name' >/dev/null 2>&1; [ $? -eq 2 ] || fail "invalid package name must be rejected (2)"
/usr/lib/zeloratune/zeloratune-helper pkg-remove systemd >/dev/null 2>&1; [ $? -eq 3 ] || fail "protected package must be refused (3)"
/usr/lib/zeloratune/zeloratune-helper unit-disable dbus.service >/dev/null 2>&1; [ $? -eq 3 ] || fail "dbus must be refused (3)"
/usr/lib/zeloratune/zeloratune-helper fstrim /etc >/dev/null 2>&1; [ $? -eq 2 ] || fail "fstrim on a non-mount must be rejected (2)"
/usr/lib/zeloratune/zeloratune-helper journal-vacuum 1 >/dev/null 2>&1; [ $? -eq 2 ] || fail "journal-vacuum below 3 days must be rejected (2)"
/usr/lib/zeloratune/zeloratune-helper pkg-cache-clean >/dev/null 2>&1 || fail "pkg-cache-clean failed"

echo "== $DISTRO: diagnose (user)"
id tester >/dev/null 2>&1 || useradd -m tester
mkdir -p /home/tester/.cache/thumbnails/large /home/tester/.config/autostart
head -c 200000 /dev/urandom > /home/tester/.cache/thumbnails/large/a.png
printf '[Desktop Entry]\nType=Application\nName=Test Autostart\nExec=/usr/bin/true\n' > /home/tester/.config/autostart/test.desktop
chown -R tester: /home/tester
su tester -s /bin/bash -c 'HOME=/home/tester XDG_RUNTIME_DIR=/tmp zeloratune --diagnose' > /out/test-$DISTRO.json 2>/tmp/diag.err
code=$?
[ $code -eq 0 ] || { cat /tmp/diag.err | tail -20; fail "diagnose (user) exit $code"; }
grep -q '"failures": 0' /out/test-$DISTRO.json || fail "diagnose reported failures"
grep -q '"system.thumbnail-cache"' /out/test-$DISTRO.json || fail "junk categories missing"

echo "== $DISTRO: diagnose (root)"
zeloratune --diagnose > /out/test-$DISTRO-root.json 2>/tmp/diag-root.err || { tail -20 /tmp/diag-root.err; fail "diagnose (root)"; }

echo "== $DISTRO: no display → clean message"
out=$(su tester -s /bin/bash -c 'env -u DISPLAY -u WAYLAND_DISPLAY HOME=/home/tester zeloratune' 2>&1); [ $? -eq 1 ] || fail "expected exit 1 without display"
echo "$out" | grep -qi "X11\|Wayland" || fail "no-display message missing: $out"

echo "== $DISTRO: remove"
case "$DISTRO" in
    ubuntu|debian|mint) apt-get remove -y -qq zeloratune >/dev/null 2>&1 || fail "apt remove" ;;
    fedora) dnf remove -y -q zeloratune >/dev/null 2>&1 || fail "dnf remove" ;;
    arch) pacman -R --noconfirm zeloratune >/dev/null 2>&1 || fail "pacman -R" ;;
esac
[ ! -e /usr/lib/zeloratune/ZeloraTune ] || fail "files left after removal"

if [ $FAIL -eq 0 ]; then echo "== $DISTRO: PASSED"; else echo "== $DISTRO: FAILED"; fi
exit $FAIL
