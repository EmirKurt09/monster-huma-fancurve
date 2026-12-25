# monster-huma-fancurve

Monster Huma H5 V4.2 için özel fan eğrisi (Windows). Laptopun kendi fan ayarı çok agresif: işlemci 50 °C'yi
görür görmez fan 3000-4500 RPM'e fırlıyor. Bu servis fanı sizin belirlediğiniz sakin bir eğriye göre sürer.

*English summary at the bottom.*

## Ne değişiyor

Aynı makinede ölçülen değerler:

| Durum | Stok firmware | Bu servis (varsayılan eğri) |
| --- | --- | --- |
| Boşta, işlemci ~41 °C | ~1750 RPM | ~870 RPM |
| Birkaç saniyelik 50 °C sıçraması | ~2900 RPM'e çıkar | tepki vermez (6 sn ortalama alır) |
| İşlemci ~60 °C'de kalınca | ~4560 RPM | ~1950 RPM |
| Fanın tam devri | 6800 RPM | 6800 RPM (95 °C'de) |

Fan daha yavaş döndüğü için aynı yükte işlemci stok ayara göre birkaç derece daha sıcak çalışır
(denemede aynı yük altında stok ~51 °C, bu servisle ~57 °C).

## Nasıl çalışıyor

Monster bu model için fan kontrol yazılımı vermiyor, BIOS'ta ayar yok, ACPI tarafındaki fan arayüzü de boş.
Fanı anakart üzerindeki gömülü denetleyici (ITE IT5570) kendi içindeki sabit tabloya göre yönetiyor.

Denetleyici, fan gücünü çipin PWM register'ında tutuyor ve onu her 3 saniyede bir yalnızca 8 birim kendi
hedefine doğru itiyor. Servis bu register'ı saniyede 10 kez kontrol edip kendi eğrisinin istediği değerde
tutuyor. Sıcaklığı işlemcinin kendi sensöründen (MSR) okuyor.

Bunun güzel bir yan etkisi var: servis herhangi bir sebeple durursa (çökme, kaldırma, görev sonlandırma)
firmware fanı birkaç saniye içinde kendi stok davranışına geri götürür. Ayrıca bir "kurtarma" adımı gerekmez.

Donanıma erişim imzalı [PawnIO](https://pawnio.eu) sürücüsü üzerinden yapılır. Teknik ayrıntılar ve
register adresleri: [docs/NOTES.md](docs/NOTES.md).

## Kurulum

Gerekenler: Windows 10/11 x64, yönetici yetkisi, internet. Derleyici Windows'un içinde hazır gelir.

1. Bu depoyu indirin (yeşil **Code** düğmesi → **Download ZIP**) ve bir klasöre açın.
2. **Yönetici olarak** PowerShell açın ve klasöre girin.
3. Şunu çalıştırın:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\install.ps1
```

Betik PawnIO sürücüsünü (yoksa) `winget` ile kurar, PawnIO modüllerini resmi sürümden indirip SHA-256
doğrular, servisi derler, `C:\Program Files\FanCurve` altına kurar ve açılışta SYSTEM olarak çalışan
`FanCurve` adlı zamanlanmış görevi oluşturur.

## Eğriyi ayarlama

Ayar dosyası: `C:\ProgramData\FanCurve\fancurve.cfg` (Not Defteri ile açılır, yönetici gerekmez).
Kaydettiğiniz anda servis yeni ayarı kendisi okur.

```
point 50 900
point 60 1800
point 70 2800
point 80 4000
point 88 5300
point 95 6800

smoothing_seconds 6
hysteresis_c 4
ramp_up_rpm_per_second 150
ramp_down_rpm_per_second 80
```

- `point <sıcaklık °C> <RPM>`: eğri noktası. Noktalar arasında doğrusal geçiş yapılır. İlk noktanın
  altında ilk devir, son noktanın üstünde son devir kullanılır.
- `0` RPM fanı kapatır. Fan 700 RPM altında dönemediği için 1-699 arası değerler 700'e çekilir.
- `smoothing_seconds`: sıcaklığın kaç saniyelik ortalaması alınsın. Anlık sıçramalarda fanın
  bağırmamasını sağlayan ayar budur.
- `hysteresis_c`: fan yavaşlamadan önce sıcaklığın kaç derece düşmesi gerektiği.
- `ramp_*`: fanın saniyede en fazla kaç RPM hızlanıp yavaşlayacağı.

Dosyada hata varsa servis onu reddeder, önceki eğriyle devam eder ve sebebini log'a yazar.

Anlık durum: `C:\ProgramData\FanCurve\status.txt`, log: `C:\ProgramData\FanCurve\fancurve.log`.

```powershell
Get-Content C:\ProgramData\FanCurve\status.txt
```

## Güvenlik sınırları

Ayar dosyasında ne yazarsa yazsın:

- 92 °C ve üstünde fan en az 5900 RPM döner.
- 97 °C ve üstünde fan tam devirde döner.
- Sıcaklık okunamazsa veya denetleyici beklenen çip değilse servis fana dokunmayı bırakır.

İşlemcinin kendi termal koruması (100 °C'de kısma) bu servisten bağımsızdır ve her zaman devrededir.

## Kaldırma

Yönetici PowerShell'de:

```powershell
& "C:\Program Files\FanCurve\uninstall.ps1"
```

Fan birkaç saniye içinde stok davranışına döner. PawnIO sürücüsünü de kaldırmak için:
`winget uninstall namazso.PawnIO`.

## Bilinmesi gerekenler

- Yalnızca **bir** Huma H5 V4.2 üzerinde denendi (BIOS V1.14.X, EC 1.10, i7-1255U). Garanti yoktur,
  kullanım sorumluluğu size aittir.
- Eğrinin 70 °C üstü kısmı uzun süreli ağır yük altında (şarjda) henüz denenmedi. Varsayılan eğri
  sessizliğe öncelik verir; ağır işlerde kasa stok ayara göre daha sıcak olur.
- Kurulum betiği model adını kontrol eder. Başka bir modelde (aynı çip başka bir kanalı kullanıyor
  olabilir) önce yalnızca okuma yapan kontrolü çalıştırın:

```powershell
.\install.ps1 -ProbeOnly
```

  Değerler mantıklıysa `.\install.ps1 -Force` ile kurabilirsiniz; bu durumda risk tamamen sizdedir.

## English summary

A custom fan curve service for the Monster Huma H5 V4.2 laptop on Windows. The stock firmware of the
ITE IT5570 embedded controller ramps the fan to 3000-4500 RPM at 50-60 °C and offers no way to
configure it. The firmware keeps the fan duty in the chip's PWM channel 7 register and only nudges it
by 8 every 3 seconds, so a small service can hold that register at the value of its own curve; when
the service stops, the firmware takes the fan back by itself.

Install from an elevated PowerShell with `.\install.ps1`, edit the curve in
`C:\ProgramData\FanCurve\fancurve.cfg`, remove with `C:\Program Files\FanCurve\uninstall.ps1`.
Hardware access goes through the signed [PawnIO](https://pawnio.eu) driver. Register addresses and
the reverse-engineering notes are in [docs/NOTES.md](docs/NOTES.md). Tested on a single machine; use
at your own risk.

## Lisans

MIT. PawnIO ve modülleri kendi lisanslarıyla (LGPL-2.1) dağıtılır ve kurulum sırasında resmi
kaynaklarından indirilir; bu depoda yer almaz.
