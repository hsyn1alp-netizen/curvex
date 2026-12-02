# Curvex: SOLIDWORKS 2026 için hibrit yüzey + katı modelleme MCP'si

Curvex, Claude'un SOLIDWORKS'te **aynı parçada hem yüzey hem katı özelliklerle** modelleme yapmasını
sağlar:
- **Serbest formlar yüzeyle kurulur:** boundary, loft, sweep, fill, trim, knit.
- **Basit şekiller katıyla kurulur:** ekstrüzyon, döndürme, kabuk, radyus.

Sonuç; ölçülmüş, doğrulanmış, renklendirilmiş ve STEP'e aktarılmış tek bir katı modeldir.
Profesyonel ürün tasarımı böyle yapılır; Curvex bu iş akışını bir yapay zekâ ajanına taşır.

**Geliştiren: Hüseyin Alp**

> Curvex bağımsız bir açık kaynak projedir; Dassault Systèmes ile bağlantılı değildir, onun tarafından
> desteklenmez veya onaylanmaz. SOLIDWORKS, Dassault Systèmes'in tescilli markasıdır. Curvex'i kullanmak
> için geçerli bir SOLIDWORKS lisansı gerekir.

> **Demo:** Tek prompt'la turboşarj kompresörü. Kanatlar yüzey modellemeyle, gövde katı modellemeyle
> çizildi, sonunda renklendirildi. Gerçek süre 16 dk; video hızlandırılmıştır.
> *(video bağlantısı sürümle birlikte eklenecek)*

English: **[README.md](README.md)** · Mimari: [ARCHITECTURE.md](ARCHITECTURE.md) ·
Lisans bildirimi: [NOTICE.md](NOTICE.md) · Test kanıtları: [docs/TEST_REPORT.md](docs/TEST_REPORT.md)

```
Claude (masaüstü / Code) ──stdio──► Python MCP adaptörü (adapters/claude/server.py, id: curvex)
                                       │  ├─ curvex_compiler (Feature Graph IR, curvex-1.0)
                                       │  └─ tarifler ve şema (cad-planner/)
                                       ▼ REST (localhost:5001)
                            C# yürütme sunucusu (CurvexExecution.exe, .NET 4.8)
                                       ▼ COM
                                 SOLIDWORKS 2026
```

Curvex, **SolidPilot**'un (© 2025–2026 Çağatay Bakan, AGPL-3.0) değiştirilmiş bir sürümüdür.
- Kendi MCP sunucusu olarak çalışır (`curvex`, port 5001).
- Orijinal SolidPilot'u hiç değiştirmez.
- Çalışmak için orijinale ihtiyaç duymaz.

---

## 1. Curvex'i farklı kılan ne?

1. **Önce anlar; "yap, bırak" yoktur.** Her yeni ürün kısa, ürüne özel bir brief ile başlar (`get_recipe('brief')`):
   - Oranları, karakteri, önemli detayları ve önceliği sorar.
   - Varsayılanlarını açıkça yazar.
   - 2–3 tasarım yönü önerir ve seçileni modeller.

   Böylece kullanıcı hangi bilginin sonucu nasıl değiştirdiğini de öğrenir.
2. **Referans ister, sonra karşılaştırır.** Referans görsel zorunlu değildir ama en büyük farkı o
   yaratır. `analyze_surface(mode='silhouette')` modelin dış hattını görselle karşılaştırır ve sapmaları
   mm olarak verir. Ajan tam o yerleri düzeltip yeniden ölçer.
3. **Az çağrı, gereksiz token yok.** Bir tasarım aşamasının tamamı **tek bir Feature Graph** ile
   gönderilir (`submit_feature_graph`): eskiz → yüzeyler → katı → radyus → kabuk → doğrulama → kayıt →
   STEP. Testte daha önce yaklaşık 15 ayrı araç çağrısı süren bir ürün kabuğu tek çağrıda kuruldu.
4. **Her işlemin ikinci yolu vardır.** Fill, trim, untrim gibi araçlar belgelenmiş alternatif rotaları
   sırayla dener. Bir sonuç ancak geometri gerçekten beklendiği gibi değiştiyse kabul edilir. Başarısız
   yazma işlemi otomatik geri alınır. Kararı token tasarrufu değil kalite verir.
5. **Kalite tahmin edilmez, ölçülür.** G0–G3 süreklilik, eğrilik, sapma, eğim ve su geçirmezlik sayısal
   olarak hesaplanır. SOLIDWORKS'ün zebra ve eğrilik ekranlarının bir API'si yoktur.

---

## 2. Neler yapabilir?

| Alan | Araçlar / özellikler |
|---|---|
| **Yüzey modelleme** | `create_surface` (ekstrüde, döndürme, düzlemsel, ofset, ruled, orta yüzey), `sweep_surface`, `loft_surface`, `boundary_surface`, `fill_surface` (kontak / teğet / **eğrilik G2**), `trim_surface`, `extend_surface`, `untrim_surface`, `knit_surface`, `thicken_surface`, `fillet_surface`, `split_surface`, `edit_face` |
| **Eğriler** | `create_curve` (3D spline, denklem spline, XYZ noktaları, helis, izdüşüm, kompozit, kesişim), `modify_spline` |
| **Katı modelleme** | `solid_feature` (ekstrüzyon / kesme, **yüzeye kadar** dahil; döndürme, süpürme, loft), `solid_modify` (kabuk, eğim, pah, **eğrilik sürekli G2** dahil radyus) |
| **Hibrit köprü** | `surface_to_solid` (yüzeyle kesme, knit ile katı, hacim doldurma, intersect), `body_ops` (birleştirme, bölme, aynalama, taşıma/kopyalama ve eksen etrafında çoğaltma, gizleme, silme) |
| **Analiz (salt okunur)** | `analyze_surface`: gövde / yüz / kenar, sağlık, 6 özellikli doğrulama, G0–G3 süreklilik, eğrilik, sapma, eğim, kenar eğriliği, **referans görselle silüet karşılaştırması** |
| **Görünüm** | `set_appearance`: renk + yüzey bitişi hazır ayarları (döküm alüminyum, titanyum, krom, altın, seramik, cam …); gövde, yüz, özellik veya parçanın tamamına |
| **Feature Graph IR** | `submit_feature_graph`: yüzey **ve** katı düğümleri, `rename`, `appearance`, `verify`, `save`, `export`; hepsi tek çağrıda |
| **Temel işler** | 2B/3B eskiz, ölçü, kısıt, referans düzlem, aç / kaydet / STEP-IGES-STL dışa aktar, `get_recipe` (yerleşik modelleme rehberleri) |

Toplam 44 araç. **Kapsam dışı:** teknik resim, montaj, sac metal ve SubD/xShape (masaüstü API'de yok).

---

## 3. Gereksinimler

- Windows 10/11 ve **SOLIDWORKS 2026** (SP4.1'de test edildi; diğer sürümler desteklenmez)
- **Python 3.10+** ([python.org](https://www.python.org); kurulumda *Add python.exe to PATH* işaretli olsun)
- **Visual Studio 2022 Build Tools**, *.NET masaüstü derleme araçları* iş yüküyle
- **.NET Framework 4.8** çalışma zamanı + **4.8 targeting pack** (Build Tools bileşeni)
- **Claude masaüstü uygulaması** (en az bir kez açılmış olmalı) veya **Claude Code**
- İlk derlemede NuGet paketleri için internet bağlantısı

---

## 4. Kurulum (Claude masaüstü, önerilen yol)

1. Sürüm ZIP'ini indirin ve normal bir klasöre açın, örneğin `C:\Curvex`. Başka bir MCP'nin klasörünün
   içine açmayın.
2. **`INSTALL.bat`** dosyasına çift tıklayın. Şunları sırayla yapar:
   - Kendine ait bir Python ortamı (`.venv`) kurar, adaptör paketlerini yükler.
   - .NET 4.8'i kontrol eder; SOLIDWORKS 2026 kurulumunu ve API DLL'lerini bulur.
   - `CurvexExecution.exe`'yi derler, enum değerlerini gerçek `swconst.dll` ile karşılaştırır.
   - Kendi ayarlarını yazar (port 5001).
   - `claude_desktop_config.json`'ı yedekler ve **`curvex`** sunucusunu ekler.

   Kayıt `config\install.log` dosyasına yazılır. Bir hata olursa pencere açık kalır ve sorunu söyler.
3. **Claude'u tamamen kapatın** (sağ alttaki tepsi simgesi → *Çıkış*; pencereyi kapatmak yetmez) ve
   yeniden açın.
4. Yeni bir sohbette bağlayıcılar menüsünü açın: **curvex** listede ve açık olmalı.
5. SOLIDWORKS'ü açın ve şunu yazın: *"Curvex ile ensure_ready çalıştır."* Cevap `READY` olmalı.

**Claude Code kullanıyorsanız:** PowerShell'de `.\install.ps1` çalıştırın (kayıttan önce onay sorar)
veya elle kaydedin:

```powershell
claude mcp add --scope user curvex -- "C:\Curvex\.venv\Scripts\python.exe" "C:\Curvex\adapters\claude\server.py"
```

`claude` bir npm `.ps1` kısayoluysa PowerShell `--` ayırıcısını yutabilir. O zaman aynı komutu
`cmd /c` ile çalıştırın.

**İsteğe bağlı kontrol:** SOLIDWORKS açıkken `.\verify-installation.ps1 -RuntimeSmoke` çalıştırın. Küçük
bir test parçası kurar ve kaydetmeden kapatır.

**Kaldırma:** `.\uninstall.ps1` veya `claude mcp remove curvex --scope user`.

---

## 5. Nasıl prompt verilir? (gerçekten çalışması için)

Curvex'e bir tasarımcının ihtiyaç duyacağı bilgiyi verin. İyi bir prompt'ta şunlar olur:

1. **Araç seçimi:** "Sadece curvex araçlarını kullan."
2. **Brief:** ürün ne, boyutu, karakteri (sportif, antika, minimal), önemli detaylar, yüzey bitişi.
   Eksik bilgiyi Curvex kendisi sorar. Hemen başlamasını istiyorsanız bu soruları prompt'ta cevaplayın.
3. **Koordinat ve birim:** örneğin "Y yukarı, parça Top Plane üzerinde duruyor." Araçlar metre kullanır.
4. **Aşamalar:** tasarımı 3–5 aşamaya bölün ve **her aşama için tek bir `submit_feature_graph`** isteyin.
   Hız ve token tasarrufunu en çok bu sağlar.
5. **Sayısal kalite hedefleri:** "gövde ile kulp arası G2", "1,5 mm et kalınlığı", "katı olarak doğrula".
6. **Teslim:** `.SLDPRT` ve STEP için dosya yolu, sonunda renkler.

Örnek:

```text
Sadece curvex araçlarını kullan. Bir turboşarj kompresörü modelle (SOLIDWORKS, Y yukarı, ölçüler mm):
- Kompresör çarkı: 6 ana + 6 ara kanat, ~40° burulmalı. Her kanadı göbek ve uç eğrileri arasında yüzey
  olarak kur (boundary veya loft), 1,2 mm kalınlaştır, eksen etrafında çoğalt, göbekle birleştir.
- Salyangoz gövde: 360° boyunca Ø8'den Ø36'ya büyüyen kanal, teğet çıkış borusu, flanş.
- Emiş ağzı: döndürülmüş yüzey. Gövde et kalınlığı 3 mm.
Her aşamayı TEK submit_feature_graph çağrısıyla kur. Katı olarak doğrula. Renkler: gövde
cast_aluminum, çark titanium. C:\Calisma\turbo.SLDPRT olarak kaydet ve STEP dışa aktar. Bir düğüm iki
kez başarısız olursa dur; düğümü, aracı ve hatayı yaz.
```

Daha fazla örnek: [`examples/`](examples/).

**İpuçları**
- SOLIDWORKS açık olsun. Claude bir parçaya yazarken aynı parçayı elle değiştirmeyin.
- O sohbette diğer CAD bağlayıcılarını kapatın ki Claude sunucuları karıştırmasın.
- Referans görsel (yandan, düz arka plan) doğruluğu en çok artıran girdidir.
- Uzun süreler normaldir: tam bir ürün 10–20 dakika sürebilir. Demo için ekranı kaydedip hızlandırın.

---

## 6. Kapsam ve kanıt seviyesi (dürüst durum)

SOLIDWORKS 2026 SP4.1 üzerinde gerçek parçalarla doğrulandı. Ayrıntılar ve sayılar
[docs/TEST_REPORT.md](docs/TEST_REPORT.md) dosyasında. **Hiçbir çalışma zamanı sonucu uydurulmamıştır.**

| Durum | Kalemler |
|---|---|
| ✅ Doğrulandı | aşağıda listelenenler dışındaki tüm yüzey araçları; solid_feature, solid_modify (G2 radyus dahil), surface_to_solid, body_ops; silüet dahil analiz; hibrit düğümlü Feature Graph (tek çağrıda 13/13 ürün kurulumu); untrim (yerel ve çekirdek rotası); fill teğet 0,34° / eğrilik G2 |
| 🎬 Turbo demosunda kullanıldı | çok aşamalı hibrit kurulum, kanat çoğaltma, set_appearance |
| ⚠️ Bilinen sorun | create_surface *ruled* (yeni geometrik rota henüz çalışma zamanında denenmedi), create_curve *intersection* (çekirdek rotası henüz denenmedi), ada yüzlerde edit_face *move* (SOLIDWORKS sınırı) |
| ⬜ Henüz denenmedi | reference_image, izdüşüm / kompozit eğriler, trim *mutual* |

Her yazma işleminde şunlar kontrol edilir:
- özellik ağacı farkı,
- yeniden oluşturma sağlığı,
- son koşul: gövde sayısı, topoloji, katı hacim veya yüzey alanındaki değişim.

Başarısız olan özellik otomatik geri alınır. "SOLIDWORKS hata vermedi" tek başına başarı sayılmaz.

---

## 7. SolidPilot ile birlikte çalışma: güvenlik modeli

| | Orijinal SolidPilot | Curvex |
|---|---|---|
| MCP kimliği | `solidpilot` | `curvex` |
| Port | 5000 | 5001 |
| Exe | SolidworksExecution.exe | CurvexExecution.exe |
| Python ortamı | kendi ortamı | `.venv` (ayrı) |
| Derleyici paketi | `pycompiler` | `curvex_compiler` (adı farklı ki biri diğerini gölgelemesin) |

İkisi aynı SOLIDWORKS oturumunu sürer. Curvex şunları yapar (**mutlak karşılıklı dışlama değildir**,
çünkü orijinale dokunulmaz ve orijinal kilidi bilmez):

1. **Adlandırılmış mutex** `Local\SolidPilot.SolidWorks.DocumentWrite`: iki Curvex sunucusunun aynı anda yazmasını engeller.
2. **Durum yoklaması**: her yazmadan önce ve sonra orijinalin salt-okunur `GET /api/tool/state` uç noktası okunur. Değer değiştiyse iki sunucu aynı anda yazmış demektir.
3. **Belge parmak izi**: başlık/yol, özellik sayısı, son özellik, katı/yüzey gövde sayısı ve yüz sayısından oluşur. İki işlem arasında başkası (orijinal MCP, makro ya da siz) belgeyi değiştirdiyse yakalanır.
4. Tespit edilen her durumda yanıt **`CONTENDED`** olur. `phase=before_write|after_write` ve `write_applied=no|yes|unknown` alanları işlemin uygulanıp uygulanmadığını söyler. Ardından **`VERIFICATION_REQUIRED`** kilidi devreye girer: `verify_state` veya `analyze_surface(mode='bodies'|'validate')` belgeyi yeniden okuyana kadar tüm yazmalar reddedilir.
5. **Kör yeniden deneme yoktur.** Adaptör yalnızca bağlantı hatasında (sunucuyu otomatik başlatmak için) ve `INVALID_STATE_VERSION` durumunda yeniden dener.

Kural: iki sunucuyu **aynı belgeye aynı anda** yazdırmayın. Curvex yüzey ve katıyı birlikte yaptığı için tek bir parçada SolidPilot'a ihtiyaç yoktur.

---

## 8. Araçların tam listesi (44)

**Korunan (21):** ensure_ready, open_new_part, open_document, activate_document, save_document,
close_document, verify_state, create_sketch*, edit_sketch, add_sketch_entity*, add_sketch_entities,
add_sketch_constraint, add_dimension, add_reference_geometry*, modify_dimension, edit_feature,
analyze_model, get_selection, export_document, submit_feature_graph, get_recipe
(\* genişletildi: 3D sketch, `spline_3d` / `line_3d` / `point`, eğriye dik düzlem ve 3 noktadan düzlem)

**Yeni (16):**

| Araç | İş |
|---|---|
| `analyze_surface` | Salt-okunur: gövde/yüz/kenar listesi, özellik sağlığı, 6 özellikli doğrulama + sınıflandırma, G0–G3 süreklilik, yüzeyler arası sapma, eğrilik |
| `create_curve` | 3D spline, denklem spline, XYZ'den eğri, izdüşüm, kompozit, helis, kesişim eğrisi |
| `modify_spline` | Spline noktaları, teğet/eğrilik tutamaçları, ağırlıklar, relax/simplify; durum raporu |
| `create_surface` | Düzlemsel, ekstrüzyon, döndürme, öteleme (offset), ruled, orta yüzey |
| `sweep_surface` | Süpürme (profil işaret 1, yol 4, kılavuz 2; dairesel profil) |
| `loft_surface` | Loft (profiller sırayla işaret 1, kılavuzlar 2) |
| `boundary_surface` | Sınır yüzeyi (yön-1 işaret 1, yön-2 işaret 2, eğri başına teğetlik) |
| `fill_surface` | Dolgu yüzeyi (contact/tangent/curvature, kısıt eğrileri) |
| `trim_surface` | Standart / karşılıklı kırpma (tutulacak/silinecek parçalar nokta ile seçilir) |
| `extend_surface` / `untrim_surface` | Uzatma / kırpmayı geri alma |
| `knit_surface` | Dikme (tolerans 0,0001–0,1 mm; katı oluşturma, `require_solid`) |
| `edit_face` | Yüz silme (yamalı/dolgulu), değiştirme, öteleme/taşıma, kesiştirerek katı |
| `fillet_surface` | Yüz kavisi (iki yüz kümesi) veya kenar kavisi |
| `split_surface` | Bölme çizgisi: izdüşüm veya kesişim |
| `thicken_surface` | Kalınlaştırma veya kapalı hacmi doldurma → katı |

**Hibrit modelleme, görünüm ve bakım (7):**

| Araç | İş |
|---|---|
| `solid_feature` | Katı ekstrüzyon / kesme (kör, tümüyle, orta düzlem, sonrakine kadar, **yüzeye kadar**, yüzeyden ofset, gövdeye kadar, noktaya kadar; eğim, başlangıç ofseti, gövde kapsamı), döndürme / döndürerek kesme, süpürme / süpürerek kesme, loft |
| `solid_modify` | Kabuk, eğim (draft), radyus (dairesel G1 veya **eğrilik sürekli G2**), pah |
| `surface_to_solid` | Yüzeyle kesme (Cut with Surface), knit ile katı, kapalı yüzeyi doldurarak katı, intersect ile iç bölge |
| `body_ops` | Gövde gizle/göster, sil/tut, birleştir (ekle/çıkar/ortak), böl, aynala, taşı/kopyala |
| `reference_image` | Aktif çizime fotoğraf/görünüş yerleştirme (Sketch Picture) — eğrileri üzerinden çizmek için |
| `set_appearance` | Renk ve yüzey bitişi: gövde / yüz / özellik / parça; hazır ayarlar veya `#RRGGBB`. Yalnızca görünüm, geometri değişmez |
| `rebuild_execution` | Bakım: C# yürütme sunucusunu kaynaktan yeniden derler ve yeniden başlatır |

`analyze_surface` ayrıca `draft` (çekme yönüne göre yüz başına eğim açısı; pozitif / negatif / eğim
gerekli / iki yönlü) ve `edge_curvature` (eğrilik tarağının sayısal karşılığı: yarıçap, büküm noktası,
eğrilik sıçraması) modlarına sahiptir.

Birimler her yerde **metre ve radyan** cinsindendir. Seçimler JSON dizisi metni olarak verilir:
`'[{"type":"face","index":3}]'`, `'[{"type":"sketch","name":"Taslak1"}]'`,
`'[{"type":"sketch_segment","name":"Spline1@3DSketch1"}]'`. İndisleri
`analyze_surface(mode='faces'|'edges')` verir. Ayrıntılar `get_recipe('surface')` içindedir.

**Başarı tanımı:** bir yazma aracı yalnızca şu durumda `COMPLETED` döner:
- ağaçta yeni bir özellik oluşmuştur,
- bu özelliğin yeniden oluşturma hata kodu temizdir ve özellik bastırılmış değildir,
- aracın son koşulu sağlanmıştır (örneğin bir yüzey gövdesi eklenmiştir).

"SOLIDWORKS hata vermedi" tek başına başarı sayılmaz.

---

## 9. Analiz sonuçlarını okumak

- `validate`, altı özelliği **ayrı ayrı** raporlar:
  1. özellik sağlığı,
  2. geometrik geçerlilik (Check3),
  3. sınır durumu (açık kenar ve döngüler),
  4. kapalılık,
  5. su geçirmezlik,
  6. bağlantılılık.

  Sınıflar şunlardır: `Invalid`, `Valid open`, `Valid disconnected`, `Valid closed sheet` ve `Watertight solid`.
  `verified`, `expect` beklentisine göredir. **Açık bir yüzey geçerlidir.**
- `continuity` sırayla kapılıdır: G0 0,01 mm, G1 0,1°, G2 %5, G3 %10 (G3 bir tahmindir). Kenar başına
  yaklaşık mm başına bir örnek alınır (16–200). `reliable=false` ise sayılar doğrulanmamıştır.
- `deviation`: kırpılmış UV ızgarası kullanılır; açık kenarı aşan noktalar hariç tutulur. En kötü 5 nokta
  inceltilir. Sonuçta maks, P95 ve RMS birlikte okunmalıdır.
- `silhouette`: görünür gövdelerin `view` (right = yan, front, top) görünüşündeki dış hattı
  `reference_image` ile karşılaştırılır. Sonuçta `iou`, en/boy (yükseklik) hatası, istasyon bazında
  üst/alt kenar sapmaları (mm; pozitif = model kenarı daha yüksek), `match.verified` (iou ≥ 0,90 ve maks
  sapma ≤ boyun %2'si), `reliable` ve bir bindirme PNG'si (yeşil ikisi, kırmızı yalnız model, mavi
  yalnız referans) bulunur. Düz arka planlı görsel en iyi sonucu verir; perspektif fotoğraflarda
  güvenilirlik düşer ve sonuç bunu söyler.
- Kısa yanıt: başarılı yazma işlemleri gövde/yüz/hacim/alan için yalnızca **değişeni** (`changed`)
  bildirir. Hatalarda tam kanıt döner. Tam çıktı için ortam değişkeni `CURVEX_VERBOSE=1`.
- SOLIDWORKS'ün zebra, eğrilik ve sapma ekranlarının sayısal bir API'si yoktur. Bu değerler Curvex
  tarafından **hesaplanır**.

---

## 10. Feature Graph IR (submit_feature_graph)

Aşağıdaki gibi bir JSON grafiği gönderilir:

```json
{"version":"curvex-1.0","units":"m","expect":"open","nodes":[
 {"id":"p1","type":"sketch","on":"front","entities":[{"kind":"spline","points":[-0.05,0,0,0.02,0.05,0]}]},
 {"id":"pl","type":"plane","datum":"front","offset":0.08},
 {"id":"p2","type":"sketch","on":{"node":"pl"},"entities":[{"kind":"spline","points":[-0.05,0.01,0,0.03,0.05,0.01]}]},
 {"id":"s1","type":"loft_surface","profiles":[{"node":"p1"},{"node":"p2"}]},
 {"id":"v1","type":"verify","expect":"open"}]}
```

- `verify` ve `continuity_check` düğümleri geometri beklentiyi karşılamazsa yapıyı **başarısız** sayar.
- Hibrit düğümler: `solid_feature`, `solid_modify`, `surface_to_solid`, `body_ops`, `rename`, `appearance`, `save`, `export`. Böylece bir ürün eğrilerden kaydedilmiş STEP dosyasına kadar tek çağrıda kurulur.
- `{"node": "<id>"}` referansları çalışma zamanındaki özellik adlarıyla değiştirilir. Birimler metre / radyan.
- Orijinal SolidPilot'un katı IR sözlüğü (extrude, hole, sheet_metal …) Curvex'te kullanılmaz; katı işlemler `solid_feature` / `solid_modify` düğümleriyle yapılır.

---

## 11. Bilinen sınırlamalar ve teknik notlar

- **Sweep yöntemi.** Ek raporda `ISweepFeatureData` (feature-data) yolu seçilmişti. Ancak bu yolun `CreateDefinition` için gerektirdiği `swFeatureNameID_e` sayısal değeri `swconst.dll` olmadan çevrimdışı doğrulanamadı. Bu yüzden şu an mevcut ve belgelenmiş olan **`InsertSweepSurface3`** kullanılıyor. Bu yöntem "obsolete" olarak işaretli, ama 2026 interop'unda bulunuyor. Feature-data yolu çalışma zamanı doğrulamasından sonra eklenebilir.
- **Doğrulanmamış değerler.** Aşağıdaki değerler kaynaklardan derlendi ama SOLIDWORKS içinde denenmedi:
  - `InsertNetBlend2` Type=2
  - Fill eğrilik kontrol değerleri 0/1/2
  - Trim parça seçim işareti 2
  - Yüz kavisi işaretleri 2/4
  - Split-line işaretleri
  - Mid-surface parametreleri

  Hepsi parametre ile geçersiz kılınabilir (`mark`, `*_mark`, `*_raw`).
- **Loft connector** için SOLIDWORKS API yoktur; bükülme profil nokta sırasıyla kontrol edilir.
- **İndisler kalıcı değildir.** Yüz ve kenar indisleri konumsaldır; topolojiyi değiştiren her adımdan sonra yeniden okuyun.
- **Kapsam.** Curvex tek başına hibrit parça modellemesi için yeterlidir (yüzey + katı özellikler, gövde yönetimi). Teknik resim, montaj ve sac metal araçları yoktur.
- **trim_surface.** Kırpma aracı olarak yüzey gövdesini `{"type":"feature","name":...}` veya gövde spec'i ile verin; parça noktası `{"face":n,"x":..}` ile yüzeye oturtulur. Araç birkaç belgelenmiş seçim yolunu sırayla dener ve yalnızca yüzey alanını gerçekten değiştiren sonucu kabul eder (`details.route`, `details.attempts`). Not: `PostTrimSurface` özellik oluşsa bile null dönebiliyor; araç ağaçtan yeni `TrimRefSurface` özelliğini bulur.
- **fill_surface teğet/eğrilik.** Araç belgelenmiş üç rotayı (VFaces dizileri; contact + `IFillSurfaceFeatureData.SetCurvatureControl`; seçim işaretleri 513/1025) sırayla dener ve sınır boyunca yama ile komşu yüz arasındaki açıyı ölçerek ilk hedefi (0,1°) tutanı kabul eder; hedefe ulaşan yoksa ama en iyisi 1°'nin altındaysa o rota yeniden kurulur ve `below_target` olarak bildirilir. Ölçüm (18.11.2026): eğrilik → G2, 0,016°; teğet → 0,34° (SOLIDWORKS'ün teğet dolgu hassasiyeti). **Pürüzsüz geçiş için `curvature` önerilir.**
- **G2 ölçümü.** `continuity` modunda sınırdaki eğrilik h ve 2h adımlarından Richardson ekstrapolasyonu ile hesaplanır; |Δk| < 1 1/m (R 1 m) G2 sayılır. Doğrulama: eğrilik sürekli radyus G2 geçti (sınırda 0,54 1/m), dairesel R2 radyus doğru şekilde G1 kaldı (500 1/m).
- **Bulgu (orijinalde de geçerli olabilir).** MCP SDK 2.3, düz `RuntimeError` mesajlarını modele "Error executing tool …" olarak maskeliyor. Curvex bu yüzden hataları `ToolError` ile döndürür. Orijinal SolidPilot'a dokunulmadı.

---

## 12. Sorun giderme

| Belirti | Çözüm |
|---|---|
| Bağlayıcılarda `curvex` yok | Claude'u tepsi simgesinden tamamen kapatıp açın; `config\install.log` dosyasına bakın |
| `claude_desktop_config.json bulunamadi` | Claude masaüstü uygulamasını bir kez açıp kapatın, sonra `INSTALL.bat`'ı yeniden çalıştırın |
| `MSBuild bulunamadı` / targeting pack yok | VS 2022 Build Tools'u *.NET masaüstü derleme araçları* ve *4.8 targeting pack* ile kurun |
| `Python 3.10+ bulunamadı` | Python'u kurun (*Add to PATH* işaretli) ve `INSTALL.bat`'ı yeniden çalıştırın |
| `Enum uyuşmazlığı` | `SwLit.cs` içindeki değeri gerçek değerle düzeltin → `python tools\gen_swconst_literals.py` → `.\build.ps1` |
| NuGet paketleri inmiyor | İnternet bağlantısını kontrol edin. Çevrimdışı: `.\build.ps1 -OriginalSolidPilotDir "<orijinal klasör>"` |
| `COM_ATTACH_FAILED` | SOLIDWORKS'ü açın, sonra `ensure_ready` çağırın |
| `CONTENDED` / `VERIFICATION_REQUIRED` | `verify_state` çağırın, sonra devam edin |
| Uzun bir graph sohbette zaman aşımına uğruyor | Aşamayı iki küçük graph'a bölün. Kurulan geometri parçada kalır |
| Port 5001 dolu | `.\install.ps1 -Port 5002 -SkipBuild` |
| Başka bir sorun | Şu dosyaları gönderin: `config\install.log`, `adapters\claude\adapter.log`, `execution\solidworks\CurvexExecution\bin\Release\execution.log` |

---

## 13. Lisans

Curvex'teki değişiklikler ve eklemeler: Copyright (c) 2026 Hüseyin Alp.
Curvex, Çağatay Bakan'ın SolidPilot'unun değiştirilmiş bir sürümüdür ve **AGPL-3.0-only** lisansıyla
dağıtılır (`LICENSE`, `NOTICE.md`). Değiştirilmiş bir sürümü paylaşır ya da ağ üzerinden sunarsanız
kaynak kodunu aynı lisansla sunmanız gerekir (AGPL §13). Kapalı kaynak kullanım için orijinal sahibinden
ayrı bir lisans gerekir. *Bu bölüm hukuki tavsiye değildir.*
