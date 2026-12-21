# Zelora Tune with AI — Linux

Zelora Tune with AI'nin Linux sürümü. Arayüz (sayfalar, ViewModel'ler, temalar, 5 dil) Windows sürümüyle **aynı
kaynak koddan** derlenir; yalnızca işletim sistemine bağlı katman (`ZeloraTune.Platform.Linux`) ve uygulama
"host"u (`ZeloraTune.App.Linux`) Linux'a özeldir.

## Desteklenen dağıtımlar

| Dağıtım | Sürüm | Paket | Paket yöneticisi | Anlık görüntü | Notlar |
|---|---|---|---|---|---|
| **Ubuntu** | 22.04, 24.04, 25.x | `.deb` | apt / dpkg | Timeshift (isteğe bağlı) | Snap: eski sürümler temizlenir, snap uygulamaları kaldırılır |
| **Debian** | 12, 13 | `.deb` | apt / dpkg | Timeshift (isteğe bağlı) | |
| **Linux Mint** | 21.x, 22.x, LMDE 6 | `.deb` | apt / dpkg | **Timeshift** (varsayılan) | Cinnamon tepsisi, Flatpak |
| **Fedora** | 40+ (dnf5) | `.rpm` | dnf / rpm | Snapper (btrfs) | Vanilla GNOME'da tepsi yok, pencere kapanınca uygulama kapanır |
| **Arch Linux** | rolling | `PKGBUILD` / `.pkg.tar.zst` | pacman | Snapper / Timeshift | `pacman-contrib` varsa `paccache` kullanılır |
| openSUSE (bonus) | Tumbleweed, Leap 15.6 | `.rpm` | zypper / rpm | **Snapper** (varsayılan) | |

Türevler otomatik tanınır: Pop!_OS, Zorin, elementary, KDE neon → Ubuntu; Manjaro, EndeavourOS, CachyOS → Arch;
Nobara, Rocky, Alma → Fedora. Masaüstleri: GNOME, KDE Plasma, Cinnamon, MATE, Xfce, Budgie; X11 ve Wayland.

## Modüller Linux'ta neyi kullanır

| Sayfa | Linux karşılığı |
|---|---|
| Panel | CPU/RAM: `/proc/stat`, `/proc/meminfo` · disk etkinliği: `/proc/diskstats` · S.M.A.R.T.: UDisks2 (D-Bus, parola istemez) · sıcaklık: hwmon · açılış: `systemd-analyze` · güvenlik: AppArmor/SELinux, ufw/firewalld, Secure Boot, bekleyen yeniden başlatma, son paket güncellemesi |
| Depolama | `/proc/self/mounts` + `/sys/block` (bölüm → LUKS → LVM → fiziksel disk) · SSD/NVMe: `fstrim` · yalnızca HDD: `e4defrag`, `btrfs filesystem defragment`, `xfs_fsr` (SSD'de birleştirme hem uygulamada hem yardımcıda engellidir) |
| Gereksiz dosyalar | `/tmp` ve `/var/tmp` (yalnızca size ait normal dosyalar), çöp kutusu (freedesktop, tüm diskler), küçük resimler, yazı tipi ve gölgelendirici önbellekleri, uygulama günlükleri, ~40 tarayıcı (yerel, **Flatpak** ve **Snap** kurulumları dahil), geliştirici önbellekleri (npm, Yarn, pip/uv, NuGet, Go, Cargo) · **root ile:** paket önbelleği (apt/dnf/pacman/zypper), gereksiz bağımlılık paketleri, systemd journal (14 günden eski), çökme dökümleri, eski snap sürümleri · kullanılmayan Flatpak çalışma zamanları |
| Kopya dosyalar / Akıllı temizlik | Ortak motor; "İndirilenler" klasörü XDG `user-dirs.dirs`'ten okunur (Türkçe masaüstünde `~/İndirilenler`) |
| Hız ve başlangıç | XDG autostart (`~/.config/autostart`, `/etc/xdg/autostart`), kullanıcı systemd birimleri, etkin sistem servisleri · etki: `systemd-analyze blame` · kapatma geri alınabilir (`Hidden=true` ya da `systemctl disable`) |
| Oyun modu | Arka plan servisleri/zamanlayıcıları durdurulur (dizinleyici, paket yenileme, fwupd, yazdırma…), arka plan uygulamaları (Discord, Dropbox, Slack…) kapatılır, güç profili "performans" yapılır; kapatınca hepsi geri gelir, çökmede bir sonraki açılışta onarılır |
| Kaldırıcı | Menüde başlatıcısı olan paketler (dpkg/rpm/pacman sahipliği), Flatpak (kullanıcı + sistem), Snap, AppImage · artıklar: `~/.config`, `~/.local/share`, `~/.cache`, `~/.local/state`, `~/.var/app/<id>`, `~/snap/<ad>`, autostart ve menü girdileri |
| Yedekler ve geri yükleme | Karantina (ortak) + **Timeshift / Snapper** anlık görüntüleri |
| Kayıt Defteri | Linux'ta kayıt defteri yoktur; sayfa gizlenir |

## Güvenlik modeli

Uygulama **kullanıcı yetkisiyle** çalışır (Wayland ve çoğu X11 kurulumu root GUI uygulamalarını reddeder).
Sistem geneli işlemler `/usr/lib/zeloratune/zeloratune-helper` üzerinden, **polkit** (`pkexec`) parola istemiyle
yapılır:

* Yardımcı yalnızca sabit bir komut listesi kabul eder ve her argümanı doğrular (paket adı, birim adı, bağlama noktası…).
* Paket kaldırma önce simüle edilir; sistemi ya da masaüstünü götürecekse reddedilir (çıkış kodu 3).
* `dbus`, `systemd-*`, ekran yöneticisi, NetworkManager gibi servisler hiçbir zaman durdurulmaz/kapatılmaz.
* Yalnızca okuma yapan komutlar (anlık görüntü listesi, journal boyutu) `zeloratune-helper-read` ile parolasız çalışır.
* Kural Windows'takiyle aynı: **root olmayan bir sürecin değiştirebileceği hiçbir şey root olarak çalıştırılmaz.**
  Yardımcı yalnızca paketlenmiş konumundan ve kendisi ile tüm üst klasörleri root'a aitse kullanılır. Taşınabilir
  sürümde yardımcı yoktur; root gerektiren kategoriler "yardımcı gerekli" uyarısı gösterir.
* Uygulamanın güvendiği veriler (karantina, oyun modu günlüğü) `~/.local/share/ZeloraTune/Protected` (0700) içindedir;
  klasör başkasına aitse ya da başkaları yazabiliyorsa uygulama açılmaz.

Veriler: ayarlar `~/.config/ZeloraTune`, günlükler `~/.local/share/ZeloraTune`, zamanlanmış temizlik
`~/.config/systemd/user/zeloratune-*.timer` (kullanıcı yetkisiyle, prizdeyken, boşta önceliğiyle).

## Kurulum

```bash
# Ubuntu / Debian / Linux Mint
sudo apt install ./zeloratune_1.5.0.1-1_amd64.deb

# Fedora
sudo dnf install ./zeloratune-1.5.0.1-1.x86_64.rpm

# Arch Linux (artifacts/linux içindeki PKGBUILD ile ya da hazır paketle)
sudo pacman -U zeloratune-1.5.0.1-1-x86_64.pkg.tar.zst

# Taşınabilir (her dağıtım): tek dosya, ilk açılışta "kur" ya da "taşınabilir çalıştır" sorulur
tar xf zeloratune-1.5.0.1-linux-x64.tar.gz && ./zeloratune-1.5.0.1/ZeloraTune
```

Komut satırı (Windows ile aynı): `--install [--install-dir=…] [--desktop-shortcut]`, `--portable`,
`--uninstall [--quiet]`, `--scheduled-clean`, `--low-disk-check`, `--theme=…`, `--language=…`, ve Linux'a özel
**`--diagnose`**: tüm platform servislerini salt okunur çalıştırıp JSON rapor yazar (hata raporlarına ekleyin).

## Derleme

Windows'ta (Docker Desktop):

```powershell
./Linux/docker/run.ps1            # birim testleri + .deb/.rpm/tar.gz + Arch paketi + 5 dağıtımda kurulum testi
./Linux/docker/run.ps1 -Steps test -Distros fedora,arch
```

Linux'ta: `Linux/docker/run.sh` (Docker/Podman) ya da doğrudan `Linux/build/build-packages.sh x64 arm64`
(.NET 10 SDK, `dpkg-deb`, `rpmbuild` gerekir). Geliştirme: `dotnet run --project Linux/src/ZeloraTune.App.Linux`.

Çıktılar `artifacts/linux/` altındadır; her dağıtımın test raporu `test-<dağıtım>.json`.

## Klasör yapısı

```
Linux/
  ZeloraTune.Linux.slnx
  src/ZeloraTune.Platform.Linux/   IPlatform* sözleşmelerinin Linux uygulaması
  src/ZeloraTune.App.Linux/        Linux host'u (ortak UI kaynağını bağlar; Program, tepsi, tek örnek, kabuk)
  tests/ZeloraTune.Platform.Linux.Tests/
  Locales/                         Linux dil katmanı (5 dil): yeni anahtarlar + "Çöp Kutusu" gibi Linux ifadeleri
  packaging/common|deb|rpm|arch    yardımcı betik, polkit politikası, .desktop, metainfo, paket tanımları
  build/build-packages.sh          yayın derlemesi
  docker/                          derleme ve 5 dağıtım test konteynerleri
```
