using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Windows;
using QuickFind.Presentation.ViewModels;
using QuickFind.SearchProviders.Applications;
using QuickFind.SearchProviders.Documents;
using QuickFind.SearchProviders.Everything;
using QuickFind.SearchProviders.Native;
using QuickFind.SearchProviders.Network;
using QuickFind.BackgroundServices;
using QuickFind.WindowsIntegration.Hotkeys;
using QuickFind.WindowsIntegration.Ocr;

namespace QuickFind.Presentation;

public partial class App : System.Windows.Application
{
    private const string IpcPipeName = "CariCepat_SingleInstance_IPC_99";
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
    private WindowsOcrTextExtractor? _ocrExtractor;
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
        string? startupFolder = ParseFolderArg(e.Args);
        bool createdNew;
        _appMutex = new System.Threading.Mutex(true, "CariCepat_SingleInstance_Mutex_99", out createdNew);
        if (!createdNew)
        {
            ForwardActivationToRunningInstance(startupFolder);
            AppLogger.Log("Mutex not acquired, forwarded activation to running instance.");
            Shutdown();
            return;
        }

        base.OnStartup(e);

        // Keep app alive even when main window is hidden
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var settings = Services.SettingsService.Load();
        _ocrExtractor = new WindowsOcrTextExtractor();
        DocumentTextExtractor.OptionalImageOcrExtractor = _ocrExtractor.ExtractImageText;
        DocumentTextExtractor.OptionalPdfPageOcrExtractor = _ocrExtractor.ExtractPdfPageText;
        DocumentTextExtractor.EnableOcrExtraction = settings.EnableOcrIndexing;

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
        var backendManager = _backendManager;
        var startupCts = new CancellationTokenSource();
        _startupCts = startupCts;
        // Wait for a really usable Everything index first. An "empty but connected" backend used
        // to look healthy, which suppressed the native fallback and hid newly created files.
        _ = Task.Run(async () =>
        {
            bool everythingUsable;
            try
            {
                everythingUsable = await Services.EverythingBackendBootstrap.EnsureIndexUsableAsync(
                    backendManager,
                    primarySearchProvider,
                    initialWait: TimeSpan.FromSeconds(6),
                    rebuildWait: TimeSpan.FromSeconds(180),
                    cancellationToken: startupCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLogger.Log("Everything bootstrap gagal: " + ex.Message);
                everythingUsable = false;
            }

            if (everythingUsable) return;

            try
            {
                Dispatcher.Invoke(() => fallbackSearchProvider.StartIndexing());
            }
            catch (Exception ex)
            {
                AppLogger.Log("Fallback indeks native gagal dimulai: " + ex.Message);
            }
        });
        _fileSearchProvider.IndexingCompleted += () => Dispatcher.Invoke(() => _viewModel?.RefreshSearchResults());
        _appProvider = new ApplicationSearchProvider();
        _appProvider.RefreshCache();
        _customFolderProvider = new CustomFolderSearchProvider();

        // 2. Create Search Window
        _viewModel = new MainSearchViewModel(_fileSearchProvider, _appProvider, _everythingProvider, _customFolderProvider);
        if (!string.IsNullOrWhiteSpace(startupFolder) && Directory.Exists(startupFolder))
        {
            _viewModel.ActiveScopeFolder = startupFolder;
        }
        _mainWindow = new MainWindow
        {
            DataContext = _viewModel
        };
        _mainWindow.UpdateHotkeyBadge();

        // Create the native window even in tray mode so RegisterHotKey has a valid HWND.
        _mainWindow.Show();
        if (settings.StartMinimized && string.IsNullOrWhiteSpace(startupFolder))
            _mainWindow.Hide();
        else if (!string.IsNullOrWhiteSpace(startupFolder))
            _mainWindow.ShowAndFocus();

        StartIpcServer(startupCts.Token);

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
                DocumentTextExtractor.EnableOcrExtraction = newSettings.EnableOcrIndexing;
                var hotkey = newSettings.GetHotkeyTuple();
                ApplyHotkeySettings(newSettings);
                bool registered = _mainWindow?.ReconfigureGlobalHotkey(hotkey.vkCode, hotkey.alt, hotkey.ctrl, hotkey.shift, hotkey.win) == true;
                ConfigureFallbackHotkeyLayers(!registered);
                _viewModel?.RefreshConfiguredCustomFolders();
                if (_viewModel != null)
                {
                    _viewModel.ResultSourceFilter = newSettings.DefaultSourceFilter;
                    _viewModel.ActiveCategoryFilter = newSettings.DefaultCategoryFilter;
                }
                _mainWindow?.UpdateHotkeyBadge();
                _mainWindow?.ApplyCurrentTheme();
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
            var win = new SettingsWindow(_viewModel);
            if (_mainWindow is { IsVisible: true })
                win.Owner = _mainWindow;
            win.ShowDialog();
            _mainWindow?.ApplyCurrentTheme();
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
        _ocrExtractor?.Dispose();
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

    private static string? ParseFolderArg(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--folder", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1].Trim('"');
            if (args[i].StartsWith("--folder=", StringComparison.OrdinalIgnoreCase))
                return args[i][9..].Trim('"');
        }
        return null;
    }

    private static void ForwardActivationToRunningInstance(string? folder)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", IpcPipeName, PipeDirection.Out);
            client.Connect(800);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(string.IsNullOrWhiteSpace(folder) ? "SHOW" : "FOLDER|" + folder);
        }
        catch { }
    }

    private void StartIpcServer(CancellationToken token)
    {
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(IpcPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var reader = new StreamReader(server);
                    string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    Dispatcher.Invoke(() =>
                    {
                        if (line.StartsWith("FOLDER|", StringComparison.Ordinal) && _viewModel != null)
                        {
                            string folder = line[7..].Trim();
                            if (Directory.Exists(folder))
                            {
                                _viewModel.ActiveScopeFolder = folder;
                                _viewModel.IsContentIndexingEnabled = true;
                            }
                        }
                        _mainWindow?.ShowAndFocus();
                    });
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(250, token).ConfigureAwait(false); }
            }
        }, token);
    }
}
