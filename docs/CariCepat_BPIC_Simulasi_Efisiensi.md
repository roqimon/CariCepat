# Simulasi Efisiensi & Estimasi Keuntungan (NQI) — CariCepat

> **Dasar Data & Referensi:**
> 1. **UMP/UMR Jakarta 2026:** `Rp 5.729.876 / bulan` *(Kepgub DKI Jakarta No. 1142 Tahun 2025)*.
> 2. **Upah Per Jam (8 jam/hari, 5 hari/minggu):** `Rp 5.729.876 ÷ 173 jam/bulan = Rp 33.120 / jam`.
> 3. **Frekuensi Pencarian Lapangan (Office, Admin, & Mekanik):** **20–30 kali/hari** *(selaras dengan temuan riset McKinsey bahwa pekerja menghabiskan ~1,8 jam/hari untuk mencari informasi, serta observasi langsung aktivitas admin/mekanik yang membuka puluhan dokumen teknis, part book, dan laporan setiap hari)*.

---

## 1. Simulasi Efisiensi (Skala 100 Pengguna, 260 Hari Kerja/Tahun)

| Parameter | Skenario Moderat (20x/hari) | Skenario Intensif (30x/hari) |
| :--- | :--- | :--- |
| **Jumlah Pengguna** | 100 karyawan | 100 karyawan |
| **Hari Kerja / Tahun** *(5 hari × 52 minggu)* | 260 hari | 260 hari |
| **Waktu Pencarian Manual vs CariCepat** | 45 dtk → 3 dtk *(hemat 42 dtk)* | 45 dtk → 3 dtk *(hemat 42 dtk)* |
| **Total Jam Terhemat / Tahun** | **6.066,7 jam / tahun** | **9.100 jam / tahun** |
| **Setara Tenaga Kerja (FTE)** | **±2,9 FTE** | **±4,4 FTE** |
| **Tarif Upah (UMR Jakarta 2026)** | Rp 33.120 / jam | Rp 33.120 / jam |
| **Estimasi Penghematan (Project Benefit)** | **Rp 200.928.000 / tahun** | **Rp 301.392.000 / tahun** |
| **Biaya Implementasi Eksternal** | **Rp 0** | **Rp 0** |
| **NQI (*Project Benefit − Cost*)** | **Rp 200,9 juta / tahun** | **Rp 301,4 juta / tahun** |

---

## 2. Rangkuman Siap Pakai untuk Slide Inovasi BPIC
- **Validasi Masalah:** Pekerja *office*, admin, dan mekanik mencari dokumen teknis, SOP, serta laporan **20–30 kali per hari** (setara ±1,8 jam/hari menurut McKinsey).
- **Simulasi berbasis asumsi, bukan hasil pengukuran runtime:** Jika waktu pencarian turun dari ±45 detik menjadi 3 detik, maka model menghasilkan penghematan **6.066–9.100 jam kerja/tahun** (setara **2,9–4,4 FTE**) atau **Rp 200,9 juta – Rp 301,4 juta/tahun** untuk 100 pengguna. Validasi aktual harus memakai telemetry dan sampling pengguna.
