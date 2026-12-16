using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using LibreHardwareMonitor.Hardware;
using NvAPIWrapper.GPU;

namespace LuminiTray;

public enum FanSourceType
{
    Motherboard,
    Controller,
    NvidiaGpu,
    AmdGpu,
    IntelGpu
}

public enum CurveTempSource
{
    Cpu,
    Gpu,
    MixedMax,   // Maior entre CPU e GPU
    GpuHotSpot  // GPU Hot Spot (ponto mais quente do silício)
}

public sealed class FanCurvePoint
{
    public double Temp { get; set; }
    public double Pwm { get; set; }

    public FanCurvePoint(double temp, double pwm)
    {
        Temp = Math.Clamp(temp, 0, 105);
        Pwm = Math.Clamp(pwm, 0, 100);
    }
}

public sealed class FanCurve
{
    public string Name { get; set; } = "Equilibrada";
    public CurveTempSource TempSource { get; set; } = CurveTempSource.Cpu;
    public double RampUpSeconds { get; set; } = 4.0;   // 3 a 5s para absorver picos rápidos (ex: Ryzen X3D)
    public double RampDownSeconds { get; set; } = 8.0; // 8s descida gradual sem oscilação
    public List<FanCurvePoint> Points { get; set; } = new();

    public FanCurve()
    {
        // Curva padrão equilibrada com platô suave em idle/navegação (anti-sanfona em Ryzen X3D / Intel modernos)
        Points.Add(new FanCurvePoint(38, 25));
        Points.Add(new FanCurvePoint(52, 32));
        Points.Add(new FanCurvePoint(64, 45));
        Points.Add(new FanCurvePoint(74, 62));
        Points.Add(new FanCurvePoint(82, 82));
        Points.Add(new FanCurvePoint(88, 100));
        RampUpSeconds = 4.0;
        RampDownSeconds = 9.0;
    }

    public static FanCurve CreateQuiet(CurveTempSource source = CurveTempSource.Cpu) => new()
    {
        Name = "Silencioso",
        TempSource = source,
        RampUpSeconds = 6.0,
        RampDownSeconds = 12.0,
        Points = new List<FanCurvePoint>
        {
            new(40, 20),
            new(55, 25),
            new(65, 35),
            new(75, 50),
            new(83, 72),
            new(90, 95)
        }
    };

    public static FanCurve CreatePerformance(CurveTempSource source = CurveTempSource.Cpu) => new()
    {
        Name = "Desempenho",
        TempSource = source,
        RampUpSeconds = 2.5,
        RampDownSeconds = 7.0,
        Points = new List<FanCurvePoint>
        {
            new(35, 32),
            new(50, 42),
            new(62, 58),
            new(72, 76),
            new(80, 92),
            new(86, 100)
        }
    };

    public static FanCurve CreateGpuQuiet(CurveTempSource source = CurveTempSource.Gpu) => new()
    {
        Name = "Silencioso (GPU)",
        TempSource = source,
        RampUpSeconds = 4.0,
        RampDownSeconds = 10.0,
        Points = new List<FanCurvePoint>
        {
            new(45, 0),   // Zero RPM seguro (via Auto do VBIOS)
            new(52, 30),  // Piso mínimo seguro NVIDIA RTX
            new(62, 38),
            new(70, 50),
            new(78, 68),
            new(85, 90)
        }
    };

    public static FanCurve CreateGpuDefault(CurveTempSource source = CurveTempSource.Gpu) => new()
    {
        Name = "Equilibrado (GPU)",
        TempSource = source,
        RampUpSeconds = 3.0,
        RampDownSeconds = 8.0,
        Points = new List<FanCurvePoint>
        {
            new(42, 0),   // Zero RPM em repouso
            new(50, 32),  // Partida acima do mínimo VBIOS
            new(60, 45),
            new(68, 58),
            new(76, 75),
            new(83, 100)
        }
    };

    public static FanCurve CreateGpuPerformance(CurveTempSource source = CurveTempSource.Gpu) => new()
    {
        Name = "Desempenho (GPU)",
        TempSource = source,
        RampUpSeconds = 2.0,
        RampDownSeconds = 6.0,
        Points = new List<FanCurvePoint>
        {
            new(35, 30),  // Rotação mínima silenciosa contínua
            new(48, 40),
            new(58, 55),
            new(66, 72),
            new(74, 88),
            new(80, 100)
        }
    };

    public double Evaluate(double temp)
    {
        if (Points.Count == 0) return 50.0;
        var sorted = Points.OrderBy(p => p.Temp).ToList();
        if (temp <= sorted[0].Temp) return sorted[0].Pwm;
        if (temp >= sorted[^1].Temp) return sorted[^1].Pwm;

        for (int i = 0; i < sorted.Count - 1; i++)
        {
            var p1 = sorted[i];
            var p2 = sorted[i + 1];
            if (temp >= p1.Temp && temp <= p2.Temp)
            {
                double range = p2.Temp - p1.Temp;
                if (range <= 0.001) return p1.Pwm;
                double factor = (temp - p1.Temp) / range;
                return p1.Pwm + factor * (p2.Pwm - p1.Pwm);
            }
        }
        return sorted[^1].Pwm;
    }
}

public sealed class FanChannel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string HardwareName { get; set; } = "";
    public FanSourceType SourceType { get; set; }
    public ISensor? LhmControlSensor { get; set; }
    public ISensor? LhmRpmSensor { get; set; }
    public int GpuIndex { get; set; }
    public int CoolerId { get; set; }

    public float CurrentRpm { get; set; }
    public float CurrentPwm { get; set; }
    public float TargetPwm { get; set; }
    public bool IsManual { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsLocked100 { get; set; } // Trava de segurança para Bomba de Water Cooler (AIO)
    public float MinSafePwm { get; set; } = 0f; // Piso mínimo do VBIOS (ex.: 30% em RTX 30/40/50)
    public bool IsInZeroRpmAuto { get; private set; }
    public DateTime LastPulseTime { get; set; } = DateTime.MinValue; // Heartbeat anti-timeout para BIOS / Super I/O

    public FanCurve Curve { get; set; } = new();
    public double SmoothedTemp { get; set; } = 40.0;
    public double AppliedFilteredPwm { get; set; } = 40.0;
    public DateTime LastUpdateTime { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Resolve o comando PWM seguro para GPUs NVIDIA: nunca envia Manual(0..MinSafePwm-1),
    /// delegando para Auto (Zero RPM nativo do VBIOS) com histerese de partida/parada.
    /// </summary>
    public static (bool UseAutoZeroRpm, float SafePwm) ResolveSafeGpuPwm(float requestedPwm, float minSafePwm, bool currentlyInZeroRpm)
    {
        requestedPwm = Math.Clamp(requestedPwm, 0f, 100f);
        if (minSafePwm <= 0f)
            return (false, requestedPwm);

        if (requestedPwm <= 5f)
            return (true, 0f);

        if (requestedPwm < minSafePwm)
        {
            if (currentlyInZeroRpm)
                return (true, 0f);

            if (requestedPwm <= Math.Max(5f, minSafePwm - 8f))
                return (true, 0f);

            return (false, minSafePwm);
        }

        return (false, requestedPwm);
    }

    public void SetPwm(float percent)
    {
        if (IsReadOnly) return;

        percent = Math.Clamp(percent, 0, 100);
        TargetPwm = percent;

        if (SourceType is FanSourceType.Motherboard or FanSourceType.Controller)
        {
            try
            {
                LhmControlSensor?.Control?.SetSoftware(percent);
                CurrentPwm = percent;
            }
            catch { }
        }
        else if (SourceType == FanSourceType.NvidiaGpu)
        {
            var (useAuto, safePwm) = ResolveSafeGpuPwm(percent, MinSafePwm, IsInZeroRpmAuto);
            if (useAuto)
            {
                if (!IsInZeroRpmAuto)
                    RestoreNvidiaCoolerToAuto();
                IsInZeroRpmAuto = true;
                TargetPwm = 0f;
                CurrentPwm = 0f;
                return;
            }

            IsInZeroRpmAuto = false;
            TargetPwm = safePwm;
            try
            {
                if (LhmControlSensor?.Control != null)
                {
                    LhmControlSensor.Control.SetSoftware(safePwm);
                    CurrentPwm = safePwm;
                    return;
                }

                var gpus = PhysicalGPU.GetPhysicalGPUs();
                if (GpuIndex >= 0 && GpuIndex < gpus.Length)
                {
                    gpus[GpuIndex].CoolerInformation.SetCoolerSettings(CoolerId, (int)Math.Round(safePwm));
                    CurrentPwm = safePwm;
                }
            }
            catch { }
        }
        else if (SourceType == FanSourceType.AmdGpu)
        {
            try
            {
                AdlNative.SetFanSpeedPercent(GpuIndex, (int)Math.Round(percent));
                CurrentPwm = percent;
            }
            catch { }
        }
        else if (SourceType == FanSourceType.IntelGpu)
        {
            try
            {
                IgclNative.SetFanSpeed(GpuIndex, (int)Math.Round(percent));
                CurrentPwm = percent;
            }
            catch { }
        }
    }

    private void RestoreNvidiaCoolerToAuto()
    {
        try
        {
            if (LhmControlSensor?.Control != null)
            {
                LhmControlSensor.Control.SetDefault();
                return;
            }

            var gpus = PhysicalGPU.GetPhysicalGPUs();
            if (GpuIndex >= 0 && GpuIndex < gpus.Length)
            {
                gpus[GpuIndex].CoolerInformation.RestoreCoolerSettingsToDefault(CoolerId);
            }
        }
        catch { }
    }

    public void RestoreDefault()
    {
        IsManual = false;
        IsLocked100 = false;
        IsInZeroRpmAuto = false;
        if (IsReadOnly) return;

        if (SourceType is FanSourceType.Motherboard or FanSourceType.Controller)
        {
            try
            {
                LhmControlSensor?.Control?.SetDefault();
            }
            catch { }
        }
        else if (SourceType == FanSourceType.NvidiaGpu)
        {
            RestoreNvidiaCoolerToAuto();
        }
        else if (SourceType == FanSourceType.AmdGpu)
        {
            try
            {
                AdlNative.RestoreFanSpeedToDefault(GpuIndex);
            }
            catch { }
        }
        else if (SourceType == FanSourceType.IntelGpu)
        {
            try
            {
                // Em Intel IGCL, 0 ou default restaura
                IgclNative.SetFanSpeed(GpuIndex, 0);
            }
            catch { }
        }
    }
}

/// <summary>
/// Serviço central de controle de ventoinhas com motor de curvas, histerese anti-spike e fail-safe de BIOS.
/// </summary>
public sealed class FanControlService : IDisposable
{
    private readonly SensorMonitor _monitor;
    private readonly Computer _computer;
    private readonly ObservableCollection<FanChannel> _channels = new();
    private readonly object _syncLock = new();
    private bool _isInitialized;
    private bool _disposed;
    private ISensor? _gpuFanRpmSensor;
    private readonly List<ISensor> _gpuFanRpmSensors = new();
    private readonly List<ISensor> _gpuFanControlSensors = new();
    private System.Threading.Timer? _backgroundTimer;

    public ObservableCollection<FanChannel> Channels => _channels;
    public double LastCpuTemp { get; private set; } = 40.0;
    public double LastGpuTemp { get; private set; } = 40.0;
    public double LastGpuHotSpotTemp { get; private set; } = 40.0;
    public bool HasGpuHotSpotSensor { get; private set; }

    public double GetActiveGpuCurveTemp() =>
        (GpuCurve.TempSource == CurveTempSource.GpuHotSpot && HasGpuHotSpotSensor) ? LastGpuHotSpotTemp : LastGpuTemp;

    public HardwarePlatformInfo PlatformInfo { get; private set; } = HardwarePlatformInfo.Detect();
    public NotebookThermalBackend ThermalBackend { get; } = new();
    public NotebookOemWmiBackend OemWmiBackend { get; } = new();
    public NotebookEcFanController EcController { get; } = new();
    public bool HasWritableCpuFans => _channels.Any(c => c.SourceType is FanSourceType.Motherboard or FanSourceType.Controller && !c.IsReadOnly);

    /// <summary>
    /// Indica se o controle inteligente de software está ativo.
    /// Se falso, as ventoinhas operam sob controle nativo da BIOS e firmware dos fabricantes.
    /// </summary>
    public bool IsControlActive { get; private set; } = true;

    public static FanControlService? Instance { get; private set; }

    public FanCurve CpuCurve { get; set; } = new() { Name = "Curva CPU", TempSource = CurveTempSource.Cpu };
    public FanCurve GpuCurve { get; set; } = FanCurve.CreateGpuDefault();

    public FanControlService(SensorMonitor monitor)
    {
        Instance = this;
        _monitor = monitor;
        _computer = monitor.GetComputer();
        CpuCurve.TempSource = CurveTempSource.Cpu;
        GpuCurve.TempSource = CurveTempSource.Gpu;
    }

    /// <summary>
    /// Alterna entre controle de ventoinhas por software e devolução integral à BIOS/Firmware.
    /// </summary>
    public void SetControlActive(bool active)
    {
        lock (_syncLock)
        {
            IsControlActive = active;
            if (active)
            {
                StartBackgroundLoop();
            }
            else
            {
                RestoreAllToBios();
                StopBackgroundLoop();
            }
        }
    }

    public void DiscoverFans()
    {
        lock (_syncLock)
        {
            _channels.Clear();
            _gpuFanRpmSensor = null;
            _gpuFanRpmSensors.Clear();
            _gpuFanControlSensors.Clear();

            // 1. Placa-mãe Super I/O e sensores de telemetria via LibreHardwareMonitor
            // Sincroniza com o lock do SensorMonitor para evitar concorrência no barramento LPC/SMBus
            try
            {
                lock (_monitor.SyncLock)
                {
                    foreach (var hw in _computer.Hardware)
                    {
                        hw.Update();
                        WalkHardware(hw);
                    }
                }
            }
            catch { }

            // 2. GPU NVIDIA via NvAPIWrapper (Controle real de cooler PWM)
            try
            {
                var nvgpus = PhysicalGPU.GetPhysicalGPUs();
                for (int i = 0; i < nvgpus.Length; i++)
                {
                    var gpu = nvgpus[i];
                    var coolerInfo = gpu.CoolerInformation;
                    var coolers = coolerInfo.Coolers.ToList();
                    int cIndex = 1;
                    int coolerFlatIdx = 0;
                    foreach (var cooler in coolers)
                    {
                        var lhmCtrl = coolerFlatIdx < _gpuFanControlSensors.Count ? _gpuFanControlSensors[coolerFlatIdx] : null;
                        var lhmRpm = coolerFlatIdx < _gpuFanRpmSensors.Count ? _gpuFanRpmSensors[coolerFlatIdx] : _gpuFanRpmSensor;
                        coolerFlatIdx++;

                        float hwMin = Math.Max(lhmCtrl?.Control?.MinSoftwareValue ?? 0f, cooler.DefaultMinimumLevel);
                        float minSafe = Math.Clamp(Math.Max(30f, hwMin), 30f, 50f);

                        var ch = new FanChannel
                        {
                            Id = $"GPU_NV_{i}_{cooler.CoolerId}",
                            Name = coolers.Count > 1 ? $"Ventoinha {cIndex++} (GPU)" : "Ventoinha da GPU",
                            HardwareName = gpu.FullName,
                            SourceType = FanSourceType.NvidiaGpu,
                            GpuIndex = i,
                            CoolerId = cooler.CoolerId,
                            MinSafePwm = minSafe,
                            CurrentPwm = cooler.CurrentLevel,
                            TargetPwm = cooler.CurrentLevel,
                            LhmControlSensor = lhmCtrl,
                            LhmRpmSensor = lhmRpm,
                            CurrentRpm = lhmRpm?.Value ?? 0f,
                            Curve = GpuCurve
                        };
                        _channels.Add(ch);
                    }
                }
            }
            catch { }

            // 3. GPU AMD via AdlNative
            try
            {
                if (AdlNative.IsAvailable)
                {
                    var adapters = AdlNative.Adapters;
                    for (int i = 0; i < adapters.Length; i++)
                    {
                        int currentPwm = AdlNative.GetFanSpeedPercent(adapters[i].AdapterIndex);
                        if (currentPwm >= 0)
                        {
                            var ch = new FanChannel
                            {
                                Id = $"GPU_AMD_{adapters[i].AdapterIndex}",
                                Name = "Ventoinha da GPU (AMD Radeon)",
                                HardwareName = adapters[i].AdapterName,
                                SourceType = FanSourceType.AmdGpu,
                                GpuIndex = adapters[i].AdapterIndex,
                                CurrentPwm = currentPwm,
                                TargetPwm = currentPwm,
                                LhmRpmSensor = _gpuFanRpmSensor,
                                CurrentRpm = _gpuFanRpmSensor?.Value ?? 0f,
                                Curve = GpuCurve
                            };
                            _channels.Add(ch);
                        }
                    }
                }
            }
            catch { }

            // 4. GPU Intel Arc/Xe via IgclNative
            try
            {
                if (IgclNative.IsAvailable && IgclNative.DeviceCount > 0)
                {
                    for (int i = 0; i < IgclNative.DeviceCount; i++)
                    {
                        var ch = new FanChannel
                        {
                            Id = $"GPU_INTEL_{i}",
                            Name = "Ventoinha da GPU (Intel Arc/Xe)",
                            HardwareName = "Intel Graphics",
                            SourceType = FanSourceType.IntelGpu,
                            GpuIndex = i,
                            CurrentPwm = 50,
                            TargetPwm = 50,
                            LhmRpmSensor = _gpuFanRpmSensor,
                            CurrentRpm = _gpuFanRpmSensor?.Value ?? 0f,
                            Curve = GpuCurve
                        };
                        _channels.Add(ch);
                    }
                }
            }
            catch { }

            // 5. Fallback WMI (Win32_Fan) caso nenhum canal de placa-mãe/controlador tenha sido exposto pelo LHM
            if (!_channels.Any(c => c.SourceType is FanSourceType.Motherboard or FanSourceType.Controller))
            {
                TryDiscoverWmiFans();
            }

            PlatformInfo = HardwarePlatformInfo.Detect();
            _isInitialized = true;
        }
    }

    private void TryDiscoverWmiFans()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT DeviceID, Name, DesiredSpeed FROM Win32_Fan");
            int idx = 1;
            foreach (System.Management.ManagementObject mo in searcher.Get())
            {
                string id = mo["DeviceID"]?.ToString() ?? $"WMI_FAN_{idx}";
                string name = mo["Name"]?.ToString()?.Trim() ?? $"Ventoinha Sistema {idx}";
                float rpm = 0f;
                if (mo["DesiredSpeed"] != null && float.TryParse(mo["DesiredSpeed"].ToString(), out float parsed))
                    rpm = parsed;

                _channels.Add(new FanChannel
                {
                    Id = $"WMI_{id}",
                    Name = $"{name} (BIOS)",
                    HardwareName = "ACPI / WMI Win32_Fan",
                    SourceType = FanSourceType.Motherboard,
                    IsReadOnly = true,
                    CurrentRpm = rpm,
                    Curve = CpuCurve
                });
                idx++;
            }
        }
        catch { }
    }

    private void WalkHardware(IHardware hw)
    {
        // Se for hardware de GPU, captura o sensor de tacômetro (RPM) para associar ao canal oficial da GPU
        // e NÃO adiciona como canal de placa-mãe para evitar duplicatas sem controle.
        if (hw.HardwareType == HardwareType.GpuNvidia ||
            hw.HardwareType == HardwareType.GpuAmd ||
            hw.HardwareType == HardwareType.GpuIntel)
        {
            foreach (var s in hw.Sensors)
            {
                if (s.SensorType == SensorType.Fan)
                {
                    _gpuFanRpmSensors.Add(s);
                    _gpuFanRpmSensor ??= s;
                }
                else if (s.SensorType == SensorType.Control)
                {
                    _gpuFanControlSensors.Add(s);
                }
            }
            return;
        }

        // Encontra controles e fans associados na placa-mãe (Super I/O) ou controladores USB/HID
        var sourceType = hw.HardwareType == HardwareType.Cooler
            ? FanSourceType.Controller
            : FanSourceType.Motherboard;
        var controls = hw.Sensors.Where(s => s.SensorType == SensorType.Control).ToList();
        var fans = hw.Sensors.Where(s => s.SensorType == SensorType.Fan).ToList();
        var pairedFans = new HashSet<ISensor>();

        foreach (var ctrl in controls)
        {
            // Tenta parear com o sensor de RPM mais próximo pelo identificador ou nome
            var matchedFan = fans.FirstOrDefault(f => !pairedFans.Contains(f) && (f.Name.Contains(ctrl.Name) || ctrl.Name.Contains(f.Name)))
                             ?? fans.FirstOrDefault(f => !pairedFans.Contains(f))
                             ?? fans.FirstOrDefault();

            if (matchedFan != null) pairedFans.Add(matchedFan);

            float rpm = matchedFan?.Value ?? 0f;
            float pwm = ctrl.Value ?? 0f;

            var channel = new FanChannel
            {
                Id = ctrl.Identifier.ToString(),
                Name = ctrl.Name,
                HardwareName = hw.Name,
                SourceType = sourceType,
                LhmControlSensor = ctrl,
                LhmRpmSensor = matchedFan,
                CurrentRpm = rpm,
                CurrentPwm = pwm,
                TargetPwm = pwm,
                Curve = CpuCurve
            };
            _channels.Add(channel);
        }

        // Sensores somente-leitura (RPM exposto pela BIOS/EC sem SensorType.Control)
        foreach (var fan in fans)
        {
            if (pairedFans.Contains(fan)) continue;

            _channels.Add(new FanChannel
            {
                Id = fan.Identifier.ToString(),
                Name = $"{fan.Name} (Somente Leitura)",
                HardwareName = hw.Name,
                SourceType = sourceType,
                LhmRpmSensor = fan,
                IsReadOnly = true,
                CurrentRpm = fan.Value ?? 0f,
                Curve = CpuCurve
            });
        }

        foreach (var subHw in hw.SubHardware)
        {
            subHw.Update();
            WalkHardware(subHw);
        }
    }

    /// <summary>
    /// Ciclo de atualização periódico: lê sensores unificados do SensorMonitor, calcula histerese anti-spike e injeta PWM.
    /// </summary>
    public void Tick()
    {
        if (!_isInitialized || _disposed) return;

        UpdateHardwareTemps();

        foreach (var ch in _channels)
        {
            if (ch.LhmRpmSensor?.Value != null)
            {
                ch.CurrentRpm = ch.LhmRpmSensor.Value.Value;
            }
            if (ch.LhmControlSensor?.Value != null && (!IsControlActive || !ch.IsInZeroRpmAuto))
            {
                ch.CurrentPwm = ch.LhmControlSensor.Value.Value;
            }
        }

        // Se o recurso estiver desativado, apenas mantivemos a telemetria sem interferir na BIOS
        if (!IsControlActive) return;

        foreach (var ch in _channels)
        {
            if (ch.IsReadOnly) continue;

            // Se for trava de 100% contínuo (Bomba de Water Cooler / AIO)
            if (ch.IsLocked100)
            {
                var now = DateTime.UtcNow;
                if (ch.CurrentPwm < 99.5f || (now - ch.LastPulseTime).TotalSeconds >= 2.0)
                {
                    ch.SetPwm(100f);
                    ch.LastPulseTime = now;
                }
                continue;
            }

            // Se o usuário estiver no modo manual por slider
            if (ch.IsManual)
            {
                var now = DateTime.UtcNow;
                if (Math.Abs(ch.CurrentPwm - ch.TargetPwm) >= 0.8f || (now - ch.LastPulseTime).TotalSeconds >= 5.0)
                {
                    ch.SetPwm(ch.TargetPwm);
                    ch.LastPulseTime = now;
                }
                continue;
            }

            // Define a curva ativa para este canal (CPU vs GPU)
            var activeCurve = ch.SourceType is FanSourceType.Motherboard or FanSourceType.Controller ? CpuCurve : GpuCurve;
            ch.Curve = activeCurve;

            // Modo automático por curva com HISTERESE e TEMPO DE RESPOSTA ANTI-SPIKE
            double targetTemp = activeCurve.TempSource switch
            {
                CurveTempSource.Cpu => LastCpuTemp,
                CurveTempSource.Gpu => LastGpuTemp,
                CurveTempSource.GpuHotSpot => HasGpuHotSpotSensor ? LastGpuHotSpotTemp : LastGpuTemp,
                CurveTempSource.MixedMax => Math.Max(LastCpuTemp, LastGpuTemp),
                _ => ch.SourceType == FanSourceType.Motherboard ? LastCpuTemp : LastGpuTemp
            };

            // Cálculo do tempo decorrido desde o último tick
            DateTime utcNow = DateTime.UtcNow;
            double dt = (utcNow - ch.LastUpdateTime).TotalSeconds;
            ch.LastUpdateTime = utcNow;
            if (dt <= 0.001 || dt > 5.0) dt = 1.0;

            // Filtro de Histerese (Ramp-up e Ramp-down assimétricos):
            double rampTime = targetTemp > ch.SmoothedTemp
                ? Math.Max(1.0, activeCurve.RampUpSeconds)
                : Math.Max(1.0, activeCurve.RampDownSeconds);

            double alpha = Math.Clamp(dt / rampTime, 0.05, 1.0);
            ch.SmoothedTemp = ch.SmoothedTemp + alpha * (targetTemp - ch.SmoothedTemp);

            // Avalia a curva com a temperatura suavizada anti-spike
            double targetCurvePwm = activeCurve.Evaluate(ch.SmoothedTemp);
            float targetFloat = (float)Math.Round(targetCurvePwm);

            // Injeta no controlador somente se houver variação (evita saturar barramento/driver)
            if (Math.Abs(ch.TargetPwm - targetFloat) >= 0.8f)
            {
                ch.SetPwm(targetFloat);
            }
        }

        // Controle Térmico em 3 Camadas para Notebooks sem Super I/O PWM:
        // Camada 1 (Universal V2): Power Policy + Teto CPU + Turbo Boost + Power Overlay (S0)
        // Camada 2 (Auto-Detect): WMI Oficial OEM (ASUS ATK / Lenovo GameZone)
        // Camada 3 (Opt-In Experimental): Embedded Controller (estilo NBFC)
        if (IsControlActive && PlatformInfo.IsLaptop && !HasWritableCpuFans)
        {
            ThermalBackend.ApplyForTemperature(LastCpuTemp, CpuCurve);
            double curvePwm = ThermalBackend.ForceMaxCooling ? 100.0 : CpuCurve.Evaluate(LastCpuTemp);
            OemWmiBackend.ApplyProfile(curvePwm, ThermalBackend.ForceMaxCooling);
            if (EcController.IsEnabled)
                EcController.ApplyPwm(curvePwm);
        }
    }

    private void UpdateHardwareTemps()
    {
        // Usa a Fonte Única de Verdade (SensorMonitor) para garantir paridade de 100%
        // com a Aba Sensores, Dashboard, Sidebar, Overlay e HWMonitor, sem concorrência no barramento LPC/SMBus.
        var cpuTemp = _monitor.CpuTemperature;
        if (cpuTemp.HasValue && cpuTemp.Value > 0)
        {
            LastCpuTemp = cpuTemp.Value;
        }

        var gpuTemp = _monitor.GpuTemperature;
        if (gpuTemp.HasValue && gpuTemp.Value > 0)
        {
            LastGpuTemp = gpuTemp.Value;
        }

        var hotSpot = _monitor.GpuHotSpotTemperature;
        if (hotSpot.HasValue && hotSpot.Value > 0)
        {
            HasGpuHotSpotSensor = true;
            LastGpuHotSpotTemp = hotSpot.Value;
        }
        else if (!HasGpuHotSpotSensor)
        {
            LastGpuHotSpotTemp = LastGpuTemp;
        }
    }

    /// <summary>
    /// Fail-safe crítico: devolve o controle imediato de todas as ventoinhas para a BIOS e padrão dos drivers.
    /// Chamado ao encerrar o aplicativo ou fechar a janela.
    /// </summary>
    public void RestoreAllToBios()
    {
        lock (_syncLock)
        {
            foreach (var ch in _channels)
            {
                try
                {
                    ch.RestoreDefault();
                }
                catch { }
            }
            ThermalBackend.RestoreOriginal();
            OemWmiBackend.RestoreDefault();
            EcController.RestoreToBios();
        }
    }

    public string BuildDiagnosticReport()
    {
        var p = PlatformInfo;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== LUMINI TRAY · DIAGNÓSTICO DE VENTOINHAS ===");
        sb.AppendLine($"Sistema: {Environment.OSVersion} (Admin: {(p.IsAdmin ? "Sim" : "Não")})");
        sb.AppendLine($"Equipamento: {p.Manufacturer} {p.Model} ({(p.IsLaptop ? "Notebook/Portátil" : "Desktop")})");
        sb.AppendLine($"BIOS: {p.BiosVersion} · PawnIO: {(p.IsPawnIoDetected ? "Detectado" : "Não detectado")}");
        sb.AppendLine($"Temperaturas Atuais: CPU={LastCpuTemp:0.0} °C · GPU={LastGpuTemp:0.0} °C");
        sb.AppendLine($"Canais encontrados: {_channels.Count} (PWM graváveis CPU/Chassi: {(HasWritableCpuFans ? "Sim" : "Não")})");

        foreach (var ch in _channels)
        {
            sb.AppendLine($"  - [{ch.SourceType}] {ch.Name} ({ch.HardwareName}) · RPM={ch.CurrentRpm:0} · ReadOnly={ch.IsReadOnly}");
        }

        if (p.IsLaptop && !HasWritableCpuFans)
        {
            sb.AppendLine($"Camada 1 (Universal V2): {ThermalBackend.StatusSummary}");
            sb.AppendLine($"Camada 2 (OEM WMI): {OemWmiBackend.OemName} · {OemWmiBackend.StatusText}");
            sb.AppendLine($"Camada 3 (EC Experimental): {EcController.LastStatus}");
        }

        sb.AppendLine("Hardwares LHM:");
        try
        {
            lock (_monitor.SyncLock)
            {
                foreach (var hw in _computer.Hardware)
                {
                    int fanCount = hw.Sensors.Count(s => s.SensorType == SensorType.Fan);
                    int ctrlCount = hw.Sensors.Count(s => s.SensorType == SensorType.Control);
                    sb.AppendLine($"  * {hw.HardwareType}: {hw.Name} (Fans={fanCount}, Controls={ctrlCount})");
                    foreach (var sub in hw.SubHardware)
                    {
                        int sf = sub.Sensors.Count(s => s.SensorType == SensorType.Fan);
                        int sc = sub.Sensors.Count(s => s.SensorType == SensorType.Control);
                        sb.AppendLine($"    > Sub: {sub.HardwareType} {sub.Name} (Fans={sf}, Controls={sc})");
                    }
                }
            }
        }
        catch { }

        return sb.ToString();
    }

    /// <summary>
    /// Inicia o ciclo de atualização em segundo plano desacoplado da interface gráfica.
    /// Continua executando mesmo quando a janela estiver minimizada ou oculta na bandeja.
    /// </summary>
    public void StartBackgroundLoop(int intervalMs = 1000)
    {
        lock (_syncLock)
        {
            _backgroundTimer?.Dispose();
            _backgroundTimer = new System.Threading.Timer(_ =>
            {
                try
                {
                    Tick();
                }
                catch { }
            }, null, intervalMs, intervalMs);
        }
    }

    public void StopBackgroundLoop()
    {
        lock (_syncLock)
        {
            _backgroundTimer?.Dispose();
            _backgroundTimer = null;
        }
    }

    /// <summary>
    /// Restaura curvas e configurações personalizadas salvas pelo usuário em AppSettings.
    /// </summary>
    public void ApplySettings(FanControlSaveSettings? settings)
    {
        if (settings == null) return;
        lock (_syncLock)
        {
            IsControlActive = settings.IsControlActive;
            EcController.Configure(
                settings.ExperimentalEcEnabled,
                settings.ExperimentalEcProfileId,
                settings.CustomEcWriteReg,
                settings.CustomEcReadReg,
                settings.CustomEcMaxVal,
                settings.CustomEcResetVal);

            if (settings.CpuCurve != null && settings.CpuCurve.Points.Count >= 2)
            {
                CpuCurve.Name = settings.CpuCurve.Name;
                CpuCurve.RampUpSeconds = Math.Max(1.0, settings.CpuCurve.RampUpSeconds);
                CpuCurve.RampDownSeconds = Math.Max(1.0, settings.CpuCurve.RampDownSeconds);
                if (Enum.TryParse<CurveTempSource>(settings.CpuCurve.TempSource, out var src))
                    CpuCurve.TempSource = src;
                CpuCurve.Points = settings.CpuCurve.Points.Select(p => new FanCurvePoint(p.Temp, p.Pwm)).ToList();
            }

            if (settings.GpuCurve != null && settings.GpuCurve.Points.Count >= 2)
            {
                GpuCurve.Name = settings.GpuCurve.Name;
                GpuCurve.RampUpSeconds = Math.Max(1.0, settings.GpuCurve.RampUpSeconds);
                GpuCurve.RampDownSeconds = Math.Max(1.0, settings.GpuCurve.RampDownSeconds);
                if (Enum.TryParse<CurveTempSource>(settings.GpuCurve.TempSource, out var src))
                    GpuCurve.TempSource = src;
                GpuCurve.Points = settings.GpuCurve.Points.Select(p => new FanCurvePoint(p.Temp, p.Pwm)).ToList();
            }

            foreach (var ch in _channels)
            {
                if (settings.Channels.TryGetValue(ch.Id, out var state))
                {
                    ch.IsLocked100 = state.IsLocked100;
                    ch.IsManual = state.IsManual;
                    ch.TargetPwm = state.TargetPwm;
                    if (ch.IsLocked100)
                    {
                        ch.SetPwm(100f);
                        ch.LastPulseTime = DateTime.UtcNow;
                    }
                    else if (ch.IsManual)
                    {
                        ch.SetPwm(ch.TargetPwm);
                        ch.LastPulseTime = DateTime.UtcNow;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Exporta o estado atual das curvas e canais para serialização no AppSettings.
    /// </summary>
    public FanControlSaveSettings ExportSettings()
    {
        lock (_syncLock)
        {
            var s = new FanControlSaveSettings
            {
                IsControlActive = IsControlActive,
                ExperimentalEcEnabled = EcController.IsEnabled,
                ExperimentalEcProfileId = EcController.ActiveProfile.Id,
                CustomEcWriteReg = EcController.ActiveProfile.WriteRegister,
                CustomEcReadReg = EcController.ActiveProfile.ReadRegister,
                CustomEcMaxVal = EcController.ActiveProfile.MaxValue,
                CustomEcResetVal = EcController.ActiveProfile.BiosRestoreValue,
                CpuCurve = new FanCurveSaveConfig
                {
                    Name = CpuCurve.Name,
                    TempSource = CpuCurve.TempSource.ToString(),
                    RampUpSeconds = CpuCurve.RampUpSeconds,
                    RampDownSeconds = CpuCurve.RampDownSeconds,
                    Points = CpuCurve.Points.Select(p => new FanCurvePointSave(p.Temp, p.Pwm)).ToList()
                },
                GpuCurve = new FanCurveSaveConfig
                {
                    Name = GpuCurve.Name,
                    TempSource = GpuCurve.TempSource.ToString(),
                    RampUpSeconds = GpuCurve.RampUpSeconds,
                    RampDownSeconds = GpuCurve.RampDownSeconds,
                    Points = GpuCurve.Points.Select(p => new FanCurvePointSave(p.Temp, p.Pwm)).ToList()
                }
            };

            foreach (var ch in _channels)
            {
                s.Channels[ch.Id] = new FanChannelSaveState
                {
                    IsLocked100 = ch.IsLocked100,
                    IsManual = ch.IsManual,
                    TargetPwm = ch.TargetPwm
                };
            }

            return s;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopBackgroundLoop();
        RestoreAllToBios();
    }
}
