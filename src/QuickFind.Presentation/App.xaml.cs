using System;
using System.Diagnostics;
using System.Windows;
using QuickFind.Presentation.ViewModels;
using QuickFind.SearchProviders.Applications;
using QuickFind.SearchProviders.Everything;
using QuickFind.SearchProviders.Native;
using QuickFind.SearchProviders.Network;
using QuickFind.BackgroundServices;
using QuickFind.WindowsIntegration.Hotkeys;

namespace QuickFind.Presentation;

public partial class App : System.Windows.Application
{
    private static System.Threading.Mutex? _appMutex;
    private NativeFileSearchProvider? _fileSearchProvider;
    private ApplicationSearchProvider? _appProvider;
    private LowLevelKeyboardHook? _keyboardHook;
    private HotkeyPoller? _hotkeyPoller;
    private MainWindow? _mainWindow;
    private MainSearchViewModel? _viewModel;
    private EverythingSearchProvider? _everythingProvider;
    private BackendManager? _backendManager;
    private CustomFolderSearchProvider? _customFolderProvider;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private long _lastFallbackHotkeyTicks;
    private CancellationTokenSource? _startupCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            AppLogger.Log("FATAL AppDomain UnhandledException: " + args.ExceptionObject);
        };
        DispatcherUnhandledException += (s, args) =>
        {
            AppLogger.Log("FATAL DispatcherUnhandledException: " + args.Exception);
            args.Handled = true;
        };

        // Cegah multiple instance berjalan bersamaan (hanya 1 instance yang boleh aktif)
        bool createdNew;
        _appMutex = new System.Threading.Mutex(true, "CariCepat_SingleInstance_Mutex_99", out createdNew);
        if (!createdNew)
        {
            // Jika sudah ada instance lain berjalan, matikan proses kedua
            AppLogger.Log("Mutex not acquired, another instance running. Shutting down.");
            Shutdown();
            return;
        }

        base.OnStartup(e);

        // Keep app alive even when main window is hidden
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 1. Start Everything first. The native whole-drive index stays dormant while
        // Everything is available, avoiding a second full copy of the file tree in RAM.
        _backendManager = new BackendManager("QuickFind");
        _backendManager.StartBackend();
        _everythingProvider = new EverythingSearchProvider("QuickFind");
        // Start the bounded wait in the background so window creation is not held up by the backend.
        // If Everything does not connect promptly, the native provider becomes the fallback.
        _fileSearchProvider = new NativeFileSearchProvider(startIndexing: false);
        var fallbackSearchProvider = _fileSearchProvider;
        var primarySearchProvider = _everythingProvider;
        var startupCts = new CancellationTokenSource();
        _startupCts = startupCts;
        _ = Task.Run(() => QuickFind.ApplicationCore.Services.ProviderFallbackPolicy.StartFallbackWhenPrimaryUnavailableAsync(
                () => (primarySearchProvider.IsConnected || primarySearchProvider.TryConnect())
                      && primarySearchProvider.HasIndexedItems(),
                () => Dispatcher.Invoke(() => fallbackSearchProvider.StartIndexing()),
                maxAttempts: 20,
                retryDelay: TimeSpan.FromMilliseconds(250),
                startupCts.Token));
        _fileSearchProvider.IndexingCompleted += () => Dispatcher.Invoke(() => _viewModel?.RefreshSearchResults());
        _appProvider = new ApplicationSearchProvider();
        _appProvider.RefreshCache();
        _customFolderProvider = new CustomFolderSearchProvider();

        // 2. Create Search Window
        var settings = Services.SettingsService.Load();
        _viewModel = new MainSearchViewModel(_fileSearchProvider, _appProvider, _everythingProvider, _customFolderProvider);
        _mainWindow = new MainWindow
        {
            DataContext = _viewModel
        };
        _mainWindow.UpdateHotkeyBadge();

        // Create the native window even in tray mode so RegisterHotKey has a valid HWND.
        _mainWindow.Show();
        if (settings.StartMinimized) _mainWindow.Hide();

        InitializeTrayIcon();

        // 3. Install Layer 1: Global Low-Level Hook with Keyboard Buffer
        AppLogger.Log("Starting App, installing LowLevelKeyboardHook & HotkeyPoller...");
        _keyboardHook = new LowLevelKeyboardHook();
        _mainWindow.SetKeyboardHook(_keyboardHook);
        _keyboardHook.Install(HandleFallbackHotkey, (c) =>
        {
            Dispatcher.Invoke(() =>
            {
                _mainWindow?.AppendBufferedCharacter(c);
            });
        });

        // 4. Install Layer 2 Fallback: HotkeyPoller (GetAsyncKeyState)
        // Menjamin 100% responsif bahkan jika OS/game/antivirus memblokir WH_KEYBOARD_LL atau RegisterHotKey!
        _hotkeyPoller = new HotkeyPoller(HandleFallbackHotkey);

        ApplyHotkeySettings(settings);
        ConfigureFallbackHotkeyLayers(!_mainWindow.IsGlobalHotkeyRegistered);
        Services.SettingsService.SettingsChanged += newSettings =>
        {
            Dispatcher.Invoke(() =>
            {
                var hotkey = newSettings.GetHotkeyTuple();
                ApplyHotkeySettings(newSettings);
                bool registered = _mainWindow?.ReconfigureGlobalHotkey(hotkey.vkCode, hotkey.alt, hotkey.ctrl, hotkey.shift, hotkey.win) == true;
                ConfigureFallbackHotkeyLayers(!registered);
                _viewModel?.RefreshConfiguredCustomFolders();
                _mainWindow?.UpdateHotkeyBadge();
            });
        };

        AppLogger.Log("OnStartup finished successfully.");
    }

    private void ApplyHotkeySettings(Services.AppSettings settings)
    {
        var (vk, alt, ctrl, shift, win) = settings.GetHotkeyTuple();
        _keyboardHook?.UpdateHotkey(vk, alt, ctrl, shift, win);
        _hotkeyPoller?.UpdateHotkey(vk, alt, ctrl, shift, win);
    }

    private void ConfigureFallbackHotkeyLayers(bool enabled)
    {
        _keyboardHook?.SetFallbackMode(enabled);
        _hotkeyPoller?.SetEnabled(enabled);
        AppLogger.Log(enabled
            ? "RegisterHotKey unavailable; fallback keyboard layers enabled."
            : "RegisterHotKey active; fallback keyboard layers disabled.");
    }

    private void HandleFallbackHotkey()
    {
        long now = Stopwatch.GetTimestamp();
        long previous = System.Threading.Interlocked.Read(ref _lastFallbackHotkeyTicks);
        if (previous != 0 && (now - previous) * 1000.0 / Stopwatch.Frequency < 300)
            return;

        System.Threading.Interlocked.Exchange(ref _lastFallbackHotkeyTicks, now);
        AppLogger.Log("Fallback hotkey triggered.");
        Dispatcher.Invoke(() => _mainWindow?.ToggleVisibility());
    }

    private void InitializeTrayIcon()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "QuickFind • berjalan di latar belakang",
            Visible = true
        };

        _trayIcon.DoubleClick += (s, e) => Dispatcher.Invoke(() => _mainWindow?.ToggleVisibility());

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Buka QuickFind", null, (s, e) => Dispatcher.Invoke(() => _mainWindow?.ToggleVisibility()));
        menu.Items.Add("Pengaturan...", null, (s, e) => Dispatcher.Invoke(() =>
        {
            var win = new SettingsWindow();
            win.ShowDialog();
        }));
        var indexingItem = new System.Windows.Forms.ToolStripMenuItem();
        menu.Opening += (_, _) => indexingItem.Text = _viewModel?.BackgroundIndexingEnabled == true
            ? "Jeda indeks latar belakang" : "Lanjutkan indeks latar belakang";
        indexingItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            if (_viewModel != null) _viewModel.BackgroundIndexingEnabled = !_viewModel.BackgroundIndexingEnabled;
        });
        menu.Items.Add(indexingItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Keluar", null, (s, e) => Dispatcher.Invoke(() => Shutdown()));

        _trayIcon.ContextMenuStrip = menu;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLogger.Log("App OnExit called!");
        _startupCts?.Cancel();
        _startupCts?.Dispose();
        _startupCts = null;
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _hotkeyPoller?.Dispose();
        _keyboardHook?.Dispose();
        _fileSearchProvider?.Dispose();
        _viewModel?.Dispose();
        _everythingProvider?.Dispose();
        _backendManager?.Dispose();
        try
        {
            _appMutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }
        finally
        {
            _appMutex?.Dispose();
            _appMutex = null;
        }
        base.OnExit(e);
    }
}
