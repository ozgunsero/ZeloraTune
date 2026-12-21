# Copyright 2026 Sero Yazılım
# SPDX-License-Identifier: Apache-2.0
#
# Binary package from the staged tree of build-packages.sh (rpmbuild --define "stage_dir …").
# Fedora 40+ and openSUSE Tumbleweed/Leap 15.6.

%global debug_package %{nil}
%global __strip /bin/true
%global __os_install_post %{nil}
# The self-contained .NET runtime brings its own native libraries; do not derive requirements from them.
%global __requires_exclude_from ^/usr/lib/zeloratune/.*$
%global __provides_exclude_from ^/usr/lib/zeloratune/.*$

Name:           zeloratune
Version:        @VERSION@
Release:        1
Summary:        Zelora Tune with AI - system cleaner and optimizer
License:        Apache-2.0
URL:            https://ozgunsero.com.tr
Requires:       glibc
Requires:       libstdc++
Requires:       zlib
Requires:       libicu
Requires:       fontconfig
Requires:       libX11
Requires:       libICE
Requires:       libSM
Requires:       polkit
Recommends:     udisks2
Recommends:     xdg-utils
Recommends:     zenity
Suggests:       snapper
Suggests:       timeshift
Suggests:       flatpak

%description
A native PC cleanup and optimization suite for Fedora and openSUSE: health
dashboard, storage analyzer, junk cleaner (caches, trash, browser data, dnf or
zypper package cache, journal, unused Flatpak runtimes), duplicate finder,
on-device smart cleanup, startup manager, game mode and an uninstaller for
packages, Flatpak, Snap and AppImage apps. Root operations run through a
polkit-protected helper; everything removed can be restored.

%install
mkdir -p %{buildroot}
cp -a %{stage_dir}/. %{buildroot}/

%post
update-desktop-database -q /usr/share/applications &>/dev/null || :
gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor &>/dev/null || :

%postun
update-desktop-database -q /usr/share/applications &>/dev/null || :
gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor &>/dev/null || :

%files
%license /usr/share/licenses/zeloratune/LICENSE
%doc /usr/share/doc/zeloratune
/usr/bin/zeloratune
/usr/lib/zeloratune
/usr/share/applications/zeloratune.desktop
/usr/share/icons/hicolor/256x256/apps/zeloratune.png
/usr/share/polkit-1/actions/tr.com.ozgunsero.zeloratune.policy
/usr/share/metainfo/tr.com.ozgunsero.zeloratune.metainfo.xml

%changelog
* Mon Oct 19 2026 Sero Yazılım <ozgun@ozgunsero.com.tr> - @VERSION@-1
- First Linux release: Fedora, openSUSE packages.
