using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.ApplicationCore.Interfaces;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.SearchProviders.Settings;

public class WindowsSettingsSearchProvider : ISearchProvider
{
    public string Name => "Windows Settings";

    private sealed record SettingEntry(string Title, string Category, string Uri, string Keywords);

    private static readonly IReadOnlyList<SettingEntry> Entries = new SettingEntry[]
    {
        // System
        new("Windows Settings", "Settings Home", "ms-settings:", "pengaturan kontrol panel settings home"),
        new("Display", "System > Display", "ms-settings:display", "layar monitor resolusi resolution brightness kecerahan scale skala"),
        new("Night Light", "System > Display", "ms-settings:nightlight", "cahaya malam blue light filter layar redup"),
        new("Sound", "System > Sound", "ms-settings:sound", "suara audio volume speaker mic microphone input output"),
        new("Notifications", "System > Notifications", "ms-settings:notifications", "notifikasi pemberitahuan alert banner"),
        new("Focus", "System > Focus", "ms-settings:quiethours", "fokus jangan ganggu do not disturb"),
        new("Power & Battery", "System > Power & battery", "ms-settings:powersleep", "baterai daya hemat listrik sleep tidur screen off"),
        new("Battery Saver", "System > Power & battery", "ms-settings:batterysaver", "penghemat baterai hemat daya"),
        new("Storage", "System > Storage", "ms-settings:storagesense", "penyimpanan disk drive kapasitas ruang kosong"),
        new("Multitasking", "System > Multitasking", "ms-settings:multitasking", "snap windows alt tab virtual desktop"),
        new("Activation", "System > Activation", "ms-settings:activation", "aktivasi lisensi windows key"),
        new("Troubleshoot", "System > Troubleshoot", "ms-settings:troubleshoot", "perbaikan masalah diagnosa"),
        new("Recovery", "System > Recovery", "ms-settings:recovery", "pemulihan reset windows backup"),
        new("Remote Desktop", "System > Remote Desktop", "ms-settings:remotedesktop", "rdp jarak jauh remote"),
        new("Clipboard", "System > Clipboard", "ms-settings:clipboard", "papan klip copy paste riwayat"),
        new("About (System Info)", "System > About", "ms-settings:about", "tentang spesifikasi pc ram cpu prosesor versi windows"),

        // Bluetooth & devices
        new("Bluetooth & Devices", "Bluetooth & devices", "ms-settings:bluetooth", "bluetooth perangkat nirkabel wireless pairing"),
        new("Printers & Scanners", "Bluetooth & devices", "ms-settings:printers", "printer scanner cetak pindai"),
        new("Mouse", "Bluetooth & devices > Mouse", "ms-settings:mousetouchpad", "tikus kursor pointer scroll kecepatan"),
        new("Touchpad", "Bluetooth & devices > Touchpad", "ms-settings:devices-touchpad", "trackpad laptop gesture"),
        new("USB", "Bluetooth & devices > USB", "ms-settings:usb", "usb flashdisk port"),
        new("Camera", "Bluetooth & devices > Cameras", "ms-settings:camera", "kamera webcam"),

        // Network & internet
        new("Network & Internet", "Network & internet", "ms-settings:network", "jaringan internet koneksi"),
        new("Wi-Fi", "Network & internet > Wi-Fi", "ms-settings:network-wifi", "wifi nirkabel hotspot wireless"),
        new("Ethernet", "Network & internet > Ethernet", "ms-settings:network-ethernet", "kabel lan jaringan"),
        new("VPN", "Network & internet > VPN", "ms-settings:network-vpn", "vpn virtual private network"),
        new("Mobile Hotspot", "Network & internet > Mobile hotspot", "ms-settings:network-mobilehotspot", "hotspot tethering berbagi wifi"),
        new("Airplane Mode", "Network & internet > Airplane mode", "ms-settings:network-airplanemode", "mode pesawat offline"),
        new("Proxy", "Network & internet > Proxy", "ms-settings:network-proxy", "proxy server"),

        // Personalization
        new("Personalization", "Personalization", "ms-settings:personalization", "personalisasi tampilan tema"),
        new("Background / Wallpaper", "Personalization > Background", "ms-settings:personalization-background", "latar belakang wallpaper gambar"),
        new("Colors & Dark Mode", "Personalization > Colors", "ms-settings:colors", "warna tema gelap dark mode light mode aksen"),
        new("Themes", "Personalization > Themes", "ms-settings:themes", "tema kursor suara"),
        new("Lock Screen", "Personalization > Lock screen", "ms-settings:lockscreen", "layar kunci"),
        new("Start Menu", "Personalization > Start", "ms-settings:personalization-start", "menu start"),
        new("Taskbar", "Personalization > Taskbar", "ms-settings:taskbar", "bilah tugas taskbar tray"),
        new("Fonts", "Personalization > Fonts", "ms-settings:fonts", "huruf font tulisan"),

        // Apps
        new("Installed Apps", "Apps > Installed apps", "ms-settings:appsfeatures", "aplikasi terpasang uninstall hapus program"),
        new("Default Apps", "Apps > Default apps", "ms-settings:defaultapps", "aplikasi bawaan default browser pdf"),
        new("Startup Apps", "Apps > Startup", "ms-settings:startupapps", "startup otomatis boot awal"),
        new("Optional Features", "Apps > Optional features", "ms-settings:optionalfeatures", "fitur opsional tambahan"),

        // Accounts
        new("Accounts & Profile", "Accounts", "ms-settings:yourinfo", "akun profil pengguna user"),
        new("Sign-in Options", "Accounts > Sign-in options", "ms-settings:signinoptions", "sandi password pin sidik jari fingerprint hello"),
        new("Family & Other Users", "Accounts > Other users", "ms-settings:otherusers", "keluarga pengguna lain tambah akun"),

        // Time & language
        new("Date & Time", "Time & language > Date & time", "ms-settings:dateandtime", "tanggal jam waktu zona waktu timezone"),
        new("Language & Region", "Time & language > Language & region", "ms-settings:regionlanguage", "bahasa wilayah negara indonesia inggris"),
        new("Typing & Keyboard", "Time & language > Typing", "ms-settings:typing", "mengetik papan ketik keyboard autocorrect"),

        // Gaming
        new("Game Mode", "Gaming > Game Mode", "ms-settings:gaming-gamemode", "game mode bermain performa"),

        // Accessibility
        new("Accessibility", "Accessibility", "ms-settings:easeofaccess", "aksesibilitas kemudahan akses"),
        new("Text Size", "Accessibility > Text size", "ms-settings:easeofaccess-display", "ukuran teks huruf besar kecil"),
        new("Magnifier", "Accessibility > Magnifier", "ms-settings:easeofaccess-magnifier", "kaca pembesar zoom"),

        // Privacy & security
        new("Privacy & Security", "Privacy & security", "ms-settings:privacy", "privasi keamanan izin"),
        new("Windows Security", "Privacy & security > Windows Security", "ms-settings:windowsdefender", "antivirus defender keamanan virus firewall"),
        new("Location", "Privacy & security > Location", "ms-settings:privacy-location", "lokasi gps"),
        new("Microphone Privacy", "Privacy & security > Microphone", "ms-settings:privacy-microphone", "izin mikrofon mic"),
        new("Camera Privacy", "Privacy & security > Camera", "ms-settings:privacy-webcam", "izin kamera webcam"),
        new("Developer Settings", "Privacy & security > For developers", "ms-settings:developers", "pengembang developer mode"),

        // Windows Update
        new("Windows Update", "Windows Update", "ms-settings:windowsupdate", "pembaruan update cek update windows"),
        new("Update History", "Windows Update > Update history", "ms-settings:windowsupdate-history", "riwayat pembaruan update")
    };

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        string q = query.Trim();
        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var results = new List<SearchResultItem>();

        foreach (var entry in Entries)
        {
            if (cancellationToken.IsCancellationRequested) break;

            int score = ScoreEntry(entry, q, tokens);
            if (score > 0)
            {
                results.Add(new SearchResultItem
                {
                    Title = entry.Title,
                    Subtitle = $"Windows Settings • {entry.Category}",
                    FullPath = entry.Uri,
                    Type = SearchResultType.WindowsSetting,
                    Score = score
                });
            }
        }

        var ordered = results
            .OrderByDescending(r => r.Score)
            .Take(maxResults)
            .ToList();

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(ordered);
    }

    private static int ScoreEntry(SettingEntry entry, string fullQuery, string[] tokens)
    {
        if (entry.Title.Equals(fullQuery, StringComparison.OrdinalIgnoreCase))
            return 1000;

        if (entry.Title.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase))
            return 850;

        if (entry.Title.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
            return 700;

        if (entry.Category.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
            return 550;

        if (entry.Keywords.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
            return 500;

        // Multi-token match across title + category + keywords
        if (tokens.Length > 1)
        {
            string combined = $"{entry.Title} {entry.Category} {entry.Keywords}";
            bool allMatch = tokens.All(t => combined.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (allMatch)
            {
                return 450;
            }
        }

        return 0;
    }
}
