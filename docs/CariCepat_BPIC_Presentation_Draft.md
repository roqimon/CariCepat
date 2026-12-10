# Draf Presentasi Inovasi BPIC: CariCepat
**Tagline:** *Smart Knowledge & Document Finder — Dari Pencarian File Terfragmentasi Menjadi Akses Pengetahuan Instan*

---

## Slide 1: Cover / Identitas Inovasi
- **Judul Inovasi:** CariCepat: Smart Knowledge & Document Finder
- **Sub Kategori:** QCC / SI – Operational Excellence (Digitalization)
- **Project Leader / Team:** `[Isi Nama Anda & Tim]`
- **Cabang / Site / Divisi / Dept:** `[Isi Unit Kerja Anda]`

---

## Slide 2: Background (Macro & Micro Condition + Alignment)
### Macro Condition
- **Arah Strategis Perusahaan:** Mendukung tema *"Breaking the Limit"* & *Operational Excellence* melalui digitalisasi proses kerja dan penghilangan aktivitas *non-value added* (waktu tunggu mencari informasi/dokumen).
- **Core Values Alignment:** Mewujudkan organisasi yang **More Reliable, More Responsive, dan More Resourceful** melalui akses informasi teknis & operasional yang cepat.

### Micro Condition (*Brutal Facts* — `[Lengkapi dengan hasil sampling tim Anda]`)
- Karyawan/mekanik/admin berhadapan dengan ribuan file teknis, SOP, *Work Instruction* (WI), laporan, dan arsip di PC lokal maupun *shared folder*.
- **Masalah Nyata:** Pencarian bawaan Windows Explorer lambat, tidak dapat membaca isi teks di dalam PDF tanpa membuka file satu per satu, dan folder bertingkat menyulitkan penemuan dokumen saat dibutuhkan mendesak.
- **Data Sampling (`[Isi hasil survei 10–20 user]`):**
  - Jumlah user terdampak: `[X]` orang
  - Frekuensi mencari dokumen/hari: `[Y]` kali/orang
  - Rata-rata waktu pencarian manual: `[±45–120]` detik/pencarian → Total `[Z]` jam kerja terbuang/tahun.

---

## Slide 3: Mapping Project (Current Process *As-Is* & SMART Target)
### Current Process (*As-Is*)
1. User lupa lokasi folder atau nama persis file → Buka Windows Explorer.
2. Navigasi folder berlapis / mengetik di Windows Search (sering *loading* lama).
3. Membuka beberapa file PDF/dokumen satu per satu untuk mengecek apakah isinya sesuai.
4. **Waste:** *Waiting time*, *motion*, dan risiko *rework* / keterlambatan respons ke *customer* atau tim lapangan.

### Define Target (**SMART**)
- **Specific:** Mengimplementasikan aplikasi desktop **CariCepat** dengan pencarian nama file instan, *full-text search* isi dokumen (`isi:`), dan indeksasi *shared folder*.
- **Measurable:** Menurunkan waktu pencarian dokumen dari `±45 detik` menjadi `< 1 detik` (pengurangan waktu tunggu `≥ 90%`).
- **Achievable:** Dibangun secara internal menggunakan teknologi .NET, Everything SDK, dan `PdfPig` (tanpa lisensi eksternal berbayar).
- **Relevant:** Mendukung efisiensi operasional harian dan pemanfaatan ulang *knowledge* perusahaan.
- **Time-Bound:** Pilot project `[1 bulan]` pada `[1 departemen/cabang]`, dilanjutkan evaluasi dan rollout.

---

## Slide 4: Problem Identification (Fishbone Diagram & 5W2H)
- **Manpower (People):** Kebiasaan menyimpan file dengan penamaan tidak seragam; lupa lokasi penyimpanan.
- **Machine (Tools):** Windows Search bawaan lambat untuk *shared folder* dan tidak menampilkan cuplikan isi PDF secara instan.
- **Method:** Belum ada alat pencarian terpusat yang menggabungkan file lokal, aplikasi, *shared folder*, dan isi dokumen dalam satu *hotkey*.
- **Material (Input):** Ribuan dokumen PDF, Excel, Word, dan laporan teknis tersebar di banyak direktori.
- **Measurement:** Belum ada pencatatan berapa waktu yang habis hanya untuk mencari file.
- **Environment:** Tuntutan kerja cepat di lapangan/kantor membutuhkan akses data *real-time*.

---

## Slide 5: Idea Concept & Arsitektur Solusi
### Fitur Utama CariCepat (Sudah Berjalan Nyata)
1. **Instant File & App Search:** Pencarian nama file & aplikasi dalam hitungan milidetik.
2. **Full-Text Document Search (toggle `Cek Isi`):** Mencari kata kunci langsung di dalam isi PDF & file teks, lengkap dengan cuplikan teks (*snippet*) dan nomor halaman. Sintaks `isi:`/`content:` belum menjadi parser khusus.
3. **Shared / Network Folder Indexing:** Mengindeks folder bersama (NAS / *network share*) agar dokumen tim mudah ditemukan.
4. **Smart Category Filter:** Filter cepat kategori (`PDF`, `Spreadsheet`, `Dokumen`, `Folder`, `Aplikasi`, `Pengaturan`).
5. **Built-in Usage Impact Tracker:** Mencatat total pencarian, kecepatan rata-rata (ms), dan estimasi jam kerja yang dihemat (dapat diekspor ke CSV).

*(Sertakan screenshot aplikasi CariCepat saat menampilkan hasil pencarian `isi:` dan preview PDF di panel kanan).*

---

## Slide 6: Project Plan, Timeline & Budget
- **Timeline (PDCA):**
  - *Plan:* Identifikasi masalah & sampling waktu pencarian manual.
  - *Do:* Pengembangan MVP & upgrade fitur (*Full-Text PDF*, *Network Indexing*, *Telemetry*), lalu *Pilot Project* ke `[10–20]` user.
  - *Check:* Pengumpulan data *telemetry* (CSV) & *User Satisfaction Survey*.
  - *Act:* Standardisasi & perluasan pengguna.
- **Budget / Cost of Implementation:** **Rp 0 (Zero External Investment)** — dikembangkan secara internal memanfaatkan *open-source* dan perangkat eksisting.

---

## Slide 7: Project Result & Potential Benefit (Tangible, Intangible, NQI)
### Tangible Benefit (*Before vs After*)
- **Target, bukan hasil benchmark:** Dari baseline manual `±45 detik` menuju target `< 1 detik`; hasil aktual harus diambil dari telemetry dan benchmark dataset.
- **Pencarian Isi PDF:** Dari harus buka satu per satu → Langsung tampil *snippet* & nomor halaman.
- **Bukti Terukur:** Diekspor langsung dari `ImpactTelemetryTracker` (`impact_telemetry.json` → CSV).

### Financial Benefit (NQI)
- **Asumsi Perhitungan:**
  `[Jumlah User] × [Pencarian/Hari] × [Hari Kerja/Tahun] × [Waktu Hemat/Pencarian] × [Tarif Jam Kerja]`
- **Implementation Cost:** `Rp 0`
- **NQI = Project Benefit − Rp 0** (*High Impact, Zero External Investment*).

### Intangible Benefit (QCDSMP)
- **Quality:** Mengurangi risiko salah ambil versi dokumen/SOP.
- **Cost:** Tanpa biaya lisensi perangkat lunak tambahan.
- **Delivery:** Respons lebih cepat terhadap kebutuhan data tim/customer.
- **Productivity:** Karyawan fokus pada analisis/pekerjaan inti, bukan mencari file.

---

## Slide 8: Standardization & Next Action
- **Standardization:**
  - *Work Instruction (WI)* penggunaan **CariCepat** (shortcut, filter `.pdf` / `.excel`, toggle `Cek Isi`).
  - Penetapan daftar *shared folder* standar yang diindeks di setiap cabang/departemen.
- **Next Action (Controlled Deployment):**
  - **Pilot (Bulan 1):** Uji coba pada `[10–20]` user + evaluasi metrik CSV & survei kepuasan.
  - **Decision Rule:** *GO* ke rollout cabang/departemen lain jika waktu pencarian turun `≥ 80%` dan *user acceptance* `≥ 80%`.
  - **Risk & Mitigation:** Risiko *shared folder* tidak terjangkau (offline) → mitigasi dengan *cache* indeks lokal dan *re-index* otomatis.
