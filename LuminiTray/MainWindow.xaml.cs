using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Windows.Input;
using LibreHardwareMonitor.Hardware;

namespace LuminiTray;

public partial class MainWindow : Window
{
    private readonly SensorMonitor _monitor;
    private readonly DispatcherTimer _timer;
    private readonly ICollectionView _view;
    private string? _category;   // filtro por chip (null = todos)
    private string _search = ""; // filtro por texto

    // Placa de vídeo
    private List<GpuInfo> _gpus = new();
    private GpuInfo? _gpu;

    // Stress test
    private readonly StressTester _stress = new();
    private readonly List<double> _tempHistory = new();
    private const int HistoryLength = 300; // 5 min a 1 amostra/s
    private DateTime _stressStart;
    private TimeSpan _stressDuration;
    private double _tempLimit = 90;
    private float _stressMaxTemp;
    private StressReportData? _lastStressReport;

    // Jogos
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly HowManyFpsClient _fpsApi = new();
    private List<GameRow> _gameRows = new();
    private ListCollectionView? _gameView;
    private CancellationTokenSource? _gameFetch;
    private string _cpuName = "", _gpuName = "";
    private double _cpuIdx = 80, _gpuIdx = 50;

    // Gargalo + overlay
    public sealed record MeterItem(string Label, string Value, double Fraction);
    private readonly FrameMonitor _frames = new();
    private BottleneckSession? _bnSession;
    private double _balanceRatio = 1;
    private OverlayWindow? _overlay;
    private DispatcherTimer? _overlayTimer;
    private bool _overlayReady;
    private const int HotkeyIdOverlay = 0x5245; // "RE"
    private const int HotkeyIdMiniTask = 0x5246; // "RF"
    private const int HotkeyId = HotkeyIdOverlay;

    // RESET BENCH
    private BenchRenderer? _bench;
    private BenchRenderer Bench => _bench ??= new BenchRenderer();
    private System.Windows.Media.Imaging.WriteableBitmap? _benchBitmap;
    private bool _benchInit;
    private bool _gamesInit;
    private bool _ocInit;
    private CancellationTokenSource? _benchCts;
    private DispatcherTimer? _benchTimer;
    private DateTime _benchStart;
    private string _benchPhase = "";
    private DateTime _benchPhaseStart;

    // RESET OTIMIZA
    private List<BackgroundApp> _apps = new();
    private readonly List<Tweak> _tweaks = WindowsTweaks.All(); // só as definições; o estado é lido ao abrir a página
    private bool _optInit;
    private AutoOptimizeService? _autoOptimizeService;

    // Stress de GPU (estilo FurMark)
    private readonly GpuBurn _burn = new();
    private bool _gpuBurnOn;
    private double _gpuTempLimit = 85;
    private float _gpuMaxTemp;
    private readonly List<double> _gpuTempHistory = new();

    private Brush Fg => (Brush)FindResource("Fg");
    private Brush Ink => (Brush)FindResource("Ink");
    private Brush Muted => (Brush)FindResource("Muted");
    private Brush Card => (Brush)FindResource("Card");

    private readonly NavigationHistoryManager _navHistory = new();
    private readonly Dictionary<string, RadioButton> _navButtonsByTag = new(StringComparer.OrdinalIgnoreCase);
    private bool _isNavigatingHistory;


    private readonly bool _isAutoStart;
    private readonly bool _isMinimized;
    private bool _isExiting;
    private bool _isMetricsSubtaskRegistered;
    private Task? _systemInfoLoadTask;
    private Task? _gpuInfoLoadTask;
    private static long _lastTrimMemoryTicks;

    public MainWindow() : this(false, false) { }

    public MainWindow(bool isAutoStart, bool isMinimized)
    {
        _isAutoStart = isAutoStart;
        _isMinimized = isMinimized;

        InitializeComponent();
        if (GrpExplode != null) GrpExplode.IsChecked = false;
        if (GrpGames != null) GrpGames.IsChecked = false;
        if (GrpPerf != null) GrpPerf.IsChecked = false;
        if (GrpPerif != null) GrpPerif.IsChecked = false;
        if (GrpTools != null) GrpTools.IsChecked = false;
        if (GrpMaker != null) GrpMaker.IsChecked = false;
        AdjustWindowScaleForScreen();
        ThemeManager.Apply(_settings.LightTheme, _settings.AccentColorTheme);
        UpdateThemeButton();
        ShowPage("PageDash");

        // Sensores: a lista começa vazia e é preenchida quando a detecção do hardware termina (LoadHardwareAsync).
        SensorRow.ResolveTemperatureBrush = t => GetTempBrush(t);
        _monitor = new SensorMonitor();
        _view = CollectionViewSource.GetDefaultView(_monitor.Rows);
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SensorRow.Hardware)));
        SensorGrid.ItemsSource = _view;
        SystemSub.Text = "Lendo informações do sistema…";
        StatusText.Text = "Detectando o hardware…";

        RefreshDrives();
        TitlePage.Text = "Visão geral";
        UpdateDashboard();
        InitAudioModule();

        _autoOptimizeService = new AutoOptimizeService(_settings);
        _autoOptimizeService.TickCountdown += remaining => Dispatcher.Invoke(() => UpdateAutoOptCountdown(remaining));
        _autoOptimizeService.OptimizationCompleted += res => Dispatcher.Invoke(() => UpdateAutoOptCompleted(res));

        InitNavigationHistory();


        // A janela aparece já; as coletas pesadas (WMI, sensores, GPU) rodam em paralelo fora da thread da janela.
        Loaded += async (_, _) =>
        {
            if (SideVersion != null)
                SideVersion.Text = $"v{typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.16.1"}";

            var mainHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            SubtaskManager.SetMainHwnd(mainHwnd);

            UpdateSensorPollingState();

            if (_settings.AutoOptimizeEnabled)
            {
                SubtaskManager.RegisterSubtask("auto-optimizer", "Lumini Tray - Otimizador em Tempo Real (Auto-Clean)", () =>
                {
                    _autoOptimizeService?.SetEnabled(false);
                    if (ChkAutoOptimizeEnabled != null) ChkAutoOptimizeEnabled.IsChecked = false;
                    SubtaskManager.UnregisterSubtask("auto-optimizer");
                });
            }

            await LoadHardwareAsync();
            if (_settings.LowPowerMode) ApplyLowPowerVisualOptimizations(true);
            EnsureFanControlServiceRunning();
            EnsureSuppressorServiceRunning();
            InitializeWallpaperSlideshowOnStartup();
            try { KeyboardRemapperService.Instance.UpdateRules(_settings.KeyboardRemapEnabled, _settings.KeyRemaps, _settings.ShortcutRemaps, _settings.KeyboardRemapExcludedApps); } catch { }
            _ = Task.Run(() => { try { TaskbarTrayTweaksService.ApplyOnStartupIfActive(); } catch { } });
            if (!_isMinimized && !_settings.StartMinimizedToTray) TriggerAutoUpdateCheck();

            if (_isAutoStart || (_settings.AutoStartWithWindows && _isMinimized))
            {
                await ApplyAutoFeaturesAsync(showToast: true);
            }

            if (_isMinimized)
            {
                TrimMemory();
                CheckPostFormatResumeOnLaunch();
            }
        };

        int _minimizedTicks = 0;
        int _activeTrimTicks = 0;
        int _btAutoTicks = 0;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) =>
        {
            // Durante a cena de GPU as leituras de sensores (NVML/driver) ficam pausadas: cada consulta trava o driver
            // por um instante e aparecia como engasgo no 1% low do benchmark.
            if (_gpuBenchActive) return;

            bool isWindowActive = IsVisible && WindowState != WindowState.Minimized;
            bool isOverlayActive = _overlay != null && _overlay.IsVisible;
            bool isMonitoringRecording = _monitoringLogService != null && _monitoringLogService.IsRunning;
            bool isSensorGridVisible = isWindowActive && ((PageSensors != null && PageSensors.Visibility == Visibility.Visible) ||
                                                          (PageMonitoring != null && PageMonitoring.Visibility == Visibility.Visible) ||
                                                          (PageGpu != null && PageGpu.Visibility == Visibility.Visible));
            bool isSensorOrDashPage = isSensorGridVisible || (isWindowActive && PageDash != null && PageDash.Visibility == Visibility.Visible);
            bool needsFullRead = isOverlayActive || isSensorOrDashPage || isMonitoringRecording;
            bool fanActive = _fanControlService != null && _fanControlService.IsControlActive;

            if (needsFullRead)
            {
                UpdateSensorPollingState();
                await _monitor.RefreshAsync(updateUi: isSensorGridVisible);
            }
            else
            {
                UpdateSensorPollingState();
                if (isWindowActive || fanActive)
                {
                    await _monitor.RefreshEssentialTempsOnlyAsync();
                }
            }

            OnMonitoringOneSecondTick();

            if (!isWindowActive)
            {
                _activeTrimTicks = 0;
                // Se minimizado na bandeja e nem overlay, nem fans, nem monitoramento registrado estão ativos, desliga o timer (0.0% CPU)
                if (!isOverlayActive && !fanActive && !(_monitoringLogService != null && _monitoringLogService.IsRunning))
                {
                    _timer.Stop();
                    TrimMemory();
                    return;
                }

                // Se apenas fans estiverem ativos, estica o intervalo para 2s economizando 50% de ciclos de telemetria
                if (fanActive && !isOverlayActive)
                {
                    if (_timer.Interval != TimeSpan.FromSeconds(2))
                    {
                        _timer.Interval = TimeSpan.FromSeconds(2);
                    }
                }

                // Trim periódico a cada ~30s quando minimizado
                if (++_minimizedTicks >= 15)
                {
                    _minimizedTicks = 0;
                    TrimMemory();
                }
                return;
            }
            _minimizedTicks = 0;
            int targetIntervalSec = _settings.LowPowerMode ? 2 : 1;
            if (_timer.Interval != TimeSpan.FromSeconds(targetIntervalSec))
            {
                _timer.Interval = TimeSpan.FromSeconds(targetIntervalSec);
            }

            if (!AnyBenchRunning && !TestRunning && ++_activeTrimTicks >= 15)
            {
                _activeTrimTicks = 0;
                TrimMemory();
            }

            if (_monitor.IsOpen && needsFullRead) StatusText.Text = $"{_monitor.Rows.Count} sensores · atualizado {DateTime.Now:HH:mm:ss}";
            UpdateSidebarPanel();
            if (PageStress != null && PageStress.Visibility == Visibility.Visible) UpdateStressPanel();
            if (PageGpu != null && PageGpu.Visibility == Visibility.Visible) UpdateGpuLive();
            UpdateCpuSensorWarning();
            if (PageDash != null && PageDash.Visibility == Visibility.Visible) CollectDashSample();
            if ((PageBottleneck != null && PageBottleneck.Visibility == Visibility.Visible) || _bnSession != null) UpdateBottleneck();
            if (PageBench != null && PageBench.Visibility == Visibility.Visible) UpdateBenchLive();
            if (PageOptimize != null && PageOptimize.Visibility == Visibility.Visible) UpdateRamStatus();
            if (PageFanControl != null && PageFanControl.Visibility == Visibility.Visible) UpdateFanUi();

            if (!_settings.BluetoothManualMode && _settings.BluetoothFavoriteAddresses.Count > 0 && ++_btAutoTicks >= 15)
            {
                _btAutoTicks = 0;
                _ = Task.Run(() => BluetoothManagerService.AutoConnectFavoritesIfNeeded(_settings));
            }
        };
        _timer.Start();

        StateChanged += (_, _) =>
        {
            bool max = WindowState == WindowState.Maximized;
            UpdateWindowLayout(max);
            BtnMax.Content = max ? "" : "";
            BtnMax.ToolTip = max ? "Restaurar" : "Maximizar";

            UpdatePeripheralsActivityState();
            UpdateSensorPollingState();

            if (WindowState == WindowState.Minimized)
            {
                ReleaseWallpaperGalleryMemory();
                ReleaseDiskSpaceCache();
                if (!MiniTaskManagerWindow.IsWindowVisible) MiniTaskManagerService.Instance.SetActive(false);
                TrimMemory();
            }
            else if (IsVisible)
            {
                _timer.Interval = TimeSpan.FromSeconds(_settings.LowPowerMode ? 2 : 1);
                if (!_timer.IsEnabled) _timer.Start();
                UpdateSensorPollingState();
                if (PageSystem != null && PageSystem.Visibility == Visibility.Visible)
                    _ = EnsureSystemInfoLoadedAsync();
                if (PageGpu != null && PageGpu.Visibility == Visibility.Visible)
                    _ = EnsureGpuInfoLoadedAsync();
                bool syncGridUi = (PageSensors != null && PageSensors.Visibility == Visibility.Visible) ||
                                  (PageMonitoring != null && PageMonitoring.Visibility == Visibility.Visible) ||
                                  (PageGpu != null && PageGpu.Visibility == Visibility.Visible);
                _ = _monitor.RefreshAsync(updateUi: syncGridUi);
                ScheduleDelayedTrimMemory();
                if (_wasMinimizedForUpdate) TriggerAutoUpdateCheck();
            }
            _wasMinimizedForUpdate = WindowState == WindowState.Minimized;
        };
        Closing += (sender, e) =>
        {
            if (_settings.MinimizeToTrayOnClose && !_isExiting)
            {
                e.Cancel = true;
                WindowState = WindowState.Minimized;
                Hide();
                ReleaseWallpaperGalleryMemory();
                ReleaseDiskSpaceCache();
                if (!MiniTaskManagerWindow.IsWindowVisible) MiniTaskManagerService.Instance.SetActive(false);
                UpdateSensorPollingState();
                TrimMemory();
                Toast("Lumini Tray", "O aplicativo continua rodando na bandeja do sistema.", "\uE718");
                return;
            }

            ExecutePreShutdownCleanup();
        };
        Closed += (_, _) =>
        {
            ExecutePreShutdownCleanup();
            try { Application.Current?.Shutdown(0); } catch { }
            try { Environment.Exit(0); } catch { }
        };
    }

    private bool _shutdownCleanupStarted = false;

    /// <summary>
    /// Encerra completamente o Lumini Tray e todos os seus subprocessos de forma imediata e segura.
    /// </summary>
    public void PerformFullExit()
    {
        _isExiting = true;
        ExecutePreShutdownCleanup();
        try { System.Windows.Forms.Application.DoEvents(); } catch { }
        try { Close(); } catch { }
        try { Application.Current?.Shutdown(0); } catch { }
        try { Environment.Exit(0); } catch { }
    }

    private void ExecutePreShutdownCleanup()
    {
        if (_shutdownCleanupStarted) return;
        _shutdownCleanupStarted = true;
        _isExiting = true;

        // 0. Watchdog definitivo disparado ANTES de qualquer rotina potencialmente bloqueante
        Task.Run(async () =>
        {
            await Task.Delay(800).ConfigureAwait(false);
            try { SubtaskProcessManager.StopAll(); } catch { }
            try { Environment.Exit(0); } catch { }
        });

        // 1. Salvar configurações imediatamente
        try { _settings?.Save(); } catch { }
        try { _audioSettings?.Save(); } catch { }

        // 2. Remover ícones da bandeja imediatamente e bombear mensagens para o Explorer
        try { StopPeripheralBatteryTimers(); } catch { }
        try 
        { 
            _trayManager?.Dispose(); 
            System.Windows.Forms.Application.DoEvents();
        } 
        catch { }

        // 3. Encerrar subprocessos e janelas filhas ANTES do DestroyWindow da janela principal
        try { LivelyWallpaperService.Instance.StopPlayback(); } catch { }
        try { SubtaskProcessManager.StopAll(); } catch { }
        try { SubtaskManager.UnregisterAll(); } catch { }

        // 4. Parar timers e serviços rápidos de UI
        try { KeyboardRemapperService.Instance.Dispose(); } catch { }
        try { _autoOptimizeService?.Stop(); } catch { }
        try { _wallpaperFolderWatcher?.Dispose(); } catch { }
        try { _timer.Stop(); } catch { }
        try { _overlayTimer?.Stop(); } catch { }
        try { _stress.Stop(); } catch { }
        try { _burn.Stop(); } catch { }
        try { _benchCts?.Cancel(); } catch { }
        try { _launchCts?.Cancel(); } catch { }

        // 5. Desregistrar Hotkeys globais
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                UnregisterHotKey(hwnd, HotkeyIdOverlay);
                UnregisterHotKey(hwnd, HotkeyIdMiniTask);
            }
        }
        catch { }

        // 6. Parar hooks de mouse/teclado
        try { _taskbarVolumeHook?.Dispose(); } catch { }
        try { _audioHook?.Dispose(); } catch { }

        // 7. Disparar limpeza pesada de hardware/drivers em background para não travar a thread de UI
        Task.Run(() =>
        {
            try { _fanControlService?.Dispose(); } catch { }
            try { _frames.Dispose(); } catch { }
            try { ShutdownInteg(); } catch { }
            try { _monitor.Dispose(); } catch { }
            try { _gamepadTester.Dispose(); } catch { }
            try { _audioTester.Dispose(); } catch { }
            try { MicrophoneSuppressorService.Instance.Stop(); } catch { }
            try { NetworkDiagnosticsCleanup(); } catch { }
            try { MiniTaskManagerService.Instance.Dispose(); } catch { }
        });

        // 8. Fechar janelas secundárias
        try { _overlay?.Close(); } catch { }
        try { _toast?.Close(); } catch { }
        try { _taskbarVolumeOsd?.Close(); } catch { }
        try { _micOverlay?.Close(); } catch { }
        try { MiniTaskManagerWindow.Instance.Close(); } catch { }
    }

    /// <summary>Coletas na abertura: sensores carregam imediatamente; WMI de Sistema e GPU carregam sob demanda (lazy).</summary>
    private async Task LoadHardwareAsync()
    {
        await LoadSensorsAsync();
        SnapshotUsb();
        TrimMemory(force: true);
        ScheduleDelayedTrimMemory(1200);
    }

    private void ScheduleDelayedTrimMemory(int delayMs = 1200)
    {
        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            try
            {
                if (!AnyBenchRunning && !TestRunning)
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => TrimMemory(force: true));
                }
            }
            catch { }
        });
    }

    private async Task LoadSensorsAsync()
    {
        try { await _monitor.OpenAsync(); }
        catch (Exception ex) { StatusText.Text = $"Sensores indisponíveis: {ex.Message}"; return; }
        await _monitor.RefreshAsync();
        UpdateCpuSensorWarning();
        AddChip("Todos", null, isChecked: true);
        foreach (var c in _monitor.Rows.Select(r => r.Category).Distinct().OrderBy(x => x))
            AddChip(c, c);
        InitFastCpuAndGpuStubs();
        UpdateDashboard();
    }

    /// <summary>
    /// Identifica CPU e GPUs em &lt; 1 ms via LibreHardwareMonitor / Registro / NVML (zero WMI),
    /// suficiente para a Visão Geral, Barra Lateral e Overlay na abertura.
    /// </summary>
    private void InitFastCpuAndGpuStubs()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_cpuName))
            {
                string? lhmCpu = _monitor.Computer.Hardware
                    .FirstOrDefault(h => h.HardwareType == HardwareType.Cpu)?.Name;
                if (string.IsNullOrWhiteSpace(lhmCpu))
                {
                    lhmCpu = Microsoft.Win32.Registry.GetValue(
                        @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                        "ProcessorNameString", null) as string;
                }
                _cpuName = lhmCpu?.Trim() ?? "";
                _cpuIdx = GameCatalog.CpuPerf(_cpuName) ?? 80;
            }

            if (_gpus.Count == 0)
            {
                var nvDevices = Nvml.Devices();
                var stubs = new List<GpuInfo>();
                foreach (var hw in _monitor.Computer.Hardware)
                {
                    if (hw.HardwareType is not (HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel))
                        continue;

                    IntPtr nvHandle = hw.HardwareType == HardwareType.GpuNvidia && nvDevices.Count > 0
                        ? nvDevices[0].Handle
                        : IntPtr.Zero;
                    string vendor = hw.HardwareType switch
                    {
                        HardwareType.GpuNvidia => "NVIDIA",
                        HardwareType.GpuAmd => "AMD",
                        HardwareType.GpuIntel => "Intel",
                        _ => ""
                    };
                    ulong vram = 0;
                    if (nvHandle != IntPtr.Zero && Nvml.MemoryInfo(nvHandle) is Nvml.Memory m)
                        vram = m.Total;

                    stubs.Add(new GpuInfo
                    {
                        Name = hw.Name,
                        Vendor = vendor,
                        NvmlHandle = nvHandle,
                        VramBytes = vram
                    });
                }

                _gpus = stubs.OrderByDescending(g => g.VramBytes).ToList();
            }

            if (_gpus.Count > 0)
            {
                _gpuName = _gpus[0].Name;
                _gpuIdx = GameCatalog.GpuPerf(_gpuName) ?? 50;
                _monitor.InvalidateGpuCache(_gpus[0].Name);
            }
            else
            {
                _gpuIdx = 50;
            }

            InitBottleneckAndOverlay();
        }
        catch { }
    }

    public Task EnsureSystemInfoLoadedAsync()
    {
        if (_systemInfoLoadTask != null) return _systemInfoLoadTask;
        _systemInfoLoadTask = LoadSystemInfoCoreAsync();
        return _systemInfoLoadTask;
    }

    private async Task LoadSystemInfoCoreAsync()
    {
        try
        {
            var info = await Task.Run(SystemInfoCollector.Collect);
            InfoCategories.ItemsSource = info;
            InfoCategories.SelectedIndex = 0;
            _rawSystemSubText = $"{Environment.MachineName} · {info.Count} categorias";
            SystemSub.Text = PrivacyModeService.MaskSensitivePatterns(_rawSystemSubText);
            TrimMemory(force: true);
        }
        catch (Exception ex) { SystemSub.Text = $"Não foi possível ler as informações do sistema: {ex.Message}"; }
    }

    public Task EnsureGpuInfoLoadedAsync()
    {
        if (_gpuInfoLoadTask != null) return _gpuInfoLoadTask;
        _gpuInfoLoadTask = LoadGpuInfoCoreAsync();
        return _gpuInfoLoadTask;
    }

    private async Task LoadGpuInfoCoreAsync()
    {
        try { _gpus = await Task.Run(GpuInfoCollector.Collect); }
        catch { _gpus = new(); }
        GpuChips.Children.Clear();
        for (int i = 0; i < _gpus.Count && _gpus.Count > 1; i++)
        {
            var g = _gpus[i];
            var chip = new RadioButton { Content = g.Name, GroupName = "Gpu", Style = (Style)FindResource("Chip"), IsChecked = i == 0 };
            chip.Checked += (_, _) => ShowGpu(g);
            GpuChips.Children.Add(chip);
        }
        if (_gpus.Count > 0)
        {
            _gpuName = _gpus[0].Name;
            _gpuIdx = GameCatalog.GpuPerf(_gpuName) ?? 50;
            _monitor.InvalidateGpuCache(_gpus[0].Name);
            ShowGpu(_gpus[0]);
        }

        if (_gamesInit) InitGames();
        if (!_overlayReady) InitBottleneckAndOverlay();
        if (_ocInit) InitOc();
        UpdateDashboard();
        TrimMemory(force: true);
    }

    // ---------------- Sensores da CPU (PawnIO) ----------------

    /// <summary>Mostra o aviso no menu quando temperatura/consumo da CPU não respondem, com o motivo provável.</summary>
    private void UpdateCpuSensorWarning()
    {
        if (!_monitor.IsOpen) return; // ainda detectando: não acusar falta de sensor antes da hora
        var p = _monitor.DiagnoseCpuSensors();
        CpuSensorWarn.Visibility = p == SensorMonitor.CpuSensorProblem.None ? Visibility.Collapsed : Visibility.Visible;
        CpuSensorWarnText.Text = p switch
        {
            SensorMonitor.CpuSensorProblem.NotElevated => "Sem permissão de administrador.",
            SensorMonitor.CpuSensorProblem.PawnIOMissing => "Falta o driver PawnIO.",
            SensorMonitor.CpuSensorProblem.ReadFailed => "O driver não respondeu.",
            _ => ""
        };
    }

    private void BtnFixCpuSensors_Click(object sender, RoutedEventArgs e)
    {
        var p = _monitor.DiagnoseCpuSensors();
        string why = SensorMonitor.Explain(p);
        if (p != SensorMonitor.CpuSensorProblem.PawnIOMissing)
        {
            MessageBox.Show(why, "Lumini Tray", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // winget vem com o Windows 11 e com o Windows 10 atualizado (App Installer).
        string winget = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                               @"Microsoft\WindowsApps\winget.exe");
        if (!System.IO.File.Exists(winget))
        {
            MessageBox.Show(why + "\n\nO instalador de pacotes do Windows (winget) não foi encontrado neste PC. " +
                            "Atualize o \"Instalador de Aplicativo\" pela Microsoft Store e use o botão de novo, " +
                            "ou instale o PawnIO (autor: namazso) manualmente.",
                            "Lumini Tray", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var r = MessageBox.Show(why + "\n\nInstalar o PawnIO agora? Vai abrir uma janela com o instalador do Windows (winget). " +
                                "Quando terminar, feche o Lumini Tray e abra de novo.",
                                "Lumini Tray", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
            "/k winget install --id namazso.PawnIO -e --accept-package-agreements --accept-source-agreements" +
            " && echo. && echo Pronto! Feche esta janela e reabra o Lumini Tray.")
        { UseShellExecute = true });
    }

    // ---------------- Janela / navegação ----------------

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    
    private void InitNavigationHistory()
    {
        var navRadios = new[]
        {
            NavSettings, NavDash, NavSystem, NavSensors, NavGpu, NavDisks, NavEnergy, NavNet,
            NavLauncher, NavGames, NavBottleneck, NavOverlay, NavBench, NavStress, NavOc,
            NavOptimize, NavPerifTeclado, NavPerifMouse, NavPerifMonitor, NavPerifAudio,
            NavPerifMic, NavPerifGamepad, NavApps, NavUninstaller, NavStartup, NavDriver, NavDiskTools,
            NavRestore, NavPostFormat, NavWindowsRepair, NavBackup, NavFanControl, NavWindowsDebloat, NavSuppressor,
            NavMakerPorts, NavMakerDrv
        };

        foreach (var rb in navRadios)
        {
            if (rb?.Tag is string tag)
            {
                _navButtonsByTag[tag] = rb;
            }
        }

        _navHistory.Push("PageDash");
        UpdateNavButtonsState();
    }

    private void NavigateTo(string targetPage)
    {
        if (string.IsNullOrEmpty(targetPage)) return;

        _isNavigatingHistory = true;
        try
        {
            if (_navButtonsByTag.TryGetValue(targetPage, out var radio) && radio != null)
            {
                radio.IsChecked = true;
            }
            else
            {
                ShowPage(targetPage);
                TitlePage.Text = NavigationHistoryManager.GetFriendlyPageTitle(targetPage);
            }
        }
        finally
        {
            _isNavigatingHistory = false;
            UpdateNavButtonsState();
        }
    }

    public void NavigateBack()
    {
        if (_navHistory.CanGoBack)
        {
            string? target = _navHistory.GoBack();
            if (!string.IsNullOrEmpty(target))
                NavigateTo(target);
        }
    }

    public void NavigateForward()
    {
        if (_navHistory.CanGoForward)
        {
            string? target = _navHistory.GoForward();
            if (!string.IsNullOrEmpty(target))
                NavigateTo(target);
        }
    }

    private void BtnNavBack_Click(object sender, RoutedEventArgs e)
    {
        NavigateBack();
    }

    private void BtnNavForward_Click(object sender, RoutedEventArgs e)
    {
        NavigateForward();
    }

    private void UpdateNavButtonsState()
    {
        if (BtnNavBack == null || BtnNavForward == null) return;

        bool canBack = _navHistory.CanGoBack;
        bool canForward = _navHistory.CanGoForward;

        BtnNavBack.IsEnabled = canBack;
        BtnNavForward.IsEnabled = canForward;

        if (canBack)
        {
            string? prevPage = _navHistory.PeekBack();
            string prevTitle = !string.IsNullOrEmpty(prevPage)
                ? NavigationHistoryManager.GetFriendlyPageTitle(prevPage)
                : "Página anterior";
            BtnNavBack.ToolTip = $"Voltar para {prevTitle} (Alt+Seta Esquerda / Botão Voltar do Mouse)";
        }
        else
        {
            BtnNavBack.ToolTip = "Voltar (Nenhum histórico anterior)";
        }

        if (canForward)
        {
            string? nextPage = _navHistory.PeekForward();
            string nextTitle = !string.IsNullOrEmpty(nextPage)
                ? NavigationHistoryManager.GetFriendlyPageTitle(nextPage)
                : "Próxima página";
            BtnNavForward.ToolTip = $"Avançar para {nextTitle} (Alt+Seta Direita / Botão Avançar do Mouse)";
        }
        else
        {
            BtnNavForward.ToolTip = "Avançar (Nenhum histórico posterior)";
        }
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if (e.XButton1 == MouseButtonState.Pressed)
        {
            if (_navHistory.CanGoBack)
            {
                NavigateBack();
                e.Handled = true;
                return;
            }
        }
        else if (e.XButton2 == MouseButtonState.Pressed)
        {
            if (_navHistory.CanGoForward)
            {
                NavigateForward();
                e.Handled = true;
                return;
            }
        }
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && (e.SystemKey == Key.Left || e.Key == Key.Left))
        {
            if (_navHistory.CanGoBack)
            {
                NavigateBack();
                e.Handled = true;
                return;
            }
        }
        else if (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && (e.SystemKey == Key.Right || e.Key == Key.Right))
        {
            if (_navHistory.CanGoForward)
            {
                NavigateForward();
                e.Handled = true;
                return;
            }
        }
        else if (e.Key == Key.Back && e.KeyboardDevice.Modifiers == ModifierKeys.None)
        {
            var focused = FocusManager.GetFocusedElement(this);
            if (focused is not System.Windows.Controls.Primitives.TextBoxBase && focused is not PasswordBox)
            {
                if (_navHistory.CanGoBack)
                {
                    NavigateBack();
                    e.Handled = true;
                    return;
                }
            }
        }

        base.OnPreviewKeyDown(e);
    }

    
    private async void CheckPostFormatResumeOnLaunch()
    {
        try
        {
            var saved = await PostFormatManager.LoadSessionAsync();
            if (saved != null && saved.HasUnfinishedWork && BrdPostFormatResumeBanner != null && TxtPostFormatResumeBanner != null)
            {
                BrdPostFormatResumeBanner.Visibility = Visibility.Visible;
                TxtPostFormatResumeBanner.Text = $"Instalação pós-formatação pausada detectada: {saved.CompletedItems} de {saved.TotalItems} itens concluídos.";
            }
        }
        catch { }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageSystem == null) return; // disparado durante InitializeComponent
        if (sender is not FrameworkElement item || item.Tag is not string page || string.IsNullOrWhiteSpace(page)) return; // cabeçalhos de grupo não têm Tag

        try
        {
            if (!_isNavigatingHistory && !string.IsNullOrEmpty(page) && _navHistory != null)
            {
                _navHistory.Push(page);
                UpdateNavButtonsState();
            }

            ShowPage(page);

            // Abre a categoria da página (ex.: quando o painel pula direto para o Benchmark)
            // e mostra "CATEGORIA · página" na barra de título.
            string name = item is ContentControl { Content: Panel panel }
                ? panel.Children.OfType<TextBlock>().LastOrDefault()?.Text ?? "" : "";
            if (item.Parent is FrameworkElement { Name: var items } && items.EndsWith("Items")
                && FindName(items[..^5]) is System.Windows.Controls.Primitives.ToggleButton group)
            {
                group.IsChecked = true;
                name = $"{group.Content} · {name}";
            }
            if (TitlePage != null) TitlePage.Text = name;

            // Algumas páginas carregam dados só quando abertas.
            switch (page)
            {
                case "PageDash": UpdateDashboard(); break;
                case "PageSystem": _ = EnsureSystemInfoLoadedAsync(); break;
                case "PageSensors":
                    _monitor.SyncRowsToUi();
                    break;
                case "PageGpu":
                    _monitor.SyncRowsToUi();
                    _ = EnsureGpuInfoLoadedAsync();
                    break;
                case "PageGames":
                    EnsureGamesInitialized();
                    break;
                case "PageBench":
                    EnsureBenchInitialized();
                    break;
                case "PageStress":
                    _ = EnsureGpuInfoLoadedAsync();
                    break;
                case "PageMonitoring":
                    _monitor.SyncRowsToUi();
                    InitMonitoringPage();
                    break;
                case "PageDisks": RefreshDiskHealth(); break;
                case "PageDiskTools": InitDiskSpaceAnalyzer(); break;
                case "PageEnergy": RefreshEnergy(); break;
                case "PageOc": EnsureOcInitialized(); UpdateOcGpuState(); UpdateRecentErrors(); break;
                case "PageInteg":
                    if (TabSettingsInteg != null) TabSettingsInteg.IsChecked = true;
                    InitInteg();
                    break;
                case "PageLauncher": InitLauncher(); break;
                case "PageDriver": InitDriver(); InitDdu(); break;
                case "PageApps": InitApps(); break;
                case "PageUninstaller": InitUninstaller(); break;
                case "PageMakerPorts": ScanUsb(); break;
                case "PageMakerDrv": InitMakerDrivers(); break;
                case "PageOptimize": InitOptimize(); break;
                case "PageRestore": InitRestorePage(); break;
                case "PageBackup": InitBackupPage(); break;
                case "PageWallpapers":
                    if (TabSettingsWallpapers != null) TabSettingsWallpapers.IsChecked = true;
                    InitWallpapers();
                    break;
                case "PageAudio":
                    if (TabSettingsAudio != null) TabSettingsAudio.IsChecked = true;
                    RefreshAudioUi();
                    break;
                case "PagePerifericos":
                case "PagePerifTeclado":
                case "PagePerifMouse":
                case "PagePerifMonitor":
                case "PagePerifAudio":
                case "PagePerifMic":
                case "PagePerifGamepad":
                case "PagePerifDevices":
                    InitPerifericosPage();
                    break;
                case "PageSettings": InitSettingsPage(); if (TabSettingsGeneral?.IsChecked == true) ScanStartup(); break;
                case "PageFanControl": InitFanControlPage(); break;
                case "PageNet": InitNetworkDiagnostics(); break;
                case "PageWindowsDebloat": InitWindowsDebloatPage(); break;
                case "PageTweaks": InitTweaksPage(); break;
                case "PageSuppressor": InitSuppressorPage(); break;
                case "PageStartup": InitStartupPage(); break;
                case "PagePostFormat": InitPostFormatPage(); break;
                case "PageWindowsRepair": InitWindowsRepairPage(); break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Nav_Checked] Erro ao navegar para '{page}': {ex}");
        }
    }

    private void ShowPage(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            if (name == "PageWallpapers")
            {
                ShowPage("PageSettings");
                if (TabSettingsWallpapers != null) TabSettingsWallpapers.IsChecked = true;
                return;
            }

            if (name == "PageInteg")
            {
                ShowPage("PageSettings");
                if (TabSettingsInteg != null) TabSettingsInteg.IsChecked = true;
                InitInteg();
                return;
            }
            if (name == "PageAudio")
            {
                ShowPage("PageSettings");
                if (TabSettingsAudio != null) TabSettingsAudio.IsChecked = true;
                return;
            }

            if (name.StartsWith("PagePerif") && name != "PagePerifericos")
            {
                ShowPage("PagePerifericos");
                InitPerifericosPage();
                ShowPerifPanel(name);
                return;
            }

            if (!name.StartsWith("PagePerif"))
            {
                StopUfoAnimation();
                _audioTester?.StopMicCapture();
            }

            if (name != "PageSuppressor")
            {
                _suppressorMeterTimer?.Stop();
            }

            if (name != "PageDiskTools")
            {
                ReleaseDiskSpaceCache();
            }

            var pages = new FrameworkElement?[] { PageDash, PageSystem, PageSensors, PageMonitoring, PageGpu, PageGames, PageBottleneck, PageOverlay, PageBench, PageOptimize, PageOc, PageLauncher, PageDriver, PageApps, PageUninstaller, PageStartup, PageMakerPorts, PageMakerDrv, PageDisks, PageDiskTools, PageRestore, PageBackup, PageEnergy, PageNet, PageStress, PageSettings, PagePerifericos, PageFanControl, PageWindowsDebloat, PageTweaks, PageSuppressor, PagePostFormat, PageWindowsRepair };
            foreach (var p in pages)
            {
                if (p != null)
                {
                    bool match = string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase);
                    p.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                }
            }

            UpdatePeripheralsActivityState();
            UpdateSensorPollingState();
            EnsureFramesLifecycle();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ShowPage] Erro ao exibir '{name}': {ex}");
        }
    }

    public void UpdateSensorPollingState()
    {
        bool isWindowActive = IsVisible && WindowState != WindowState.Minimized;
        bool isOverlayActive = _overlay != null && _overlay.IsVisible;
        bool isMonitoringRecording = _monitoringLogService != null && _monitoringLogService.IsRunning;
        bool isSensorOrDashPage = isWindowActive && ((PageDash != null && PageDash.Visibility == Visibility.Visible) ||
                                                     (PageSensors != null && PageSensors.Visibility == Visibility.Visible) ||
                                                     (PageMonitoring != null && PageMonitoring.Visibility == Visibility.Visible));
        bool needsFullRead = isOverlayActive || isSensorOrDashPage || isMonitoringRecording;

        if (needsFullRead)
        {
            if (!_isMetricsSubtaskRegistered)
            {
                _isMetricsSubtaskRegistered = true;
                SubtaskManager.RegisterSubtask("metrics-monitor", "Lumini Tray - Monitor de Hardware", () =>
                {
                    _isMetricsSubtaskRegistered = false;
                    SubtaskManager.UnregisterSubtask("metrics-monitor");
                });
            }
        }
        else
        {
            if (_isMetricsSubtaskRegistered)
            {
                _isMetricsSubtaskRegistered = false;
                SubtaskManager.UnregisterSubtask("metrics-monitor");
            }
        }
    }

    private void BtnToolDiskSpace_Click(object sender, RoutedEventArgs e)
    {
        if (DiskViewSpace == null) return;
        DiskViewSpace.Visibility = Visibility.Visible;
        DiskViewQuickClean.Visibility = Visibility.Collapsed;
        DiskViewBadBlocks.Visibility = Visibility.Collapsed;
        BtnToolDiskSpace.Style = (Style)FindResource("PrimaryButton");
        BtnToolDiskClean.Style = (Style)FindResource("OutlineButton");
        BtnToolDiskBadBlocks.Style = (Style)FindResource("OutlineButton");
        InitDiskSpaceAnalyzer();
    }

    private void BtnToolDiskClean_Click(object sender, RoutedEventArgs e)
    {
        if (DiskViewQuickClean == null) return;
        DiskViewSpace.Visibility = Visibility.Collapsed;
        DiskViewQuickClean.Visibility = Visibility.Visible;
        DiskViewBadBlocks.Visibility = Visibility.Collapsed;
        BtnToolDiskSpace.Style = (Style)FindResource("OutlineButton");
        BtnToolDiskClean.Style = (Style)FindResource("PrimaryButton");
        BtnToolDiskBadBlocks.Style = (Style)FindResource("OutlineButton");
        RefreshQuickClean();
    }

    private void BtnToolDiskBadBlocks_Click(object sender, RoutedEventArgs e)
    {
        if (DiskViewBadBlocks == null) return;
        DiskViewSpace.Visibility = Visibility.Collapsed;
        DiskViewQuickClean.Visibility = Visibility.Collapsed;
        DiskViewBadBlocks.Visibility = Visibility.Visible;
        BtnToolDiskSpace.Style = (Style)FindResource("OutlineButton");
        BtnToolDiskClean.Style = (Style)FindResource("OutlineButton");
        BtnToolDiskBadBlocks.Style = (Style)FindResource("PrimaryButton");
        InitDisksHealthView();
    }

    private void BtnDiskTabHealth_Click(object sender, RoutedEventArgs e)
    {
        if (DiskViewHealth == null) return;
        DiskViewHealth.Visibility = Visibility.Visible;
    }

    private void BtnDiskTabSpace_Click(object sender, RoutedEventArgs e) => BtnToolDiskSpace_Click(sender, e);
    private void BtnDiskTabQuickClean_Click(object sender, RoutedEventArgs e) => BtnToolDiskClean_Click(sender, e);
    private void BtnDiskTabBadBlocks_Click(object sender, RoutedEventArgs e) => BtnToolDiskBadBlocks_Click(sender, e);

    private void BtnDriverTabInventory_Click(object sender, RoutedEventArgs e)
    {
        if (DriverViewInventory == null) return;
        DriverViewInventory.Visibility = Visibility.Visible;
        DriverViewDdu.Visibility = Visibility.Collapsed;
        BtnDriverTabInventory.Style = (Style)FindResource("PrimaryButton");
        BtnDriverTabDdu.Style = (Style)FindResource("OutlineButton");
    }

    private void BtnDriverTabDdu_Click(object sender, RoutedEventArgs e)
    {
        if (DriverViewDdu == null) return;
        DriverViewInventory.Visibility = Visibility.Collapsed;
        DriverViewDdu.Visibility = Visibility.Visible;
        BtnDriverTabInventory.Style = (Style)FindResource("OutlineButton");
        BtnDriverTabDdu.Style = (Style)FindResource("PrimaryButton");
        InitDdu();
    }

    // ---------------- Sistema ----------------

    private void InfoCategories_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (InfoCategories.SelectedItem is not InfoNode node) return;
        InfoTitle.Text = node.Header;
        InfoDetails.ItemsSource = node.Children;
        bool storage = node.Header == "Armazenamento";
        DrivesPanel.Visibility = storage ? Visibility.Visible : Visibility.Collapsed;
        if (storage) RefreshDrives();

        bool isPsu = node.Header.StartsWith("Calculadora de Fonte");
        if (PsuCalculatorPanel != null)
        {
            PsuCalculatorPanel.Visibility = isPsu ? Visibility.Visible : Visibility.Collapsed;
            InfoDetails.Visibility = isPsu ? Visibility.Collapsed : Visibility.Visible;
            if (isPsu)
            {
                try
                {
                    InitPsuCalculator();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine($"[PSU] Erro ao carregar painel da Calculadora de Fonte: {ex}");
                }
            }
        }
    }

    // ---------------- Unidades e dispositivos conectados ----------------

    private List<DriveCard> _drives = new();
    private Dictionary<string, UsbDevice> _usbPresent = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastVolumeEvent = DateTime.MinValue;
    private DispatcherTimer? _usbDebounce;
    private ToastWindow? _toast;

    private async void RefreshDrives()
    {
        _drives = await Task.Run(DriveMap.Read);
        DriveCards.ItemsSource = _drives;
        long total = _drives.Sum(d => d.Total), free = _drives.Sum(d => d.Free);
        DrivesSummary.Text = $"{_drives.Count} unidades · {DriveCard.Fmt(free)} livres de {DriveCard.Fmt(total)}";
    }

    private void Toast(string title, string text, string icon)
    {
        AddEvent(icon, title, text.Split('\n')[0], "");
        _toast ??= new ToastWindow();
        _toast.Notify(title, text, icon);
    }

    public async Task<AutoFeaturesResult> ApplyAutoFeaturesAsync(bool showToast = true)
    {
        if (BtnApplyAutoNow != null)
        {
            BtnApplyAutoNow.IsEnabled = false;
            BtnApplyAutoNow.Content = "APLICANDO…";
        }

        var res = await AutoFeaturesManager.ApplyAsync(_settings);

        if (BtnApplyAutoNow != null)
        {
            BtnApplyAutoNow.IsEnabled = true;
            BtnApplyAutoNow.Content = "APLICAR FUNÇÕES AGORA";
        }

        UpdateAutoStartUi();

        if (showToast)
        {
            Toast("Lumini Tray · Funções automáticas", res.Summary, "\uE88E");
        }

        return res;
    }

    private async void SnapshotUsb()
    {
        try
        {
            var list = await Task.Run(UsbCleaner.List);
            _usbPresent = list.Where(d => d.Present).GroupBy(d => d.InstanceId).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }
        catch { }
    }

    /// <summary>WM_DEVICECHANGE: unidades (pendrive, HD externo) e qualquer dispositivo USB.</summary>
    private void OnDeviceChange(int ev, IntPtr lParam)
    {
        const int DBT_DEVNODES_CHANGED = 0x0007, DBT_DEVICEARRIVAL = 0x8000, DBT_DEVICEREMOVECOMPLETE = 0x8004, DBT_DEVTYP_VOLUME = 2;
        if ((ev == DBT_DEVICEARRIVAL || ev == DBT_DEVICEREMOVECOMPLETE) && lParam != IntPtr.Zero &&
            Marshal.ReadInt32(lParam, 4) == DBT_DEVTYP_VOLUME)
        {
            DiskTopologyService.Invalidate();
            int mask = Marshal.ReadInt32(lParam, 12); // DEV_BROADCAST_VOLUME.dbcv_unitmask: bit 0 = A:
            var letters = Enumerable.Range(0, 26).Where(i => (mask & (1 << i)) != 0).Select(i => $"{(char)('A' + i)}:").ToList();
            _lastVolumeEvent = DateTime.Now;
            OnVolumes(letters, ev == DBT_DEVICEARRIVAL);
        }
        else if (ev == DBT_DEVNODES_CHANGED)
        {
            DiskTopologyService.Invalidate();
            // Chega várias vezes seguidas por dispositivo: espera assentar e compara com a lista anterior.
            _usbDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(1500), DispatcherPriority.Normal, (_, _) =>
            {
                _usbDebounce!.Stop();
                DiffUsb();
                if (PanelPerifDevices?.Visibility == Visibility.Visible) RefreshDevicesSubTab();
            }, Dispatcher);
            _usbDebounce.Stop();
            _usbDebounce.Start();
        }
    }

    private async void OnVolumes(List<string> letters, bool arrived)
    {
        if (arrived) await Task.Delay(800); // o sistema de arquivos leva um instante para montar
        var before = _drives;
        var now = await Task.Run(DriveMap.Read);
        foreach (var l in letters)
        {
            if (arrived && now.FirstOrDefault(d => d.Letter.Equals(l, StringComparison.OrdinalIgnoreCase)) is { } d)
                Toast(d.Removable ? "Pendrive conectado" : "Unidade conectada",
                      $"{d.Title} · {DriveCard.Fmt(d.Free)} livres de {DriveCard.Fmt(d.Total)}" + (d.Disk.Length > 0 ? $"\n{d.Disk}" : ""), "");
            else if (!arrived)
            {
                var old = before.FirstOrDefault(d => d.Letter.Equals(l, StringComparison.OrdinalIgnoreCase));
                Toast("Unidade removida", old != null ? $"{old.Title} pode ser desconectada." : $"{l} removida.", "");
            }
        }
        _drives = now;

        // Discos físicos (lista abaixo dos cartões) também mudam com pendrive/HD externo.
        if (InfoCategories.ItemsSource is IEnumerable<InfoNode> cats && cats.FirstOrDefault(c => c.Header == "Armazenamento") is { } storage)
        {
            await Task.Run(() => SystemInfoCollector.RefreshDisks(storage));
            if (InfoCategories.SelectedItem == storage) { InfoDetails.ItemsSource = null; InfoDetails.ItemsSource = storage.Children; }
        }
        if (DrivesPanel.IsVisible) RefreshDrives();
    }

    private async void DiffUsb()
    {
        List<UsbDevice> list;
        try { list = await Task.Run(UsbCleaner.List); } catch { return; }
        var present = list.Where(d => d.Present).GroupBy(d => d.InstanceId)
                          .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var added = present.Values.Where(d => !_usbPresent.ContainsKey(d.InstanceId)).ToList();
        var removed = _usbPresent.Values.Where(d => !present.ContainsKey(d.InstanceId)).ToList();
        _usbPresent = present;
        if (PageMakerPorts.IsVisible) ScanUsb();
        if (PageMakerDrv.IsVisible) RefreshMakerDevices(); // placa plugada/removida: atualiza o diagnóstico

        // Pendrives já geram aviso de unidade: não repete com o nome genérico "armazenamento em massa".
        bool volumeJustNow = (DateTime.Now - _lastVolumeEvent).TotalSeconds < 4;
        static bool Storage(UsbDevice d) => d.Name.Contains("Mass Storage", StringComparison.OrdinalIgnoreCase) ||
                                            d.Name.Contains("Armazenamento", StringComparison.OrdinalIgnoreCase);
        // Um dispositivo composto (ex.: Arduino Leonardo) gera vários registros: anuncia o mais descritivo.
        static UsbDevice? Best(List<UsbDevice> l) =>
            l.FirstOrDefault(d => d.Port != null) ?? l.FirstOrDefault(d => d.Maker != null) ??
            l.FirstOrDefault(d => !d.Name.Contains("Composite", StringComparison.OrdinalIgnoreCase) &&
                                  !d.Name.Contains("Hub", StringComparison.OrdinalIgnoreCase)) ?? l.FirstOrDefault();

        added = added.Where(d => !Storage(d)).ToList();
        removed = removed.Where(d => !Storage(d)).ToList();
        if (!volumeJustNow && Best(added) is { } a)
            Toast("Dispositivo USB conectado", a.Name + (a.Maker != null && !a.Name.Contains(a.Maker) ? $" · {a.Maker}" : ""), "");
        else if (!volumeJustNow && Best(removed) is { } r)
            Toast("Dispositivo USB desconectado", r.Name, "");
    }

    // ---------------- Placa de vídeo ----------------

    private void ShowGpu(GpuInfo g)
    {
        _gpu = g;
        GpuName.Text = g.Name;
        GpuSubtitle.Text = g.Subtitle;
        GpuVendor.Text = g.Vendor;
        GpuSections.ItemsSource = g.Sections;

        // Sensores do LibreHardwareMonitor deste hardware, em ordem fixa (clock, temperatura, carga...).
        var live = new ListCollectionView(_monitor.Rows)
        {
            Filter = o => ((SensorRow)o).Hardware == g.Name
        };
        live.SortDescriptions.Add(new SortDescription(nameof(SensorRow.Order), ListSortDirection.Ascending));
        live.SortDescriptions.Add(new SortDescription(nameof(SensorRow.Name), ListSortDirection.Ascending));
        GpuLive.ItemsSource = live;
        GpuExtras.ItemsSource = g.LiveExtras();
    }

    private void UpdateSidebarPanel()
    {
        var defaultBrush = TryFindResource("Fg") as Brush ?? Brushes.White;
        float? cpuTemp = _monitor.CpuTemperature;
        float? cpuLoad = _monitor.CpuLoad;
        SideTemp.Text = cpuTemp == null ? "—" : $"{cpuTemp:0.0} °C";
        SideTemp.Foreground = GetTempBrush(cpuTemp, defaultBrush);
        SideLoad.Text = cpuLoad == null ? "—" : $"{cpuLoad:0} %";

        float? gpuTemp = null;
        if (_gpus.Count > 0)
        {
            gpuTemp = MainGpuTemp();
            float? gpuLoad = MainGpuLoad();
            SideGpuTemp.Text = gpuTemp is float t ? $"{t:0.0} °C" : "—";
            SideGpuTemp.Foreground = GetTempBrush(gpuTemp, defaultBrush);
            SideGpuLoad.Text = gpuLoad is float l ? $"{l:0} %" : "—";
        }
        else
        {
            SideGpuTemp.Text = "—";
            SideGpuTemp.Foreground = defaultBrush;
            SideGpuLoad.Text = "—";
        }

        EvaluateAndNotifyCriticalTemperature(cpuTemp, gpuTemp);

        var (total, avail) = Optimizer.MemoryStatus();
        if (total > 0)
        {
            double used = total - avail;
            SideRamUsed.Text = $"{used / 1073741824.0:0.0} GB";
            SideRamPct.Text = $"{(used / total) * 100:0} %";
        }
        else
        {
            SideRamUsed.Text = "—";
            SideRamPct.Text = "—";
        }
    }

    private void UpdateGpuLive()
    {
        if (_gpu != null && PageGpu.IsVisible) GpuExtras.ItemsSource = _gpu.LiveExtras();
    }

    // ---------------- Jogos ----------------

    private void EnsureGamesInitialized()
    {
        if (_gamesInit) return;
        _gamesInit = true;
        InitGames();
    }

    private void EnsureOcInitialized()
    {
        if (_ocInit) return;
        _ocInit = true;
        InitOc();
    }

    private void InitGames()
    {
        if (string.IsNullOrWhiteSpace(_cpuName))
        {
            try
            {
                using var s = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
                using var col = s.Get();
                foreach (System.Management.ManagementObject mo in col)
                {
                    using (mo)
                    {
                        _cpuName = mo["Name"]?.ToString()?.Trim() ?? "";
                        break;
                    }
                }
            }
            catch { }
        }
        _gpuName = _gpus.Count > 0 ? _gpus[0].Name : _gpuName;
        _gpuIdx = GameCatalog.GpuPerf(_gpuName) ?? 50;
        _cpuIdx = GameCatalog.CpuPerf(_cpuName) ?? 80;
        GamesSub.Text = $"FPS esperado no seu PC · {GameCatalog.ShortGpuName(_gpuName)} · {GameCatalog.ShortCpuName(_cpuName)}";

        _fpsApi.ApiKey = _settings.HowManyFpsKey;
        if (_fpsApi.Configured) ApiKeyBox.Password = _settings.HowManyFpsKey;

        _gameRows = GameCatalog.Games.Select(g => new GameRow(g)).ToList();
        _gameView = new ListCollectionView(_gameRows);
        GameList.ItemsSource = _gameView;
        RefreshGames();
    }

    private void GameOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_gameView != null) RefreshGames(); // também dispara durante InitializeComponent
    }

    private void GameSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (_gameView == null) return;
        string q = GameSearch.Text.Trim();
        _gameView.Filter = q.Length == 0 ? null : o => ((GameRow)o).Name.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void ApiKeyBox_Changed(object sender, RoutedEventArgs e)
        => ApiKeyHint.Visibility = ApiKeyBox.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void BtnApiKey_Click(object sender, RoutedEventArgs e)
    {
        _settings.HowManyFpsKey = ApiKeyBox.Password;
        _settings.Save();
        _fpsApi.ApiKey = _settings.HowManyFpsKey;
        RefreshGames();
    }

    /// <summary>Recalcula a estimativa local de todos os jogos e, com chave configurada, busca os dados reais na API.</summary>
    private void RefreshGames()
    {
        string res = CheckedTag(GameResPanel) ?? "1920x1080";
        string preset = CheckedTag(GamePresetPanel) ?? "Alto";
        string up = CheckedTag(GameUpscalePanel) ?? "Native";

        foreach (var row in _gameRows)
        {
            var est = GameCatalog.Estimate(row.Game, _gpuIdx, _cpuIdx, res, preset, up);
            string limiter = est.Limiter switch
            {
                Bottleneck.Cpu => "gargalo: CPU",
                Bottleneck.Gpu => "gargalo: GPU",
                Bottleneck.Engine => $"trava do jogo em {row.Game.EngineCap:0} FPS",
                _ => ""
            };
            row.Set(est.Avg, 0, "ESTIMATIVA", limiter);
        }

        _gameFetch?.Cancel();
        if (_fpsApi.Configured)
        {
            GameSourceTitle.Text = "Fonte: HowManyFPS (dados reais)";
            GameSourceText.Text = "FPS médio e 1% low medidos em sessões reais de jogo. Respostas ficam em cache por 7 dias. " +
                                  "A API usa as configurações gráficas dela; \"Gráficos\" vale só para a estimativa.";
            BtnApiKey.Content = "ATUALIZAR CHAVE";
            _gameFetch = new CancellationTokenSource();
            _ = FetchGamesAsync(res, up, _gameFetch.Token);
        }
        else
        {
            GameSourceTitle.Text = "Fonte: estimativa local (aproximada)";
            GameSourceText.Text = "Calculada a partir do desempenho relativo da sua GPU e CPU. Para FPS medido em jogo, " +
                                  "peça uma chave da API em info@howmanyfps.com e cole ao lado.";
            BtnApiKey.Content = "SALVAR CHAVE";
        }
    }

    private async Task FetchGamesAsync(string res, string up, CancellationToken ct)
    {
        string cpu = GameCatalog.ShortCpuName(_cpuName), gpu = GameCatalog.ShortGpuName(_gpuName);
        int ok = 0;
        foreach (var row in _gameRows)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var r = await _fpsApi.GetAsync(cpu, gpu, row.Name, res, up, ct);
                row.Set(r.AvgFps, r.Min1Fps, "HOWMANYFPS", "");
                ok++;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                row.Set(row.Fps, 0, "ESTIMATIVA", $"API: {ex.Message}");
                if (ex.Message.Contains("chave") || ex.Message.Contains("cota"))
                {
                    GameSourceText.Text = $"A API recusou a consulta ({ex.Message}). Mostrando a estimativa local.";
                    return; // não adianta insistir nos outros jogos
                }
            }
        }
        if (!ct.IsCancellationRequested)
            GameSourceText.Text = $"{ok} de {_gameRows.Count} jogos com dados da HowManyFPS; os demais usam a estimativa local.";
    }

    // ---------------- Gargalo ----------------

    private void EnsureFramesLifecycle()
    {
        try
        {
            if (_frames == null) return;
            bool needed = (PageBottleneck != null && PageBottleneck.Visibility == Visibility.Visible) ||
                          (ChkOverlay != null && ChkOverlay.IsChecked == true) ||
                          _bnSession != null;

            if (needed)
            {
                if (!_frames.Running) _frames.Start();
            }
            else
            {
                if (_frames.Running) _frames.Stop();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[EnsureFramesLifecycle] Erro: {ex}");
        }
    }

    private void InitBottleneckAndOverlay()
    {
        EnsureFramesLifecycle();

        var (ratio, text) = BottleneckAnalyzer.Balance(_gpuIdx, _cpuIdx);
        _balanceRatio = ratio;
        BnCpuName.Text = $"CPU · {GameCatalog.ShortCpuName(_cpuName)}";
        BnGpuName.Text = $"GPU · {GameCatalog.ShortGpuName(_gpuName)}";
        BnBalanceText.Text = text;

        // Preferências do overlay
        foreach (var rb in OvCornerPanel.Children.OfType<RadioButton>())
            rb.IsChecked = (string)rb.Tag == _settings.OverlayCorner;
        foreach (var rb in OvScalePanel.Children.OfType<RadioButton>())
            rb.IsChecked = Math.Abs(double.Parse((string)rb.Tag, CultureInfo.InvariantCulture) - _settings.OverlayScale) < 0.01;
        
        BuildOverlayPicker();
        UpdateOverlayPositionUi();
        InitMiniTaskUi();
        InitOverlayUnitsUi();
        InitOverlayOutlineUi();
        _overlayReady = true;
        UpdateOverlayStatus(null);
    }

    /// <summary>Posição do marcador: escala logarítmica da razão GPU/CPU (0,4× … 2,5×), centro = equilibrado.</summary>
    private void BnBalanceCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = BnBalanceCanvas.ActualWidth;
        double t = Math.Clamp((Math.Log(_balanceRatio) - Math.Log(0.4)) / (Math.Log(2.5) - Math.Log(0.4)), 0, 1);
        Canvas.SetLeft(BnBalanceDot, t * (w - BnBalanceDot.Width));
    }

    private static MeterItem Meter(string label, double? pct, string? suffix = null)
        => new(label, pct == null ? "—" : $"{pct:0} %{suffix}", Math.Clamp((pct ?? 0) / 100, 0, 1));

    private void UpdateBottleneck()
    {
        var frames = _frames.GetForegroundStats();
        var s = BottleneckAnalyzer.Sample(_monitor, _gpus.FirstOrDefault(), frames);
        var lim = s.Classify();

        if (PageBottleneck.IsVisible || _bnSession != null)
        {
            BnLiveTitle.Text = BottleneckAnalyzer.Title(lim);
            BnLiveAdvice.Text = BottleneckAnalyzer.Advice(lim);
            BnLiveGame.Text = frames != null
                ? $"{frames.ProcessName} · {frames.Fps:0} FPS · 1% low {frames.Low1Fps:0}"
                : "Nenhum jogo em primeiro plano (o FPS aparece quando o jogo estiver na tela)";
            bool alert = lim is Limiter.Cpu or Limiter.Vram or Limiter.Ram or Limiter.Thermal;
            BnLiveCard.Background = alert ? Fg : Card;
            BnLiveTitle.Foreground = alert ? Ink : Fg;
            BnLiveLabel.Foreground = BnLiveGame.Foreground = BnLiveAdvice.Foreground = alert ? Ink : Muted;

            BnMeters.ItemsSource = new[]
            {
                Meter("Carga da GPU", s.GpuLoad),
                Meter("Carga total da CPU", s.CpuTotal),
                Meter(s.BusiestCore != null ? $"Núcleo mais ocupado ({s.BusiestCore})" : "Núcleo mais ocupado", s.CpuMaxCore),
                Meter("VRAM em uso", s.VramPct),
                Meter("RAM em uso", s.RamPct),
                new MeterItem("Temperaturas (GPU / CPU)",
                              $"{(s.GpuTemp is float g ? $"{g:0.0} °C" : "—")} / {(s.CpuTemp is float c ? $"{c:0.0} °C" : "—")}",
                              Math.Clamp(Math.Max(s.GpuTemp ?? 0, s.CpuTemp ?? 0) / 100.0, 0, 1)),
            };
        }

                if (_bnSession != null)
        {
            _bnSession.Add(s);
            var el = DateTime.Now - _bnSession.Start;
            if (_bnSession.IsManual)
            {
                BnSessionStatus.Text = $"Coletando (Manual)… {el:m\\:ss} decorridos · {_bnSession.Count} amostras · " +
                                       (frames != null ? $"jogo detectado: {frames.ProcessName}" : "abra o jogo agora");
            }
            else
            {
                BnSessionStatus.Text = $"Coletando… {el:m\\:ss} de {_bnSession.Duration:m\\:ss} · {_bnSession.Count} amostras · " +
                                       (frames != null ? $"jogo detectado: {frames.ProcessName}" : "abra o jogo agora");
                if (_bnSession.Done) FinishBottleneckSession();
            }
        }
    }

    private void BtnBnSession_Click(object sender, RoutedEventArgs e)
    {
        if (_bnSession != null)
        {
            if (_bnSession.IsManual && _bnSession.Count > 0)
            {
                FinishBottleneckSession();
                return;
            }
            _bnSession = null;
            BtnBnSession.Content = "INICIAR ANÁLISE";
            BtnBnSession.Style = (Style)FindResource("PrimaryButton");
            BnSessionStatus.Text = "Análise cancelada.";
            return;
        }
        string tag = CheckedTag(BnDurationPanel) ?? "1";
        bool isManual = tag == "0" || tag.Equals("manual", StringComparison.OrdinalIgnoreCase);
        int minutes = isManual ? 0 : int.Parse(tag);
        _bnSession = new BottleneckSession { Duration = TimeSpan.FromMinutes(minutes), IsManual = isManual };
        BnResult.Visibility = Visibility.Collapsed;
        BtnBnSession.Content = isManual ? "PARAR E CONCLUIR" : "CANCELAR";
        BtnBnSession.Style = (Style)FindResource("OutlineButton");
        BnSessionStatus.Text = isManual
            ? "Coletando (modo manual)… abra o jogo agora e clique em 'PARAR E CONCLUIR' quando terminar."
            : "Coletando… abra o jogo agora.";
    }

    private void FinishBottleneckSession()
    {
        var sess = _bnSession!;
        _bnSession = null;
        BtnBnSession.Content = "INICIAR ANÁLISE";
        BtnBnSession.Style = (Style)FindResource("PrimaryButton");
        var elapsed = DateTime.Now - sess.Start;
        BnSessionStatus.Text = $"Análise concluída às {DateTime.Now:HH:mm} ({elapsed:m\\:ss} decorridos, {sess.Count} amostras).";

        var main = sess.Main ?? Limiter.Capped;
        BnResultTitle.Text = $"Resultado: {BottleneckAnalyzer.Title(main)}";
        var parts = new List<string>();
        if (sess.AvgFps is double fps) parts.Add($"FPS médio {fps:0}");
        if (sess.Avg(x => x.GpuLoad) is double g) parts.Add($"GPU média {g:0} %");
        if (sess.Avg(x => x.CpuTotal) is double c) parts.Add($"CPU média {c:0} %");
        if (sess.Avg(x => x.CpuMaxCore) is double k) parts.Add($"núcleo mais ocupado {k:0} %");
        if (sess.Max(x => x.VramPct) is double v) parts.Add($"VRAM máx. {v:0} %");
        if (sess.Max(x => x.GpuTemp) is double gt) parts.Add($"GPU máx. {gt:0} °C");
        BnResultSummary.Text = string.Join(" · ", parts);
        BnDistribution.ItemsSource = sess.Distribution()
            .Select(d => new MeterItem($"{BottleneckAnalyzer.Title(d.Limiter)} — % do tempo", $"{d.Pct:0} %", d.Pct / 100)).ToList();
        BnResultAdvice.Text = BottleneckAnalyzer.Advice(main);
        BnResult.Visibility = Visibility.Visible;
    }

    // ---------------- RESET BENCH ----------------

    private void EnsureBenchInitialized()
    {
        if (_benchInit) return;
        _benchInit = true;
        InitBench();
    }

    private void InitBench()
    {
        _benchBitmap = new System.Windows.Media.Imaging.WriteableBitmap(BenchRenderer.Width, BenchRenderer.Height, 96, 96,
                                                                       PixelFormats.Bgra32, null);
        BenchImage.Source = _benchBitmap;
        UpdateBenchHistory();
        UpdateBenchLive();
    }

    private bool BenchRunning => _benchCts != null;

    private async void BtnBench_Click(object sender, RoutedEventArgs e)
    {
        EnsureBenchInitialized();
        if (BenchRunning) { _benchCts!.Cancel(); return; }
        if (TestRunning || _gameBenchRunning) { BenchHint.Text = "Pare o outro teste antes de rodar o benchmark."; return; }

        string mode = CheckedTag(BenchModePanel) ?? "both";
        bool sustained = CheckedTag(BenchDurationPanel) == "10";
        var minDuration = sustained ? TimeSpan.FromMinutes(10) : TimeSpan.Zero;
        int threads = Environment.ProcessorCount;

        _benchCts = new CancellationTokenSource();
        var ct = _benchCts.Token;
        BtnBench.Content = "PARAR";
        BtnBench.Style = (Style)FindResource("OutlineButton");
        BenchModePanel.IsEnabled = BenchDurationPanel.IsEnabled = BenchTestPanel.IsEnabled = false;
        BenchHint.Text = "";
        BenchIdle.Visibility = Visibility.Collapsed;
        BenchMt.Text = BenchSt.Text = "—";
        BenchRatio.Text = "";
        _benchStart = DateTime.Now;
        _benchTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Render, (_, _) => UpdateBenchView(), Dispatcher);
        _benchTimer.Start();

        double? mt = null, st = null;
        try
        {
            if (mode is "mt" or "both")
            {
                _benchPhase = $"Multi-core · {threads} threads";
                _benchPhaseStart = DateTime.Now;
                var r = await Task.Run(() => Bench.Run(threads, minDuration, ct), ct);
                if (!ct.IsCancellationRequested) { mt = r.Score; BenchMt.Text = $"{r.Score:N0}"; }
            }
            if (!ct.IsCancellationRequested && mode is "st" or "both")
            {
                _benchPhase = "Single-core · 1 thread";
                _benchPhaseStart = DateTime.Now;
                var r = await Task.Run(() => Bench.Run(1, minDuration, ct), ct);
                if (!ct.IsCancellationRequested) { st = r.Score; BenchSt.Text = $"{r.Score:N0}"; }
            }
        }
        catch (OperationCanceledException) { }

        _benchTimer.Stop();
        UpdateBenchView();
        bool cancelled = ct.IsCancellationRequested;
        _benchCts = null;
        BtnBench.Content = "INICIAR";
        BtnBench.Style = (Style)FindResource("PrimaryButton");
        BenchModePanel.IsEnabled = BenchDurationPanel.IsEnabled = BenchTestPanel.IsEnabled = true;
        BenchBuckets.Children.Clear();

        var total = DateTime.Now - _benchStart;
        if (cancelled)
        {
            BenchStatus.Text = "Cancelado";
            return;
        }
        BenchStatus.Text = $"Concluído em {total:m\\:ss}";
        if (mt is double m && st is double s)
            BenchRatio.Text = $"Multi ÷ single: {m / s:0.0}x com {threads} threads " +
                              $"({Environment.ProcessorCount / 2} núcleos com SMT costumam render 8–12x).";

        _settings.BenchRuns.Insert(0, new BenchRun(DateTime.Now, mt, st, sustained, GameCatalog.ShortCpuName(_cpuName)));
        AddEvent("", "LUMINI BENCH", "Render de CPU", mt is double mte ? $"{mte:N0} pts" : st is double ste ? $"{ste:N0} pts" : "");
        if (_settings.BenchRuns.Count > 10) _settings.BenchRuns.RemoveRange(10, _settings.BenchRuns.Count - 10);
        _settings.Save();
        UpdateBenchHistory();
    }

    /// <summary>Copia a imagem parcial e desenha o contorno dos blocos que cada thread está renderizando.</summary>
    private void UpdateBenchView()
    {
        if (_benchBitmap == null) return;
        _benchBitmap.WritePixels(new Int32Rect(0, 0, BenchRenderer.Width, BenchRenderer.Height),
                                 Bench.Pixels, BenchRenderer.Width * 4, 0);

        BenchBuckets.Children.Clear();
        var active = Bench.Active;
        foreach (int b in active)
        {
            if (b < 0) continue;
            var (x, y, w, h) = Bench.Buckets[b];
            var rect = new Rectangle { Width = w, Height = h, Stroke = Brushes.White, StrokeThickness = 1.5 };
            Canvas.SetLeft(rect, x); Canvas.SetTop(rect, y);
            BenchBuckets.Children.Add(rect);
        }

        if (BenchRunning)
        {
            double frac = Bench.BucketsTotal > 0 ? (double)Bench.BucketsDone / Bench.BucketsTotal : 0;
            BenchProgress.ScaleX = frac;
            // Tempo restante da passada atual, pela velocidade até agora (só depois de 3% para não oscilar).
            var phaseElapsed = DateTime.Now - _benchPhaseStart;
            string eta = frac >= 0.03 ? $" · faltam ~{TimeSpan.FromSeconds(phaseElapsed.TotalSeconds * (1 - frac) / frac):m\\:ss}" : "";
            BenchStatus.Text = $"{_benchPhase} · {frac:P0}{eta}";
            BenchElapsed.Text = (DateTime.Now - _benchStart).ToString(@"mm\:ss");
        }
        else BenchProgress.ScaleX = 0;
    }

    /// <summary>Temperatura, clock médio dos núcleos e consumo da CPU (atualizado junto com os sensores).</summary>
    private void UpdateBenchLive()
    {
        var clocks = _monitor.Rows.Where(r => r.HardwareType == HardwareType.Cpu && r.Type == SensorType.Clock &&
                                              r.Name.StartsWith("Core #") && r.RawValue > 0).Select(r => r.RawValue!.Value).ToList();
        BenchLive.ItemsSource = new[]
        {
            new KeyValuePair<string, string>("CPU", GameCatalog.ShortCpuName(_cpuName)),
            new KeyValuePair<string, string>("Threads", $"{Environment.ProcessorCount}"),
            new KeyValuePair<string, string>("Temperatura", _monitor.CpuTemperature is float t ? $"{t:0.0} °C" : "—"),
            new KeyValuePair<string, string>("Clock médio", clocks.Count > 0 ? $"{clocks.Average():0} MHz" : "—"),
            new KeyValuePair<string, string>("Consumo", _monitor.CpuPower is float p ? $"{p:0.#} W" : "—"),
            new KeyValuePair<string, string>("Carga", _monitor.CpuLoad is float l ? $"{l:0} %" : "—"),
        };
    }

    private void UpdateBenchHistory()
    {
        var runs = _settings.BenchRuns;
        BenchHistoryEmpty.Visibility = runs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        double bestMt = runs.Max(r => r.Multi) ?? 1, bestSt = runs.Max(r => r.Single) ?? 1;
        BenchHistory.ItemsSource = runs.Select(r =>
        {
            string label = $"{r.Date:dd/MM HH:mm}{(r.Sustained ? " · 10 min" : "")}";
            string value = $"{(r.Multi is double m ? $"{m:N0}" : "—")} / {(r.Single is double s ? $"{s:N0}" : "—")}";
            double frac = r.Multi is double mm ? mm / bestMt : r.Single is double ss ? ss / bestSt : 0;
            return new MeterItem(label, value, frac);
        }).ToList();
    }

    // ---------------- LUMINI OTIMIZA ----------------

    /// <summary>Carrega a página LUMINI OTIMIZA quando ela é aberta (os ajustes do Windows só na primeira vez).</summary>
    private void InitOptimize()
    {
        if (!_optInit)
        {
            _optInit = true;
            foreach (var t in _tweaks)
                try { t.Refresh(); } catch (Exception ex) { t.Status = $"Não foi possível ler: {ex.Message}"; }
            OptTweaks.ItemsSource = _tweaks;
            InitAutoOptimizeUi();
        }
        RefreshApps();
        UpdateRamStatus();
    }

    private void UpdateRamStatus()
    {
        var (total, avail) = Optimizer.MemoryStatus();
        if (total == 0) return;
        double used = total - avail;
        OptRamText.Text = $"{used / 1073741824.0:0.0} de {total / 1073741824.0:0.0} GB · {used / total:P0}";
        OptRamBar.ScaleX = used / total;
    }

    private void RefreshApps()
    {
        _apps = Optimizer.ListApps();
        OptApps.ItemsSource = _apps;
    }

    private void BtnRefreshApps_Click(object sender, RoutedEventArgs e) => RefreshApps();

    private async void BtnOptimize_Click(object sender, RoutedEventArgs e)
    {
        var toClose = _apps.Where(a => a.Selected).ToList();
        string list = toClose.Count == 0 ? "nenhum programa marcado"
                                         : string.Join("\n", toClose.Select(a => $"  • {a.Title}"));
        var r = MessageBox.Show("O LUMINI OTIMIZA vai:\n\n" +
                                "1. Limpar a memória em espera e enxugar a RAM dos programas.\n" +
                                $"2. Fechar os programas marcados:\n{list}\n\n" +
                                "Salve o que estiver aberto nesses programas antes. Continuar?",
                                "LUMINI OTIMIZA", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;

        BtnOptimize.IsEnabled = false;
        BtnOptimize.Content = "OTIMIZANDO…";
        OptResult.Text = "";
        var closeResult = await Task.Run(() => Optimizer.CloseApps(toClose));
        var mem = await Task.Run(Optimizer.CleanMemory); // depois de fechar, para contar a memória liberada por eles também
        BtnOptimize.IsEnabled = true;
        BtnOptimize.Content = "LUMINI OTIMIZA";

        var parts = new List<string> { $"Memória liberada: {mem.FreedBytes / 1048576.0:N0} MB" };
        parts.Add(mem.StandbyPurged ? "memória em espera limpa" : $"memória em espera não limpa ({mem.StandbyError})");
        if (closeResult.Closed.Count > 0) parts.Add($"fechados: {string.Join(", ", closeResult.Closed)}");
        if (closeResult.NotClosed.Count > 0)
            parts.Add($"não fecharam (podem ter algo não salvo ou pedir confirmação): {string.Join(", ", closeResult.NotClosed)}");
        OptResult.Text = string.Join(" · ", parts) + ".";
        RefreshApps();
        UpdateRamStatus();
    }

    private void Tweak_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: Tweak t } box) return;
        bool turnOn = box.IsChecked == true;
        try
        {
            t.Write(turnOn, _settings);
            _settings.Save();
            t.Refresh();
            t.Status = t.IsOn == turnOn
                ? (turnOn ? "Aplicado." : "Desligado.") + (t.NeedsRestart ? " Reinicie o PC para valer." : "")
                : "O Windows não aceitou a mudança (pode exigir administrador).";
        }
        catch (Exception ex)
        {
            t.Refresh();
            t.Status = $"Falhou: {ex.Message}";
        }
        box.IsChecked = t.IsOn; // o binding é só leitura: volta ao estado real
    }

    // ---------------- Otimização Automática Programada & Exclusões ----------------

    private void InitAutoOptimizeUi()
    {
        if (_autoOptimizeService == null) return;

        ChkAutoOptimizeEnabled.IsChecked = _settings.AutoOptimizeEnabled;
        ChkAutoOptRam.IsChecked = _settings.AutoOptimizeRam;
        ChkAutoOptProcs.IsChecked = _settings.AutoOptimizeProcesses;
        ChkAutoOptTemp.IsChecked = _settings.AutoOptimizeCleanTemp;

        int currentInterval = _settings.AutoOptimizeIntervalMinutes;
        bool matched = false;
        foreach (ComboBoxItem item in CboAutoOptInterval.Items)
        {
            if (item.Tag is string tagStr && int.TryParse(tagStr, out int val) && val == currentInterval)
            {
                CboAutoOptInterval.SelectedItem = item;
                matched = true;
                break;
            }
        }

        if (!matched)
        {
            foreach (ComboBoxItem item in CboAutoOptInterval.Items)
            {
                if ((string)item.Tag == "custom")
                {
                    CboAutoOptInterval.SelectedItem = item;
                    TxtCustomInterval.Visibility = Visibility.Visible;
                    TxtCustomInterval.Text = currentInterval.ToString();
                    break;
                }
            }
        }

        IcExclusions.ItemsSource = _autoOptimizeService.Exclusions;
        UpdateAutoOptStatusDisplay();
    }

    private void UpdateAutoOptStatusDisplay()
    {
        if (_autoOptimizeService == null) return;

        if (_autoOptimizeService.IsEnabled)
        {
            TxtAutoOptStatus.Text = "Status: ATIVO";
            TxtAutoOptStatus.Foreground = (Brush)FindResource("Accent");
            if (_autoOptimizeService.NextRunTime != null)
            {
                var remaining = _autoOptimizeService.NextRunTime.Value - DateTime.Now;
                UpdateAutoOptCountdown(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
        }
        else
        {
            TxtAutoOptStatus.Text = "Status: DESATIVADO";
            TxtAutoOptStatus.Foreground = (Brush)FindResource("Muted");
            TxtAutoOptNextRun.Text = "Próxima execução: —";
        }

        if (!string.IsNullOrEmpty(_settings.LastAutoOptimizeSummary))
        {
            string timeStr = _settings.LastAutoOptimizeRun?.ToString("HH:mm:ss") ?? "";
            TxtAutoOptLastSummary.Text = $"Última execução ({timeStr}): {_settings.LastAutoOptimizeSummary}";
            TxtAutoOptLastSummary.Visibility = Visibility.Visible;
        }
    }

    private void UpdateAutoOptCountdown(TimeSpan remaining)
    {
        if (_autoOptimizeService == null || !_autoOptimizeService.IsEnabled)
        {
            TxtAutoOptNextRun.Text = "Próxima execução: —";
            return;
        }

        if (remaining <= TimeSpan.Zero)
        {
            TxtAutoOptNextRun.Text = "Otimizando agora...";
        }
        else if (remaining.TotalHours >= 1)
        {
            TxtAutoOptNextRun.Text = $"Próxima execução em: {remaining.Hours}h {remaining.Minutes}m {remaining.Seconds:D2}s";
        }
        else
        {
            TxtAutoOptNextRun.Text = $"Próxima execução em: {remaining.Minutes}m {remaining.Seconds:D2}s";
        }
    }

    private void UpdateAutoOptCompleted(AutoOptimizeResult result)
    {
        UpdateRamStatus();
        RefreshApps();
        UpdateAutoOptStatusDisplay();

        TxtAutoOptLastSummary.Text = $"Última execução ({result.Timestamp:HH:mm:ss}): {result.Summary}";
        TxtAutoOptLastSummary.Visibility = Visibility.Visible;

        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            Toast("Lumini Tray — Otimização Automática", result.Summary, "\uE73E");
        }
    }

    private void ChkAutoOptimizeEnabled_Click(object sender, RoutedEventArgs e)
    {
        bool isChecked = ChkAutoOptimizeEnabled.IsChecked == true;
        _autoOptimizeService?.SetEnabled(isChecked);
        if (isChecked)
        {
            SubtaskManager.RegisterSubtask("auto-optimizer", "Lumini Tray - Otimizador em Tempo Real (Auto-Clean)", () =>
            {
                _autoOptimizeService?.SetEnabled(false);
                if (ChkAutoOptimizeEnabled != null) ChkAutoOptimizeEnabled.IsChecked = false;
                SubtaskManager.UnregisterSubtask("auto-optimizer");
            });
        }
        else
        {
            SubtaskManager.UnregisterSubtask("auto-optimizer");
        }
        UpdateAutoOptStatusDisplay();
    }

    private void CboAutoOptInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CboAutoOptInterval.SelectedItem is not ComboBoxItem item) return;

        string tag = (string)item.Tag;
        if (tag == "custom")
        {
            TxtCustomInterval.Visibility = Visibility.Visible;
            if (int.TryParse(TxtCustomInterval.Text, out int customMin) && customMin > 0)
                _autoOptimizeService?.SetInterval(customMin);
        }
        else
        {
            TxtCustomInterval.Visibility = Visibility.Collapsed;
            if (int.TryParse(tag, out int minutes))
            {
                _autoOptimizeService?.SetInterval(minutes);
            }
        }
        UpdateAutoOptStatusDisplay();
    }

    private void TxtCustomInterval_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (int.TryParse(TxtCustomInterval.Text, out int minutes) && minutes > 0)
        {
            _autoOptimizeService?.SetInterval(minutes);
            UpdateAutoOptStatusDisplay();
        }
    }

    private void AutoOptOption_Click(object sender, RoutedEventArgs e)
    {
        bool ram = ChkAutoOptRam.IsChecked == true;
        bool procs = ChkAutoOptProcs.IsChecked == true;
        bool temp = ChkAutoOptTemp.IsChecked == true;
        _autoOptimizeService?.SetOptions(ram, procs, temp);
    }

    private void BtnOpenAppPicker_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new AppPickerWindow(_autoOptimizeService?.Exclusions)
            {
                Owner = this
            };

            if (picker.ShowDialog() == true && picker.SelectedExecutables.Count > 0)
            {
                int addedCount = 0;
                foreach (var exe in picker.SelectedExecutables)
                {
                    if (_autoOptimizeService?.AddExclusion(exe) == true)
                    {
                        addedCount++;
                    }
                }

                if (addedCount > 0)
                {
                    Toast("Aplicativos Blindados", $"{addedCount} aplicativo(s) adicionado(s) à lacuna de exclusão.", "\uE73E");
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Não foi possível abrir o seletor de programas: {ex.Message}", "Lumini Tray", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnAddExclusion_Click(object sender, RoutedEventArgs e)
    {
        string text = TxtNewExclusion.Text?.Trim() ?? "";
        if (!string.IsNullOrEmpty(text))
        {
            _autoOptimizeService?.AddExclusion(text);
            TxtNewExclusion.Text = "";
        }
    }

    private void TxtNewExclusion_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            BtnAddExclusion_Click(sender, e);
            e.Handled = true;
        }
    }

    private void BtnQuickExclusion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string procName })
        {
            _autoOptimizeService?.AddExclusion(procName);
        }
    }

    private void BtnRemoveExclusion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string procName })
        {
            _autoOptimizeService?.RemoveExclusion(procName);
        }
    }

    private async void BtnAutoOptimizeNow_Click(object sender, RoutedEventArgs e)
    {
        if (_autoOptimizeService == null || _autoOptimizeService.IsRunning) return;

        BtnAutoOptimizeNow.IsEnabled = false;
        BtnAutoOptimizeNow.Content = "⏳ Otimizando...";
        try
        {
            var res = await _autoOptimizeService.RunAsync(isManual: true);
            UpdateAutoOptCompleted(res);
            Toast("LUMINI OTIMIZAÇÃO", res.Summary, "\uE9F5");
        }
        catch (Exception ex)
        {
            Toast("LUMINI OTIMIZAÇÃO", $"Erro: {ex.Message}", "\uE783");
        }
        finally
        {
            BtnAutoOptimizeNow.IsEnabled = true;
            BtnAutoOptimizeNow.Content = "⚡ Otimizar Agora";
        }
    }

    // ----- USB e portas COM -----

    private List<UsbDevice> _usb = new();

    private void ScanUsb()
    {
        try
        {
            _usb = UsbCleaner.List();
        }
        catch (Exception ex) { UsbResult.Text = $"Não foi possível listar os dispositivos: {ex.Message}"; return; }

        static bool Relevant(UsbDevice d) => d.Port != null || d.Maker != null;
        var connected = _usb.Where(d => d.Present && Relevant(d)).ToList();
        UsbConnected.Text = connected.Count == 0 ? "Nenhuma placa ou porta serial conectada."
                          : string.Join("\n", connected.Select(d => $"{d.Port ?? "—"} · {d.Name}"));

        var shown = _usb.Where(d => !d.Present && (UsbShowAll.IsChecked == true || Relevant(d))).ToList();
        UsbList.ItemsSource = shown;
        int ghosts = _usb.Count(d => !d.Present);
        UsbSummary.Text = shown.Count == 0
            ? "Nenhum registro antigo encontrado."
            : $"{shown.Count} registros antigos na lista ({ghosts} dispositivos ausentes no total).";

        try
        {
            var (reserved, inUse) = UsbCleaner.ComStatus();
            string R(IEnumerable<int> l) => l.Any() ? string.Join(", ", l.Select(n => $"COM{n}")) : "nenhum";
            UsbComDb.Text = $"{reserved.Count} reservados: {R(reserved)}\nEm uso agora: {R(inUse)}";
        }
        catch (Exception ex) { UsbComDb.Text = ex.Message; }
        BtnComDbRestore.IsEnabled = _settings.ComDbBackup != null;
    }

    private void BtnUsbScan_Click(object sender, RoutedEventArgs e) => ScanUsb();
    private void UsbShowAll_Changed(object sender, RoutedEventArgs e) { if (UsbList != null) ScanUsb(); }

    private bool RequireAdmin()
    {
        if (SensorMonitor.IsElevated) return true;
        MessageBox.Show("Esta ação precisa do Lumini Tray aberto como administrador.", "Lumini Tray",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private async void BtnUsbRemove_Click(object sender, RoutedEventArgs e)
    {
        var sel = _usb.Where(d => d.Selected && !d.Present).ToList();
        if (sel.Count == 0) { UsbResult.Text = "Nenhum registro selecionado."; return; }
        if (!RequireAdmin()) return;
        string names = string.Join("\n", sel.Take(12).Select(d => $"  • {d.Name}{(d.Port != null ? "" : $" ({d.Class})")}"))
                       + (sel.Count > 12 ? $"\n  … e mais {sel.Count - 12}" : "");
        var r = MessageBox.Show($"Remover {sel.Count} registros de dispositivos que não estão conectados?\n\n{names}\n\n" +
                                "Se plugar algum deles de novo, o Windows reinstala automaticamente.",
                                "LUMINI MAKER", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;

        BtnUsbRemove.IsEnabled = false;
        UsbResult.Text = "Removendo…";
        var (removed, failed) = await Task.Run(() => UsbCleaner.Remove(sel.Select(d => d.InstanceId)));
        BtnUsbRemove.IsEnabled = true;
        UsbResult.Text = $"{removed} registros removidos." +
                         (failed.Count > 0 ? $" Não removidos: {string.Join("; ", failed.Take(5))}" : "") +
                         " Para liberar os números COM que eles prendiam, use \"Liberar números COM presos\".";
        ScanUsb();
    }

    private void BtnComDb_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireAdmin()) return;
        var (reserved, inUse) = UsbCleaner.ComStatus();
        var freed = reserved.Except(inUse).ToList();
        if (freed.Count == 0) { UsbResult.Text = "Nenhum número COM preso: todos os reservados estão em uso."; return; }
        var r = MessageBox.Show($"Liberar {freed.Count} números COM presos por dispositivos que não estão conectados?\n\n" +
                                $"Liberados: {string.Join(", ", freed.Select(n => $"COM{n}"))}\n" +
                                $"Mantidos (em uso): {(inUse.Count > 0 ? string.Join(", ", inUse.Select(n => $"COM{n}")) : "nenhum")}\n\n" +
                                "A próxima placa plugada vai receber um número baixo (COM3, COM4…). " +
                                "O valor atual fica guardado para \"Desfazer liberação\".",
                                "LUMINI MAKER", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        try
        {
            var old = UsbCleaner.RebuildComDb();
            _settings.ComDbBackup ??= old; // guarda o original da primeira vez
            _settings.Save();
            UsbResult.Text = $"Liberados: {string.Join(", ", freed.Select(n => $"COM{n}"))}. Plugue a placa de novo para ela pegar um número baixo.";
        }
        catch (Exception ex) { UsbResult.Text = $"Falhou: {ex.Message}"; }
        ScanUsb();
    }

    private void BtnComDbRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.ComDbBackup == null || !RequireAdmin()) return;
        try
        {
            UsbCleaner.RestoreComDb(_settings.ComDbBackup);
            _settings.ComDbBackup = null;
            _settings.Save();
            UsbResult.Text = "Reservas de números COM restauradas para como estavam.";
        }
        catch (Exception ex) { UsbResult.Text = $"Falhou: {ex.Message}"; }
        ScanUsb();
    }

    private void BtnRestoreTweaks_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.TweakBackup.Count == 0)
        {
            MessageBox.Show("Nenhum ajuste foi alterado pelo Lumini Tray ainda.", "LUMINI OTIMIZA",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var r = MessageBox.Show("Voltar todos os ajustes do Windows para como estavam antes do Lumini Tray alterá-los?",
                                "LUMINI OTIMIZA", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        bool restart = _tweaks.Any(t => t.NeedsRestart && _settings.TweakBackup.ContainsKey(t.Id));
        WindowsTweaks.RestoreAll(_tweaks, _settings);
        foreach (var t in _tweaks) { t.Refresh(); t.Status = "Restaurado."; }
        if (restart) MessageBox.Show("Alguns ajustes só voltam ao original depois de reiniciar o PC.", "LUMINI OTIMIZA");
    }

    // ---------------- LUMINI BENCH: benchmarks de jogo ----------------

    public sealed record MemRow(string Label, string Value, string Hint);
    private bool _gameBenchRunning;
    private GpuGameBench? _gpuBench;
    private bool _gpuBenchActive;
    private CancellationTokenSource? _gameBenchCts;
    private System.Windows.Media.Imaging.WriteableBitmap? _simBitmap;
    private int[] _simPixels = Array.Empty<int>();
    private const int SimView = 440;

    private bool AnyBenchRunning => BenchRunning || _gameBenchRunning;

    private void BenchTest_Checked(object sender, RoutedEventArgs e)
    {
        if (BenchPanelRender == null) return; // durante InitializeComponent
        string test = (string)((FrameworkElement)sender).Tag;
        BenchPanelRender.Visibility = test == "render" ? Visibility.Visible : Visibility.Collapsed;
        BenchPanelGpu.Visibility = test == "gpu" ? Visibility.Visible : Visibility.Collapsed;
        BenchPanelRt.Visibility = test == "rt" ? Visibility.Visible : Visibility.Collapsed;
        BenchPanelSim.Visibility = test == "sim" ? Visibility.Visible : Visibility.Collapsed;
        BenchPanelMem.Visibility = test == "mem" ? Visibility.Visible : Visibility.Collapsed;
        BenchPanelDisk.Visibility = test == "disk" ? Visibility.Visible : Visibility.Collapsed;
        if (test == "disk") InitDiskBench();
        BenchSub.Text = test switch
        {
            "gpu" => "Cena de jogo em Direct3D 11 para medir a placa de vídeo, no estilo 3DMark / Unigine",
            "rt" => "Ray tracing por hardware (DXR 1.1, Direct3D 12): usa os núcleos de RT da placa, com 3 passadas e nota pela mediana",
            "sim" => "Quanto FPS a CPU aguenta numa simulação de jogo com milhares de unidades",
            "mem" => "Latência e banda da RAM e velocidade de carregamento do disco",
            "disk" => "Velocidade de leitura e escrita do disco: sequencial e acessos aleatórios de 4 KB, no estilo CrystalDiskMark",
            _ => "Benchmark de CPU por renderização 3D (path tracing), no mesmo princípio do Cinebench",
        };
        UpdateGameBenchHistory();
    }

    private void SaveBenchRecord(string test, double score, string summary)
    {
        AddEvent("", "Benchmark concluído", summary, "");
        _settings.BenchRecords.Insert(0, new BenchRecord(DateTime.Now, test, score, summary));
        // Mantém os 10 mais recentes de cada teste.
        _settings.BenchRecords = _settings.BenchRecords.GroupBy(r => r.Test).SelectMany(g => g.Take(10))
                                          .OrderByDescending(r => r.Date).ToList();
        _settings.Save();
        UpdateGameBenchHistory();
    }

    private void UpdateGameBenchHistory()
    {
        List<MeterItem> For(string test)
        {
            var list = _settings.BenchRecords.Where(r => r.Test == test).ToList();
            double best = list.Count > 0 ? list.Max(r => r.Score) : 1;
            return list.Select(r => new MeterItem($"{r.Date:dd/MM HH:mm}", r.Summary, best > 0 ? r.Score / best : 0)).ToList();
        }
        GbHistory.ItemsSource = For("gpu");
        RtHistory.ItemsSource = RtHistoryItems();
        SimHistory.ItemsSource = For("sim");
        MemHistory.ItemsSource = For("mem");
        DiskHistory.ItemsSource = For("disk");
    }

    private void SetGameBenchRunning(Button btn, bool running)
    {
        _gameBenchRunning = running;
        btn.Content = running ? "CANCELAR" : "INICIAR";
        btn.Style = (Style)FindResource(running ? "OutlineButton" : "PrimaryButton");
        BenchTestPanel.IsEnabled = !running;
    }

    // ----- Cena de jogo (GPU) -----

    private async void BtnGpuBench_Click(object sender, RoutedEventArgs e)
    {
        if (_gameBenchRunning) { _gpuBench?.Cancel(); return; }
        if (AnyBenchRunning || TestRunning) { GbStatus.Text = "Termine o outro teste antes."; return; }

        var size = (CheckedTag(GbResPanel) ?? "1920x1080").Split('x').Select(int.Parse).ToArray();
        int secs = int.Parse(CheckedTag(GbDurPanel) ?? "60");
        _gpuBench = new GpuGameBench
        {
            Width = size[0], Height = size[1], Duration = TimeSpan.FromSeconds(secs),
            AdapterName = _gpus.Count > 0 ? _gpus[0].Name : ""
        };
        SetGameBenchRunning(BtnGpuBench, true);
        GbResult.ItemsSource = null;
        var bench = _gpuBench;
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) =>
        {
            GbFpsNow.Text = bench.CurrentFps > 0 ? $"{bench.CurrentFps:0}" : "—";
            GbProgress.ScaleX = bench.Progress;
            GbStatus.Text = $"Rodando · {size[0]}x{size[1]} · {bench.Progress:P0}";
        }, Dispatcher);
        timer.Start();
        _gpuBenchActive = true;
        GbGpuNow.Text = "sensores pausados";
        bool overlayWasOn = ChkOverlay.IsChecked == true;
        if (overlayWasOn) ChkOverlay.IsChecked = false; // o overlay também consulta a GPU

        // Thread dedicada: a cena roda num loop próprio com prioridade alta.
        var r = await Task.Factory.StartNew(bench.Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        timer.Stop();
        _gpuBenchActive = false;
        if (overlayWasOn) ChkOverlay.IsChecked = true;
        GbGpuNow.Text = "—";
        SetGameBenchRunning(BtnGpuBench, false);
        GbProgress.ScaleX = 0;
        GbFpsNow.Text = "—";

        if (r == null)
        {
            GbStatus.Text = bench.Cancelled ? "Cancelado" : $"Falhou: {bench.Error}";
            return;
        }
        GbStatus.Text = $"Concluído · {r.Adapter}";
        GbResult.ItemsSource = new[]
        {
            new KeyValuePair<string, string>("Nota", $"{r.Score:N0} pts"),
            new KeyValuePair<string, string>("FPS médio", $"{r.AvgFps:0.0}"),
            new KeyValuePair<string, string>("1% low", $"{r.Low1Fps:0.0}"),
            new KeyValuePair<string, string>("Resolução", $"{r.Width}x{r.Height}"),
            new KeyValuePair<string, string>("Frames", $"{r.Frames:N0}"),
        };
        SaveBenchRecord("gpu", r.Score, $"{r.Score:N0} pts · {r.AvgFps:0} FPS · {r.Height}p");
    }

    // ----- Simulação de jogo (CPU) -----

    private async void BtnSimBench_Click(object sender, RoutedEventArgs e)
    {
        if (_gameBenchRunning) { _gameBenchCts?.Cancel(); return; }
        if (AnyBenchRunning || TestRunning) { SimStatus.Text = "Termine o outro teste antes."; return; }

        int secs = int.Parse(CheckedTag(SimDurPanel) ?? "20");
        _simBitmap ??= new System.Windows.Media.Imaging.WriteableBitmap(SimView, SimView, 96, 96, PixelFormats.Bgra32, null);
        if (_simPixels.Length == 0) _simPixels = new int[SimView * SimView];
        SimImage.Source = _simBitmap;
        SimIdle.Visibility = Visibility.Collapsed;

        var sim = new GameSimBench();
        _gameBenchCts = new CancellationTokenSource();
        var ct = _gameBenchCts.Token;
        SetGameBenchRunning(BtnSimBench, true);
        SimResult.ItemsSource = null;
        SimStatus.Text = "Aquecendo (2 s)…";
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Render, (_, _) =>
        {
            DrawSim(sim);
            SimProgress.ScaleX = sim.Progress;
            if (sim.FramesDone > 0) SimStatus.Text = $"Simulando · {sim.Progress:P0}";
            SimFpsNow.Text = sim.CurrentFps > 0 ? $"{sim.CurrentFps:0} FPS" : "";
        }, Dispatcher);
        timer.Start();

        var r = await Task.Run(() => sim.Run(TimeSpan.FromSeconds(secs), ct));
        timer.Stop();
        bool cancelled = ct.IsCancellationRequested;
        SetGameBenchRunning(BtnSimBench, false);
        SimProgress.ScaleX = 0;
        SimFpsNow.Text = "";
        if (cancelled) { SimStatus.Text = "Cancelado"; return; }

        SimStatus.Text = $"Concluído · {r.Frames:N0} frames em {r.Seconds:0} s";
        SimResult.ItemsSource = new[]
        {
            new KeyValuePair<string, string>("FPS médio (nota)", $"{r.AvgFps:0}"),
            new KeyValuePair<string, string>("1% low", $"{r.Low1Fps:0}"),
            new KeyValuePair<string, string>("Thread principal", $"{r.MainThreadMs:0.00} ms/frame"),
            new KeyValuePair<string, string>("Física + IA (paralelo)", $"{r.ParallelMs:0.00} ms/frame"),
            new KeyValuePair<string, string>("Unidades", $"{GameSimBench.Entities:N0}"),
        };
        SaveBenchRecord("sim", r.Score, $"{r.AvgFps:0} FPS · 1% low {r.Low1Fps:0}");
    }

    /// <summary>Vista de cima da batalha: time A em branco, time B em cinza.</summary>
    private void DrawSim(GameSimBench sim)
    {
        Array.Fill(_simPixels, unchecked((int)0xFF050505));
        float[] xs = sim.ViewX, ys = sim.ViewY; byte[] team = sim.ViewTeam;
        float k = SimView / GameSimBench.World;
        for (int i = 0; i < GameSimBench.Entities; i++)
        {
            int px = (int)(xs[i] * k), py = (int)(ys[i] * k);
            if ((uint)px < SimView && (uint)py < SimView)
                _simPixels[py * SimView + px] = team[i] == 0 ? unchecked((int)0xFFF5F5F5) : unchecked((int)0xFF5A5A5A);
        }
        _simBitmap!.WritePixels(new Int32Rect(0, 0, SimView, SimView), _simPixels, SimView * 4, 0);
    }

    // ----- Memória e carregamento -----

    private async void BtnMemBench_Click(object sender, RoutedEventArgs e)
    {
        if (_gameBenchRunning) { _gameBenchCts?.Cancel(); return; }
        if (AnyBenchRunning || TestRunning) { MemStatus.Text = "Termine o outro teste antes."; return; }

        _gameBenchCts = new CancellationTokenSource();
        var ct = _gameBenchCts.Token;
        SetGameBenchRunning(BtnMemBench, true);
        var rows = new List<MemRow>();
        void Show() => MemResult.ItemsSource = rows.ToList();
        (string Phase, double Frac) progress = ("", 0);
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Normal, (_, _) =>
        {
            MemStatus.Text = progress.Phase;
            MemProgress.ScaleX = progress.Frac;
        }, Dispatcher);
        timer.Start();

        try
        {
            progress = ("Medindo latência da RAM…", 0.05);
            double lat = await Task.Run(() => MemoryBench.MeasureLatencyNs(ct));
            ct.ThrowIfCancellationRequested();
            rows.Add(new MemRow("Latência da RAM", $"{lat:0.0} ns", "Acesso aleatório. Menor é melhor; pesa muito em jogos competitivos."));
            Show();

            progress = ("Medindo banda da RAM…", 0.2);
            var bw = await Task.Run(() => MemoryBench.MeasureBandwidth(ct));
            ct.ThrowIfCancellationRequested();
            rows.Add(new MemRow("Banda de leitura da RAM", $"{bw.Read:0.0} GB/s", "Todas as threads lendo em sequência."));
            rows.Add(new MemRow("Banda de cópia da RAM", $"{bw.Copy:0.0} GB/s", "Leitura + escrita."));
            Show();

            var load = await Task.Run(() => MemoryBench.MeasureLoading((phase, f) => progress = (phase, 0.35 + f * 0.6), ct));
            rows.Add(new MemRow($"SSD {load.Drive} · leitura sequencial", $"{load.SeqReadMBs:N0} MB/s", "Pacote de 512 MB, sem cache do Windows."));
            rows.Add(new MemRow("Assets pequenos", $"{load.FilesPerSec:N0} arq/s",
                                $"Mil arquivos de 64 KB com 8 threads ({load.SmallFilesMBs:N0} MB/s), como engines modernas."));
            rows.Add(new MemRow("Carregamento do mapa", $"{load.MapLoadSeconds:0.00} s", "Pacote + assets: quanto menor, mais rápido o jogo carrega."));
            Show();

            MemStatus.Text = "Concluído · arquivos de teste apagados";
            // Nota para a barra do histórico: mais rápido = maior (inverso da latência × velocidade de carga).
            SaveBenchRecord("mem", 1000 / lat + 10 / load.MapLoadSeconds,
                            $"{lat:0} ns · {bw.Read:0} GB/s · mapa {load.MapLoadSeconds:0.00} s");
        }
        catch (OperationCanceledException) { MemStatus.Text = "Cancelado (arquivos de teste apagados)"; }
        catch (Exception ex) { MemStatus.Text = $"Falhou: {ex.Message}"; }
        finally
        {
            timer.Stop();
            MemProgress.ScaleX = 0;
            SetGameBenchRunning(BtnMemBench, false);
        }
    }

    // ---------------- Overlay ----------------

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(HotkeyHook);
        RegisterGlobalHotkeys(hwnd);

        // Atualiza a bandeja do sistema com o HWND agora válido e registra os ícones
        _trayManager?.SetWindowHandle(hwnd);

        if (WindowState == WindowState.Maximized)
        {
            UpdateWindowLayout(true);
        }

        if (_isMinimized || _settings.StartMinimizedToTray)
        {
            WindowState = WindowState.Minimized;
            Hide();
        }
    }

    private IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_trayManager != null && _trayManager.HandleWindowMessage(msg, wParam, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_GETMINMAXINFO)
        {
            WmGetMinMaxInfo(hwnd, lParam);
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == 0x0312) // WM_HOTKEY
        {
            int hotkeyId = wParam.ToInt32();
            if (hotkeyId == HotkeyIdOverlay)
            {
                OnOverlayHotkeyTriggered();
                handled = true;
            }
            else if (hotkeyId == HotkeyIdMiniTask)
            {
                OnMiniTaskHotkeyTriggered();
                handled = true;
            }
        }
        else if (msg == 0x0219) // WM_DEVICECHANGE
            OnDeviceChange(wParam.ToInt32(), lParam);
        return IntPtr.Zero;
    }

    private void EnsureOverlayCreated()
    {
        if (_overlay != null) return;
        _overlay = new OverlayWindow();
        _overlay.PositionChanged += (x, y) =>
        {
            _settings.OverlayCustomPosition = true;
            _settings.OverlayCustomX = x;
            _settings.OverlayCustomY = y;
            _settings.OverlayCorner = "CUSTOM";
            _settings.Save();
            UpdateOverlayPositionUi();
        };
        _overlay.SizePersisted += (w, h) =>
        {
            _settings.OverlayWidth = w;
            _settings.OverlayHeight = h;
            _settings.Save();
        };
        _overlay.OpacityChanged += (op) =>
        {
            _settings.OverlayOpacity = op;
            _settings.Save();
        };
        _overlay.BackgroundOpacityChanged += (bgOp) =>
        {
            _settings.OverlayBackgroundOpacity = bgOp;
            _settings.Save();
        };
        _overlay.LockChanged += (locked) =>
        {
            _settings.OverlayLocked = locked;
            _settings.Save();
            UpdateOverlayPositionUi();
        };
        _overlay.RequestClose += () =>
        {
            ChkOverlay.IsChecked = false;
        };
    }

    private void ChkOverlay_Changed(object sender, RoutedEventArgs e)
    {
        EnsureFramesLifecycle();
        if (ChkFastOverlay != null && ChkFastOverlay.IsChecked != ChkOverlay.IsChecked)
            ChkFastOverlay.IsChecked = ChkOverlay.IsChecked;
        if (ChkOverlay.IsChecked == true)
        {
            EnsureOverlayCreated();
            _settings.OverlayLocked = false; // Padrão livre para arrastar ao iniciar
            ApplyOverlayOptions();
            _overlay!.Show();
            _overlayTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Normal,
                                                  (_, _) => UpdateOverlay(), Dispatcher);
            _overlayTimer.Start();
            UpdateOverlay();
        }
        else
        {
            _overlayTimer?.Stop();
            _overlay?.Hide();
        }
    }



    private void OvOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_overlayReady) return;
        string? corner = CheckedTag(OvCornerPanel);
        if (corner == "CUSTOM")
        {
            _settings.OverlayCustomPosition = true;
            _settings.OverlayCorner = "CUSTOM";
            _settings.OverlayLocked = false;
        }
        else
        {
            _settings.OverlayCustomPosition = false;
            _settings.OverlayCorner = corner ?? "TL";
        }

        string scaleTag = CheckedTag(OvScalePanel) ?? "1";
        if (double.TryParse(scaleTag, CultureInfo.InvariantCulture, out double sc))
            _settings.OverlayScale = sc;

        _settings.Save();
        ApplyOverlayOptions();
    }

    private void ApplyOverlayOptions()
    {
        EnsureOverlayCreated();
        if (_overlay == null) return;
        _overlay.Corner = _settings.OverlayCorner;
        _overlay.CustomPosition = _settings.OverlayCustomPosition;
        _overlay.CustomX = _settings.OverlayCustomX;
        _overlay.CustomY = _settings.OverlayCustomY;
        if (_settings.OverlayWidth >= _overlay.MinWidth)
            _overlay.Width = _settings.OverlayWidth;
        if (_settings.OverlayHeight >= _overlay.MinHeight)
            _overlay.Height = _settings.OverlayHeight;
        _overlay.Opacity = Math.Clamp(_settings.OverlayOpacity, 0.20, 1.00);
        _overlay.SetBackgroundOpacity(_settings.OverlayBackgroundOpacity);
        _overlay.SetScale(_settings.OverlayScale);
        _overlay.SetLocked(_settings.OverlayLocked);
        _overlay.UpdateTextOutline(
            _settings.OverlayTextOutlineEnabled,
            _settings.OverlayTextOutlineThickness,
            _settings.OverlayTextOutlineOpacity,
            _settings.OverlayTextOutlineAutoOnly);
        _overlay.Reposition();
        UpdateOverlayPositionUi();
    }

    private void UpdateOverlayPositionUi()
    {
        if (TxtOverlayPositionInfo == null) return;

        bool custom = _settings.OverlayCustomPosition;
        bool locked = _settings.OverlayLocked;

        if (custom)
        {
            string mon = _overlay?.GetMonitorDescription() ?? "Monitor Personalizado";
            string lockStatus = locked ? "FIXADA NO JOGO" : "SOLTA (Arrastável / Redimensionável)";
            TxtOverlayPositionInfo.Text = $"Posição livre: {mon} em ({_settings.OverlayCustomX:0}, {_settings.OverlayCustomY:0}) · {lockStatus}";
        }
        else
        {
            string cornerName = _settings.OverlayCorner switch
            {
                "TR" => "Canto superior direito",
                "BL" => "Canto inferior esquerdo",
                "BR" => "Canto inferior direito",
                _ => "Canto superior esquerdo"
            };
            TxtOverlayPositionInfo.Text = $"Posição automática no jogo: {cornerName}";
        }

        if (BtnToggleOverlayLock != null)
        {
            if (locked)
            {
                BtnToggleOverlayLock.Content = "DESBLOQUEAR OVERLAY";
                BtnToggleOverlayLock.ToolTip = "Habilita o modo de ajuste para mover a overlay livremente pela tela ou entre monitores com o mouse.";
            }
            else
            {
                BtnToggleOverlayLock.Content = "FIXAR OVERLAY";
                BtnToggleOverlayLock.ToolTip = "Trava a posição atual e reativa a transparência a cliques para não interferir no jogo.";
            }
        }

        if (OvCornerPanel != null)
        {
            foreach (var rb in OvCornerPanel.Children.OfType<RadioButton>())
            {
                if ((string)rb.Tag == _settings.OverlayCorner)
                    rb.IsChecked = true;
            }
        }
    }

    private void BtnToggleOverlayLock_Click(object sender, RoutedEventArgs e)
    {
        if (ChkOverlay.IsChecked != true)
        {
            ChkOverlay.IsChecked = true;
        }

        _settings.OverlayLocked = !_settings.OverlayLocked;
        if (!_settings.OverlayLocked)
        {
            _settings.OverlayCustomPosition = true;
            _settings.OverlayCorner = "CUSTOM";
        }
        _settings.Save();
        ApplyOverlayOptions();
    }

    private void BtnResetOverlayPos_Click(object sender, RoutedEventArgs e)
    {
        _settings.OverlayCustomPosition = false;
        _settings.OverlayCorner = "TL";
        _settings.OverlayCustomX = 20;
        _settings.OverlayCustomY = 20;
        _settings.OverlayLocked = true;
        _settings.Save();
        ApplyOverlayOptions();
    }

    private void UpdateOverlay()
    {
        var f = _frames.GetForegroundStats();
        if (_overlay != null && _overlay.IsVisible)
        {
            _overlay.Update(f, BuildOverlayLines(f), OvShow, OvShow.Contains("clock") ? DateTime.Now.ToString("HH:mm") : null);
            _overlay.KeepOnTop(); // o jogo pode ter passado na frente (janela sem borda "sempre no topo")
        }
        UpdateOverlayStatus(f);
    }


    private void UpdateOverlayStatus(FrameStats? f)
    {
        if (_frames.Error != null) OvStatus.Text = $"Detecção de FPS indisponível: {_frames.Error}";
        else if (f != null) OvStatus.Text = $"Ativa · {f.ProcessName}: {f.Fps:0} FPS ({f.FrameTimeMs:0.0} ms) · 1% low {f.Low1Fps:0}";
        else OvStatus.Text = "Ativa · aguardando um jogo em primeiro plano";
    }

    // ---------------- Gerenciamento Global de Atalhos (Overlay & Mini Tarefas) ----------------

    private void RegisterGlobalHotkeys(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            UnregisterHotKey(hwnd, HotkeyIdOverlay);
            UnregisterHotKey(hwnd, HotkeyIdMiniTask);

            if (_settings.OverlayHotkeyVk != 0)
            {
                RegisterHotKey(hwnd, HotkeyIdOverlay, _settings.OverlayHotkeyModifiers, _settings.OverlayHotkeyVk);
            }
            if (_settings.MiniTaskHotkeyVk != 0)
            {
                RegisterHotKey(hwnd, HotkeyIdMiniTask, _settings.MiniTaskHotkeyModifiers, _settings.MiniTaskHotkeyVk);
            }
        }
        catch { }
    }

    private void OnOverlayHotkeyTriggered()
    {
        bool isOverlayActive = (ChkOverlay != null && ChkOverlay.IsChecked == true) || (_overlay != null && _overlay.IsVisible);
        bool isOverlayLocked = _settings.OverlayLocked || (_overlay != null && _overlay.IsLocked);

        if (isOverlayActive && isOverlayLocked)
        {
            _settings.OverlayLocked = false;
            _settings.OverlayCustomPosition = true;
            _settings.OverlayCorner = "CUSTOM";
            _settings.Save();
            ApplyOverlayOptions();
            Toast("Overlay Desbloqueada", "Arraste para reposicionar ou dê 2 cliques rápidos para fixar.", "");
        }
        else
        {
            if (ChkOverlay != null) ChkOverlay.IsChecked = ChkOverlay.IsChecked != true;
        }
    }

    private void OnMiniTaskHotkeyTriggered()
    {
        var win = MiniTaskManagerWindow.Instance;
        bool isActive = win.IsVisible;
        bool isLocked = win.IsLocked;

        if (isActive && isLocked)
        {
            win.SetLocked(false);
            _settings.MiniTaskLocked = false;
            _settings.MiniTaskCustomPosition = true;
            _settings.MiniTaskCorner = "CUSTOM";
            _settings.Save();
            UpdateMiniTaskPositionUi();
            Toast("Mini Gerenciador Desbloqueado", "Arraste para reposicionar ou dê 2 cliques rápidos para fixar.", "");
        }
        else
        {
            if (ChkMiniTaskOverlay != null)
            {
                ChkMiniTaskOverlay.IsChecked = ChkMiniTaskOverlay.IsChecked != true;
            }
            else
            {
                win.ToggleVisibility();
            }
        }
    }

    private KeyEventHandler? _activeHotkeyRecorder;
    private void RecordGlobalHotkey(Button btn, bool isOverlay)
    {
        if (_activeHotkeyRecorder != null)
        {
            PreviewKeyDown -= _activeHotkeyRecorder;
            _activeHotkeyRecorder = null;
        }

        btn.Content = "Pressione as teclas...";
        _activeHotkeyRecorder = (s, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
                return;

            PreviewKeyDown -= _activeHotkeyRecorder;
            _activeHotkeyRecorder = null;

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            bool win = (Keyboard.Modifiers & ModifierKeys.Windows) != 0;

            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk == 0)
            {
                btn.Content = isOverlay ? _settings.OverlayHotkeyStr : _settings.MiniTaskHotkeyStr;
                return;
            }

            uint mods = 0x4000; // MOD_NOREPEAT
            if (ctrl) mods |= 0x0002;
            if (alt) mods |= 0x0001;
            if (shift) mods |= 0x0004;
            if (win) mods |= 0x0008;

            var parts = new List<string>();
            if (ctrl) parts.Add("Ctrl");
            if (alt) parts.Add("Alt");
            if (shift) parts.Add("Shift");
            if (win) parts.Add("Win");
            parts.Add(AudioHotkeyModel.FormatVk(vk));
            string str = string.Join(" + ", parts);

            if (isOverlay)
            {
                _settings.OverlayHotkeyStr = str;
                _settings.OverlayHotkeyModifiers = mods;
                _settings.OverlayHotkeyVk = (uint)vk;
                btn.Content = str;
            }
            else
            {
                _settings.MiniTaskHotkeyStr = str;
                _settings.MiniTaskHotkeyModifiers = mods;
                _settings.MiniTaskHotkeyVk = (uint)vk;
                btn.Content = str;
            }

            _settings.Save();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            RegisterGlobalHotkeys(hwnd);
            Toast("Atalho Configurado", $"{str}", "");
        };

        PreviewKeyDown += _activeHotkeyRecorder;
    }

    private void BtnHotkeyOverlay_Click(object sender, RoutedEventArgs e)
    {
        RecordGlobalHotkey(BtnHotkeyOverlay, isOverlay: true);
    }

    private void BtnResetHotkeyOverlay_Click(object sender, RoutedEventArgs e)
    {
        _settings.OverlayHotkeyStr = "Ctrl + Shift + O";
        _settings.OverlayHotkeyModifiers = 0x0002 | 0x0004 | 0x4000;
        _settings.OverlayHotkeyVk = 0x4F;
        _settings.Save();
        if (BtnHotkeyOverlay != null) BtnHotkeyOverlay.Content = _settings.OverlayHotkeyStr;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        RegisterGlobalHotkeys(hwnd);
        Toast("Atalho Restaurado", "Overlay: Ctrl + Shift + O", "");
    }

    private void BtnHotkeyMiniTask_Click(object sender, RoutedEventArgs e)
    {
        RecordGlobalHotkey(BtnHotkeyMiniTask, isOverlay: false);
    }

    private void BtnResetHotkeyMiniTask_Click(object sender, RoutedEventArgs e)
    {
        _settings.MiniTaskHotkeyStr = "Ctrl + Shift + P";
        _settings.MiniTaskHotkeyModifiers = 0x0002 | 0x0004 | 0x4000;
        _settings.MiniTaskHotkeyVk = 0x50;
        _settings.Save();
        if (BtnHotkeyMiniTask != null) BtnHotkeyMiniTask.Content = _settings.MiniTaskHotkeyStr;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        RegisterGlobalHotkeys(hwnd);
        Toast("Atalho Restaurado", "Mini Tarefas: Ctrl + Shift + P", "");
    }

    // ---------------- Aba Sub-Overlay & Mini Gerenciador ----------------

    private void OverlaySubTab_Checked(object sender, RoutedEventArgs e)
    {
        if (PanelOverlayGame == null || PanelOverlayMiniTask == null) return;
        bool isMini = RbTabOverlayMiniTask.IsChecked == true;
        PanelOverlayGame.Visibility = isMini ? Visibility.Collapsed : Visibility.Visible;
        PanelOverlayMiniTask.Visibility = isMini ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InitMiniTaskUi()
    {
        if (BtnHotkeyOverlay != null) BtnHotkeyOverlay.Content = _settings.OverlayHotkeyStr;
        if (BtnHotkeyMiniTask != null) BtnHotkeyMiniTask.Content = _settings.MiniTaskHotkeyStr;

        if (MiniTaskCornerPanel != null)
        {
            foreach (var rb in MiniTaskCornerPanel.Children.OfType<RadioButton>())
                rb.IsChecked = (string)rb.Tag == _settings.MiniTaskCorner;
        }

        if (MiniTaskScalePanel != null)
        {
            foreach (var rb in MiniTaskScalePanel.Children.OfType<RadioButton>())
                rb.IsChecked = Math.Abs(double.Parse((string)rb.Tag, System.Globalization.CultureInfo.InvariantCulture) - _settings.MiniTaskScale) < 0.01;
        }

        if (ChkMiniTaskShowInTray != null)
            ChkMiniTaskShowInTray.IsChecked = _settings.ShowMiniTaskTrayIcon;

        if (CmbMiniTaskRefreshRate != null)
        {
            CmbMiniTaskRefreshRate.SelectedIndex = MiniTaskManagerService.Instance.UpdateIntervalMs switch
            {
                300 => 0,
                500 => 1,
                3000 => 3,
                _ => 2
            };
        }

        if (MiniTaskManagerWindow.IsWindowVisible)
        {
            EnsureMiniTaskCreated();
        }
        UpdateMiniTaskPositionUi();

        // Mini Gerenciador de Tarefas por padrão desligado ao iniciar, para acionamento manual
        _settings.MiniTaskVisible = false;
        if (ChkMiniTaskOverlay != null)
            ChkMiniTaskOverlay.IsChecked = false;
    }

    private DependencyPropertyChangedEventHandler? _miniTaskVisibleHandler;

    private void EnsureMiniTaskCreated()
    {
        var win = MiniTaskManagerWindow.Instance;
        win.PositionChanged -= MiniTask_PositionChanged;
        win.PositionChanged += MiniTask_PositionChanged;
        win.SizePersisted -= MiniTask_SizePersisted;
        win.SizePersisted += MiniTask_SizePersisted;
        win.LockChanged -= MiniTask_LockChanged;
        win.LockChanged += MiniTask_LockChanged;
        win.BackgroundOpacityChanged -= MiniTask_BgOpacityChanged;
        win.BackgroundOpacityChanged += MiniTask_BgOpacityChanged;
        win.OpacityChanged -= MiniTask_OpacityChanged;
        win.OpacityChanged += MiniTask_OpacityChanged;
        _miniTaskVisibleHandler ??= (_, _) =>
        {
            if (MiniTaskManagerWindow.IsWindowVisible)
                SyncOverlayOutline();
        };
        win.IsVisibleChanged -= _miniTaskVisibleHandler;
        win.IsVisibleChanged += _miniTaskVisibleHandler;
    }

    private void MiniTask_PositionChanged(double x, double y)
    {
        _settings.MiniTaskCustomPosition = true;
        _settings.MiniTaskCustomX = x;
        _settings.MiniTaskCustomY = y;
        _settings.MiniTaskCorner = "CUSTOM";
        _settings.Save();
        UpdateMiniTaskPositionUi();
    }

    private void MiniTask_SizePersisted(double w, double h)
    {
        _settings.MiniTaskWidth = w;
        _settings.MiniTaskHeight = h;
        _settings.Save();
    }

    private void MiniTask_LockChanged(bool locked)
    {
        _settings.MiniTaskLocked = locked;
        _settings.Save();
        UpdateMiniTaskPositionUi();
    }

    private void MiniTask_BgOpacityChanged(double bgOpacity)
    {
        _settings.MiniTaskBackgroundOpacity = bgOpacity;
        _settings.Save();
    }

    private void MiniTask_OpacityChanged(double opacity)
    {
        _settings.MiniTaskOpacity = opacity;
        _settings.Save();
    }

    private void ApplyMiniTaskOptions()
    {
        EnsureMiniTaskCreated();
        var win = MiniTaskManagerWindow.Instance;
        win.ApplySettings(
            _settings.MiniTaskCorner,
            _settings.MiniTaskScale,
            _settings.MiniTaskOpacity,
            _settings.MiniTaskBackgroundOpacity,
            _settings.MiniTaskCustomPosition,
            _settings.MiniTaskCustomX,
            _settings.MiniTaskCustomY,
            _settings.MiniTaskLocked);
        win.UpdateTextOutline(
            _settings.OverlayTextOutlineEnabled,
            _settings.OverlayTextOutlineThickness,
            _settings.OverlayTextOutlineOpacity,
            _settings.OverlayTextOutlineAutoOnly);

        UpdateMiniTaskPositionUi();
    }

    private void UpdateMiniTaskPositionUi()
    {
        if (TxtMiniTaskPositionInfo == null) return;

        bool custom = _settings.MiniTaskCustomPosition;
        bool locked = _settings.MiniTaskLocked;

        if (custom)
        {
            string lockStatus = locked ? "FIXADO NA TELA" : "SOLTO (Arrastável / Redimensionável)";
            TxtMiniTaskPositionInfo.Text = $"Posição livre em ({_settings.MiniTaskCustomX:0}, {_settings.MiniTaskCustomY:0}) · {lockStatus}";
        }
        else
        {
            string cornerName = _settings.MiniTaskCorner switch
            {
                "TL" => "Canto superior esquerdo",
                "TR" => "Canto superior direito",
                "BL" => "Canto inferior esquerdo",
                _ => "Canto inferior direito"
            };
            TxtMiniTaskPositionInfo.Text = $"Posição automática: {cornerName}";
        }

        if (BtnToggleMiniTaskLock != null)
        {
            BtnToggleMiniTaskLock.Content = locked ? "DESBLOQUEAR HUD" : "FIXAR HUD";
            BtnToggleMiniTaskLock.ToolTip = locked
                ? "Habilita movimentação e redimensionamento livre."
                : "Trava a posição atual e libera cliques transparentes para a tela ou jogo.";
        }

        if (MiniTaskCornerPanel != null)
        {
            foreach (var rb in MiniTaskCornerPanel.Children.OfType<RadioButton>())
            {
                if ((string)rb.Tag == _settings.MiniTaskCorner)
                    rb.IsChecked = true;
            }
        }
    }

    private void ChkMiniTaskOverlay_Changed(object sender, RoutedEventArgs e)
    {
        bool show = ChkMiniTaskOverlay.IsChecked == true;
        _settings.MiniTaskVisible = show;
        _settings.Save();

        if (show)
        {
            ApplyMiniTaskOptions();
            var win = MiniTaskManagerWindow.Instance;
            win.Show();
            win.KeepOnTop();
        }
        else if (MiniTaskManagerWindow.IsWindowVisible)
        {
            MiniTaskManagerWindow.Instance.Hide();
        }
    }

    private void MiniTaskOption_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.IsChecked != true) return;

        if (rb.GroupName == "MiniTaskCorner")
        {
            string c = (string)rb.Tag;
            _settings.MiniTaskCorner = c;
            _settings.MiniTaskCustomPosition = (c == "CUSTOM");
        }
        else if (rb.GroupName == "MiniTaskScale" && double.TryParse((string)rb.Tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sc))
        {
            _settings.MiniTaskScale = sc;
        }

        _settings.Save();
        ApplyMiniTaskOptions();
    }

    private void BtnToggleMiniTaskLock_Click(object sender, RoutedEventArgs e)
    {
        if (ChkMiniTaskOverlay.IsChecked != true)
        {
            ChkMiniTaskOverlay.IsChecked = true;
        }

        _settings.MiniTaskLocked = !_settings.MiniTaskLocked;
        if (!_settings.MiniTaskLocked)
        {
            _settings.MiniTaskCustomPosition = true;
            _settings.MiniTaskCorner = "CUSTOM";
        }
        _settings.Save();
        ApplyMiniTaskOptions();
    }

    private void BtnResetMiniTaskPos_Click(object sender, RoutedEventArgs e)
    {
        _settings.MiniTaskCustomPosition = false;
        _settings.MiniTaskCorner = "BR";
        _settings.MiniTaskCustomX = 0;
        _settings.MiniTaskCustomY = 0;
        _settings.MiniTaskLocked = false;
        _settings.MiniTaskScale = 1.0;
        _settings.MiniTaskBackgroundOpacity = 0.90;
        _settings.MiniTaskOpacity = 1.0;
        _settings.Save();
        ApplyMiniTaskOptions();
    }

    private void CmbMiniTaskRefreshRate_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbMiniTaskRefreshRate == null) return;
        int interval = CmbMiniTaskRefreshRate.SelectedIndex switch
        {
            0 => 300,
            1 => 500,
            3 => 3000,
            _ => 1000
        };
        MiniTaskManagerService.Instance.UpdateIntervalMs = interval;
    }

    private void ChkMiniTaskShowInTray_Changed(object sender, RoutedEventArgs e)
    {
        if (ChkMiniTaskShowInTray == null) return;
        _settings.ShowMiniTaskTrayIcon = ChkMiniTaskShowInTray.IsChecked == true;
        _settings.Save();
        if (_trayManager != null)
        {
            _trayManager.ShowMiniTaskIcon = _settings.ShowMiniTaskTrayIcon;
            _trayManager.UpdateMiniTaskIcon();
        }
    }

    // ---------------- Gerenciamento de Janela e Escala (Tela Cheia e Janela) ----------------

    private void AdjustWindowScaleForScreen()
    {
        try
        {
            var workArea = SystemParameters.WorkArea;
            if (workArea.Width > 0 && workArea.Height > 0)
            {
                if (Height > workArea.Height - 20)
                {
                    Height = Math.Max(MinHeight, workArea.Height - 30);
                }
                if (Width > workArea.Width - 20)
                {
                    Width = Math.Max(MinWidth, workArea.Width - 30);
                }
            }
        }
        catch { }
    }

    private void UpdateWindowLayout(bool isMaximized)
    {
        if (isMaximized)
        {
            Root.BorderThickness = new Thickness(0);
            try
            {
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
                double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

                int cxFrame = GetSystemMetrics(SM_CXFRAME);
                int cyFrame = GetSystemMetrics(SM_CYFRAME);
                int cxPadded = GetSystemMetrics(SM_CXPADDEDBORDER);

                double padX = (cxFrame + cxPadded) / scaleX;
                double padY = (cyFrame + cxPadded) / scaleY;

                Root.Margin = new Thickness(padX, padY, padX, padY);
            }
            catch
            {
                Root.Margin = new Thickness(7);
            }
        }
        else
        {
            Root.BorderThickness = new Thickness(1);
            Root.Margin = new Thickness(0);
        }
    }

    private const int WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int SM_CXFRAME = 32;
    private const int SM_CYFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        try
        {
            var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<MINMAXINFO>(lParam);
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO)) };
                if (GetMonitorInfo(monitor, ref mi))
                {
                    var rcWork = mi.rcWork;
                    var rcMonitor = mi.rcMonitor;

                    mmi.ptMaxPosition.x = Math.Abs(rcWork.Left - rcMonitor.Left);
                    mmi.ptMaxPosition.y = Math.Abs(rcWork.Top - rcMonitor.Top);
                    mmi.ptMaxSize.x = Math.Abs(rcWork.Right - rcWork.Left);
                    mmi.ptMaxSize.y = Math.Abs(rcWork.Bottom - rcWork.Top);
                }
            }
            System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    private static extern int EmptyWorkingSet(IntPtr hwProc);

    public static void TrimMemory(bool force = false)
    {
        try
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!force && _lastTrimMemoryTicks != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_lastTrimMemoryTicks).TotalSeconds < 8.0)
                return;
            _lastTrimMemoryTicks = now;

            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            EmptyWorkingSet(System.Diagnostics.Process.GetCurrentProcess().Handle);
        }
        catch { }
    }

    // ---------------- Sensores ----------------

    private void AddChip(string label, string? category, bool isChecked = false)
    {
        var chip = new RadioButton
        {
            Content = label,
            GroupName = "Category",
            Style = (Style)FindResource("Chip"),
            IsChecked = isChecked
        };
        chip.Checked += (_, _) => { _category = category; ApplySensorFilter(); };
        CategoryChips.Children.Add(chip);
    }

    private void BtnOpenMiniTaskManager_Click(object sender, RoutedEventArgs e)
    {
        MiniTaskManagerWindow.Instance.ToggleVisibility();
    }

    private void SensorSearch_Changed(object sender, TextChangedEventArgs e)
    {
        _search = SensorSearch.Text.Trim();
        ApplySensorFilter();
    }

    private void ApplySensorFilter()
    {
        if (_view == null) return;
        if (_category == null && _search.Length == 0) { _view.Filter = null; return; }
        _view.Filter = o =>
        {
            var r = (SensorRow)o;
            return (_category == null || r.Category == _category)
                && (_search.Length == 0
                    || r.Name.Contains(_search, StringComparison.OrdinalIgnoreCase)
                    || r.Hardware.Contains(_search, StringComparison.OrdinalIgnoreCase));
        };
    }

    // ---------------- Stress test ----------------

    private bool TestRunning => _stress.Running || _gpuBurnOn;

    private void BtnStress_Click(object sender, RoutedEventArgs e)
    {
        if (TestRunning) StopStress("Parado pelo usuário");
        else StartStress();
    }

    private void ChkRam_Click(object sender, RoutedEventArgs e)
    {
        if (RamFractionPanel != null) RamFractionPanel.IsEnabled = ChkRam.IsChecked == true;
    }

    private void ChkGpu_Click(object sender, RoutedEventArgs e)
    {
        if (GpuOptions != null) GpuOptions.IsEnabled = GpuTempLimit.IsEnabled = ChkGpu.IsChecked == true;
        if (PageStress != null) DrawChart(); // mostra/oculta a linha de limite da GPU
    }

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private void StartStress()
    {
        StressHint.Text = "";
        bool cpu = ChkCpu.IsChecked == true, ram = ChkRam.IsChecked == true, gpu = ChkGpu.IsChecked == true;
        if (!cpu && !ram && !gpu) { StressHint.Text = "Ative CPU, RAM ou GPU."; return; }

        if (!double.TryParse(TempLimit.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out _tempLimit)
            || _tempLimit < 40 || _tempLimit > 110)
        {
            StressHint.Text = "Limite da CPU deve estar entre 40 e 110 °C.";
            return;
        }
        if (gpu && (!double.TryParse(GpuTempLimit.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out _gpuTempLimit)
                    || _gpuTempLimit < 40 || _gpuTempLimit > 100))
        {
            StressHint.Text = "Limite da GPU deve estar entre 40 e 100 °C.";
            return;
        }
        if (!double.TryParse(TxtDuration.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double minutes) || minutes < 0)
        {
            StressHint.Text = "Duração inválida.";
            return;
        }
        if ((cpu || ram) && _monitor.CpuTemperature == null)
        {
            string why = SensorMonitor.IsPawnIOInstalled
                ? ""
                : "\n\nCausa provável: o driver PawnIO não está instalado. Instale com:\n" +
                  "winget install namazso.PawnIO\ne reabra o Lumini Tray.";
            var r = MessageBox.Show("Nenhum sensor de temperatura da CPU foi encontrado, então o corte automático " +
                                    "por temperatura da CPU NÃO funcionará. Continuar mesmo assim?" + why,
                                    "Lumini Tray", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
        }
        if (gpu && MainGpuTemp() == null)
        {
            var r = MessageBox.Show("Nenhum sensor de temperatura da GPU foi encontrado, então o corte automático " +
                                    "por temperatura da GPU NÃO funcionará. Continuar mesmo assim?",
                                    "Lumini Tray", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
        }

        double fraction = double.Parse(CheckedTag(RamFractionPanel) ?? "0.6", CultureInfo.InvariantCulture);

        _stressDuration = TimeSpan.FromMinutes(minutes);
        _stressStart = DateTime.Now;
        _stressMaxTemp = 0;
        _gpuMaxTemp = 0;
        _tempHistory.Clear();
        _gpuTempHistory.Clear();

        if (cpu || ram) _stress.Start(cpu, ram, fraction);

        string gpuDesc = "não";
        if (gpu)
        {
            string res = CheckedTag(GpuResPanel) ?? "1920x1080";
            int msaa = int.Parse(CheckedTag(GpuMsaaPanel) ?? "4");
            var intensity = (CheckedTag(GpuIntensityPanel) ?? "128,48").Split(',').Select(int.Parse).ToArray();
            bool full = res == "full";
            var size = full ? new[] { 0, 0 } : res.Split('x').Select(int.Parse).ToArray();
            _burn.Start(new GpuBurnSettings
            {
                Fullscreen = full, Width = size[0], Height = size[1], Msaa = msaa,
                Shells = intensity[0], Iterations = intensity[1],
                AdapterName = _gpus.Count > 0 ? _gpus[0].Name : ""
            });
            _gpuBurnOn = true;
            gpuDesc = $"sim ({(full ? "tela cheia" : res)}, {(msaa > 1 ? $"MSAA {msaa}x" : "sem MSAA")}, " +
                      $"{GpuIntensityPanel.Children.OfType<RadioButton>().First(r => r.IsChecked == true).Content}, limite {_gpuTempLimit:0} °C)";
        }

        SetStressControls(running: true);
        SetStatus("Rodando", alert: false);
        Log($"Iniciado · CPU {(cpu ? $"sim (limite {_tempLimit:0} °C)" : "não")} · RAM {(ram ? $"sim ({fraction:P0} da livre)" : "não")} · " +
            $"GPU {gpuDesc} · {(minutes > 0 ? $"{minutes:0.##} min" : "sem limite de tempo")}");
    }

    private void StopStress(string reason)
    {
        if (TestRunning) AddEvent("", "Stress test", reason, reason.StartsWith("ABORTADO") ? "abortado" : "ok");
        if (!TestRunning) return;
        var errors = _stress.MemoryErrors;
        var passes = _stress.MemoryPasses;
        bool hadRam = _stress.MemoryAllocatedBytes > 0;
        bool hadCpu = _stress.Running;
        _stress.Stop();

        string gpuSummary = "";
        if (_gpuBurnOn)
        {
            _burn.Stop();
            _gpuBurnOn = false;
            // "Pontuação" no estilo FurMark: frames renderizados e FPS médio.
            gpuSummary = $" · GPU: {_burn.Frames:N0} frames, média {_burn.AverageFps:0} FPS, temp. máx. {_gpuMaxTemp:0.#} °C";
        }
        SetStressControls(running: false);

        bool aborted = reason.StartsWith("ABORTADO");
        SetStatus(aborted ? "Abortado" : "Parado", alert: aborted);
        Log($"{reason} · duração {DateTime.Now - _stressStart:hh\\:mm\\:ss}" +
            (hadCpu ? $" · CPU temp. máx. {_stressMaxTemp:0.#} °C" : "") +
            (hadRam ? $" · RAM {passes} passes, {errors} erros" : "") + gpuSummary);

        // Gera e armazena os dados do relatório de estresse
        var (totalMem, _) = Optimizer.MemoryStatus();
        string ramText = totalMem > 0 ? $"{totalMem / (1024.0 * 1024 * 1024):0.#} GB" : "RAM";

        string cpuName = _monitor?.Rows.FirstOrDefault(r => r.Hardware.Contains("CPU", StringComparison.OrdinalIgnoreCase))?.Hardware
                         ?? Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Processador";

        string gpuName = _gpus.Count > 0 ? _gpus[0].Name : "GPU";
        string gpuVram = _gpus.Count > 0 ? _gpus[0].Subtitle : "";

        _lastStressReport = new StressReportData
        {
            TestDate = DateTime.Now,
            Duration = DateTime.Now - _stressStart,
            WasAborted = aborted,
            AbortReason = reason,
            StatusText = aborted ? reason : "Concluído com Êxito",
            CpuName = cpuName,
            CpuCoresThreads = $"{Environment.ProcessorCount} threads lógicas",
            CpuMaxTemp = _stressMaxTemp,
            CpuTempLimit = (float)_tempLimit,
            CpuMaxPowerWatts = (float)(_monitor?.CpuPower ?? 0),
            CpuAvgLoad = (float)(_monitor?.CpuLoad ?? 100),
            GpuName = gpuName,
            GpuVram = gpuVram,
            GpuMaxTemp = _gpuMaxTemp,
            GpuTempLimit = (float)_gpuTempLimit,
            GpuMaxPowerWatts = (float)(MainGpuPower() ?? 0),
            GpuAvgFps = _burn.AverageFps,
            GpuTotalFrames = _burn.Frames,
            RamTotalText = ramText,
            RamPasses = passes,
            RamErrors = errors,
            RecentLogs = StressLog.Items.Cast<object>().Select(o => o.ToString() ?? "").TakeLast(20).ToList()
        };

        try
        {
            var reportWin = new StressReportWindow(_lastStressReport) { Owner = this };
            reportWin.Show();
        }
        catch { }
    }

    private void BtnStressReport_Click(object sender, RoutedEventArgs e)
    {
        if (_lastStressReport == null)
        {
            var (totalMem, _) = Optimizer.MemoryStatus();
            string ramText = totalMem > 0 ? $"{totalMem / (1024.0 * 1024 * 1024):0.#} GB" : "RAM";

            string cpuName = _monitor?.Rows.FirstOrDefault(r => r.Hardware.Contains("CPU", StringComparison.OrdinalIgnoreCase))?.Hardware
                             ?? Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Processador";

            string gpuName = _gpus.Count > 0 ? _gpus[0].Name : "GPU";
            string gpuVram = _gpus.Count > 0 ? _gpus[0].Subtitle : "";

            _lastStressReport = new StressReportData
            {
                TestDate = DateTime.Now,
                Duration = TimeSpan.Zero,
                WasAborted = false,
                StatusText = "Aguardando Teste",
                CpuName = cpuName,
                CpuCoresThreads = $"{Environment.ProcessorCount} threads lógicas",
                CpuMaxTemp = _stressMaxTemp,
                CpuTempLimit = (float)_tempLimit,
                CpuMaxPowerWatts = (float)(_monitor?.CpuPower ?? 0),
                CpuAvgLoad = (float)(_monitor?.CpuLoad ?? 0),
                GpuName = gpuName,
                GpuVram = gpuVram,
                GpuMaxTemp = _gpuMaxTemp,
                GpuTempLimit = (float)_gpuTempLimit,
                GpuMaxPowerWatts = (float)(MainGpuPower() ?? 0),
                GpuAvgFps = _burn.AverageFps,
                GpuTotalFrames = _burn.Frames,
                RamTotalText = ramText,
                RamPasses = _stress.MemoryPasses,
                RamErrors = _stress.MemoryErrors,
                RecentLogs = StressLog.Items.Cast<object>().Select(o => o.ToString() ?? "").TakeLast(20).ToList()
            };
        }

        try
        {
            var win = new StressReportWindow(_lastStressReport) { Owner = this };
            win.Show();
        }
        catch { }
    }

    private void SetStressControls(bool running)
    {
        BtnStress.Content = running ? "PARAR" : "INICIAR";
        BtnStress.Style = (Style)FindResource(running ? "OutlineButton" : "PrimaryButton");
        ChkCpu.IsEnabled = ChkRam.IsEnabled = ChkGpu.IsEnabled = !running;
        RamFractionPanel.IsEnabled = !running && ChkRam.IsChecked == true;
        GpuOptions.IsEnabled = GpuTempLimit.IsEnabled = !running && ChkGpu.IsChecked == true;
        TempLimit.IsEnabled = TxtDuration.IsEnabled = !running;
    }

    /// <summary>Alerta = cartão invertido (branco com texto preto).</summary>
    private void SetStatus(string text, bool alert)
    {
        StStatus.Text = text;
        StatusCard.Background = alert ? Fg : Card;
        StStatus.Foreground = alert ? Ink : Fg;
        StStatusLabel.Foreground = alert ? Ink : Muted;
    }

    /// <summary>Temperatura do núcleo da GPU principal (dedicada).</summary>
    private float? MainGpuTemp()
    {
        if (_monitor.GpuTemperature is float gt) return gt;
        if (_gpus.Count == 0) return null;
        var temps = _monitor.Rows.Where(r => r.Hardware == _gpus[0].Name && r.Type == SensorType.Temperature).ToList();
        return (temps.FirstOrDefault(r => r.Name == "GPU Core") ?? temps.FirstOrDefault())?.RawValue;
    }

    /// <summary>Consumo da GPU principal em W: NVML direto -> NVML Power Samples -> LHM Power -> NvAPI TDP% × Power Limit.</summary>
    private float? MainGpuPower()
    {
        if (_gpus.Count > 0)
        {
            var g = _gpus[0];
            if (g.NvmlHandle != IntPtr.Zero)
            {
                if (Nvml.PowerUsageMw(g.NvmlHandle) is uint mw && mw > 0)
                    return mw / 1000f;
                if (Nvml.PowerSampleMw(g.NvmlHandle) is uint sampleMw && sampleMw > 0)
                    return sampleMw / 1000f;
            }
        }

        if (_monitor.GpuPower is float lhmWatts && lhmWatts > 0)
            return lhmWatts;

        if (_gpus.Count > 0 && _gpus[0].NvmlHandle != IntPtr.Zero && _monitor.GpuBoardPowerPercent is float pct && pct > 0)
        {
            uint? limitMw = Nvml.PowerLimitMw(_gpus[0].NvmlHandle) ?? Nvml.PowerDefaultMw(_gpus[0].NvmlHandle);
            if (limitMw is uint lmw && lmw > 0)
                return (lmw / 1000f) * (pct / 100f);
        }

        return null;
    }

    private string MainGpuPerfCap()
    {
        if (_gpus.Count == 0) return "";
        return _gpus[0].LiveExtras().FirstOrDefault(kv => kv.Key.StartsWith("PerfCap")).Value ?? "";
    }

    private void UpdateStressPanel()
    {
        float? temp = _monitor.CpuTemperature;
        float? load = _monitor.CpuLoad;
        float? power = _monitor.CpuPower;
        float? gTemp = MainGpuTemp();
        float? gPower = MainGpuPower();

        if (temp is float t)
        {
            _tempHistory.Add(t);
            if (_tempHistory.Count > HistoryLength) _tempHistory.RemoveAt(0);
            if (_stress.Running && t > _stressMaxTemp) _stressMaxTemp = t;
        }
        if (gTemp is float gt)
        {
            _gpuTempHistory.Add(gt);
            if (_gpuTempHistory.Count > HistoryLength) _gpuTempHistory.RemoveAt(0);
            if (_gpuBurnOn && gt > _gpuMaxTemp) _gpuMaxTemp = gt;
        }

        var defaultBrush = TryFindResource("Fg") as Brush ?? Brushes.White;
        StTemp.Text = temp == null ? "—" : $"{temp:0.0} °C";
        StTemp.Foreground = GetTempBrush(temp, defaultBrush);
        StTempMax.Text = _stressMaxTemp > 0 ? $"máx. {_stressMaxTemp:0.0} °C" : "máx. —";
        StLoad.Text = load == null ? "carga —" : $"carga {load:0} %";
        StPower.Text = power == null ? "—" : $"{power:0.#} W";

        StGpuTemp.Text = gTemp == null ? "—" : $"{gTemp:0.0} °C";
        StGpuTemp.Foreground = GetTempBrush(gTemp, defaultBrush);
        StGpuTempMax.Text = _gpuMaxTemp > 0 ? $"máx. {_gpuMaxTemp:0.0} °C" : "máx. —";
        StGpuPower.Text = gPower == null ? "—" : $"{gPower:0.#} W";
        string cap = MainGpuPerfCap();
        StGpuCap.Text = cap.Length > 0 ? $"limitador: {cap}" : "—";
        StFps.Text = _gpuBurnOn && _burn.Fps > 0 ? $"{_burn.Fps:0}" : "—";
        StFpsAvg.Text = _gpuBurnOn && _burn.AverageFps > 0 ? $"média {_burn.AverageFps:0}" : "média —";

        if (TestRunning)
        {
            var elapsed = DateTime.Now - _stressStart;
            StElapsed.Text = elapsed.ToString(@"hh\:mm\:ss");
            StRam.Text = _stress.MemoryAllocatedBytes > 0
                ? $"{_stress.MemoryPasses} / {_stress.MemoryErrors}"
                : "—";

            if (_stress.Running && temp >= _tempLimit)
                StopStress($"ABORTADO: CPU a {temp:0.#} °C atingiu o limite de {_tempLimit:0} °C");
            else if (_gpuBurnOn && gTemp >= _gpuTempLimit)
                StopStress($"ABORTADO: GPU a {gTemp:0.#} °C atingiu o limite de {_gpuTempLimit:0} °C");
            else if (_stress.MemoryErrors > 0)
                StopStress($"ABORTADO: {_stress.MemoryErrors} erros de memória detectados");
            else if (_gpuBurnOn && !_burn.Running)
                StopStress(_burn.Error != null ? $"ABORTADO: falha na GPU ({_burn.Error})"
                                               : "Janela da GPU fechada pelo usuário");
            else if (_stressDuration > TimeSpan.Zero && elapsed >= _stressDuration)
                StopStress("Concluído (tempo esgotado)");
        }

        if (PageStress.IsVisible) DrawChart();
    }

    private void Log(string msg)
    {
        StressLog.Items.Add($"{DateTime.Now:HH:mm:ss}  {msg}");
        StressLog.ScrollIntoView(StressLog.Items[^1]);
    }

    private void TempChart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawChart();

    /// <summary>Desenha o histórico de temperatura da CPU (branco) e da GPU (cinza) com as linhas de limite.</summary>
    private void DrawChart()
    {
        TempChart.Children.Clear();
        double w = TempChart.ActualWidth, h = TempChart.ActualHeight;
        if (w < 50 || h < 40) return;

        const double left = 36, top = 6, bottom = 6;
        double plotW = w - left, plotH = h - top - bottom;
        double yMin = 20, yMax = Math.Max(110, Math.Max(_tempLimit, _gpuTempLimit) + 10);
        double Y(double v) => top + plotH * (1 - (Math.Clamp(v, yMin, yMax) - yMin) / (yMax - yMin));

        var gridBrush = (Brush)FindResource("Line");
        for (double v = yMin; v <= yMax; v += 20)
        {
            TempChart.Children.Add(new Line { X1 = left, X2 = w, Y1 = Y(v), Y2 = Y(v), Stroke = gridBrush });
            var lbl = new TextBlock { Text = $"{v:0}°", FontSize = 10, Foreground = (Brush)FindResource("Faint"),
                                      FontFamily = (FontFamily)FindResource("Mono") };
            Canvas.SetLeft(lbl, 0); Canvas.SetTop(lbl, Y(v) - 7);
            TempChart.Children.Add(lbl);
        }

        void LimitLine(double v, Brush b) => TempChart.Children.Add(new Line
        {
            X1 = left, X2 = w, Y1 = Y(v), Y2 = Y(v),
            Stroke = b, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 }
        });
        LimitLine(_tempLimit, Muted);
        if (ChkGpu.IsChecked == true) LimitLine(_gpuTempLimit, (Brush)FindResource("Faint"));

        double step = plotW / (HistoryLength - 1);
        void Series(List<double> data, Brush stroke, bool fill)
        {
            if (data.Count < 2) return;
            int offset = HistoryLength - data.Count; // alinha à direita
            var line = new Polyline { Stroke = stroke, StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round };
            for (int i = 0; i < data.Count; i++)
                line.Points.Add(new Point(left + (offset + i) * step, Y(data[i])));
            if (fill)
            {
                var area = new Polygon { Fill = new SolidColorBrush(Color.FromArgb(0x16, ((SolidColorBrush)FindResource("Fg")).Color.R, ((SolidColorBrush)FindResource("Fg")).Color.G, ((SolidColorBrush)FindResource("Fg")).Color.B)) };
                foreach (var p in line.Points) area.Points.Add(p);
                area.Points.Add(new Point(line.Points[^1].X, top + plotH));
                area.Points.Add(new Point(line.Points[0].X, top + plotH));
                TempChart.Children.Add(area);
            }
            TempChart.Children.Add(line);
        }
        Series(_gpuTempHistory, Muted, fill: false);
        Series(_tempHistory, Fg, fill: true);
    }
}
