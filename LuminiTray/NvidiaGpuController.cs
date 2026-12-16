using System;
using System.Collections.Generic;
using System.Linq;
using NvAPIWrapper.GPU;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.GPU;
using NvAPIWrapper.Native.GPU.Structures;
using static NvAPIWrapper.Native.GPU.Structures.PerformanceStates20InfoV1;

namespace LuminiTray;

/// <summary>Resultado detalhado da aplicação de undervolt por curva V/F (NVAPI ou fallback NVML).</summary>
public sealed record VfApplyResult(
    bool Success,
    string BackendUsed,
    int ActualMv,
    int ActualMhz,
    string? WarningMessage
);

/// <summary>
/// Controlador avançado para GPUs NVIDIA GeForce / RTX.
/// Usa NVML moderno (nvmlDeviceSetClockOffsets v1 / NVML 555+) para Core/VRAM Offset,
/// Power Limit e Thermal Limit, e modo híbrido NVAPI V/F Curve (com fallback automático NVML)
/// para undervolt de precisão por Tensão Alvo (mV) + Clock Alvo (MHz).
/// </summary>
public sealed class NvidiaGpuController : IGpuController
{
    public const uint MinIdleClockMhz = 210u;
    public const string BackendNvApiVfCurve = "NVAPI_VF_CURVE";
    public const string BackendNvmlFallback = "NVML_VFP_LOCK_FALLBACK";

    public GpuVendor Vendor => GpuVendor.Nvidia;
    public string Name { get; }
    public bool IsSupported { get; private set; } = true;

    public int CoreOffsetMhz { get; private set; } = 0;
    public int MemoryOffsetMhz { get; private set; } = 0;
    public int PowerLimitPercent { get; private set; } = 100;
    public int TempLimitC { get; private set; } = 83;
    public bool CanLockVfp => _nvmlDevice != IntPtr.Zero;

    public string? LastError { get; private set; }
    public int PowerMinPercent { get; private set; } = 50;
    public int PowerMaxPercent { get; private set; } = 130;
    public int DefaultTempLimitC { get; private set; } = 83;
    public (int Min, int Max) CoreOffsetRange { get; private set; } = (-500, 1000);
    public (int Min, int Max) MemOffsetRange { get; private set; } = (-1000, 2000);

    private readonly IntPtr _nvmlDevice = IntPtr.Zero;
    private readonly uint _pciBusId;
    private readonly NvApiVfCurve _vfCurve;
    private VfReferenceCurveData? _referenceCurve;

    public bool IsVfCurveAvailable => _vfCurve.IsAvailable;
    public VfReferenceCurveData? ReferenceCurve => _referenceCurve;
    public string ActiveVfBackend { get; private set; } = BackendNvmlFallback;

    public NvidiaGpuController(string gpuName)
    {
        Name = gpuName;
        try
        {
            if (Nvml.Available)
            {
                var devs = Nvml.Devices();
                if (devs.Count > 0)
                {
                    _nvmlDevice = devs[0].Handle;
                    _pciBusId = devs[0].Pci.Bus;
                    ReadInitialHardwareLimits();
                }
            }
        }
        catch { }

        _vfCurve = new NvApiVfCurve(_nvmlDevice != IntPtr.Zero ? _pciBusId : null);
        if (_vfCurve.IsAvailable)
        {
            ActiveVfBackend = BackendNvApiVfCurve;
            _referenceCurve = NvApiVfCurve.LoadReferenceCurve(Name, _vfCurve.PciBusId);
        }
    }

    private void ReadInitialHardwareLimits()
    {
        if (_nvmlDevice == IntPtr.Zero) return;

        var coreInfo = Nvml.GetClockOffset(_nvmlDevice, Nvml.ClockGraphics);
        if (coreInfo.HasValue)
        {
            CoreOffsetMhz = coreInfo.Value.OffsetMhz;
            CoreOffsetRange = (coreInfo.Value.MinMhz, coreInfo.Value.MaxMhz);
        }

        var memInfo = Nvml.GetClockOffset(_nvmlDevice, Nvml.ClockMem);
        if (memInfo.HasValue)
        {
            MemoryOffsetMhz = memInfo.Value.OffsetMhz;
            MemOffsetRange = (memInfo.Value.MinMhz, memInfo.Value.MaxMhz);
        }

        var constraints = Nvml.PowerConstraintsMw(_nvmlDevice);
        uint? defMw = Nvml.PowerDefaultMw(_nvmlDevice);
        uint? curMw = Nvml.PowerLimitMw(_nvmlDevice);
        if (constraints.HasValue && defMw.HasValue && defMw.Value > 0)
        {
            PowerMinPercent = Math.Clamp((int)Math.Round(constraints.Value.Min * 100.0 / defMw.Value), 30, 100);
            PowerMaxPercent = Math.Clamp((int)Math.Round(constraints.Value.Max * 100.0 / defMw.Value), 100, 150);
            if (curMw.HasValue)
                PowerLimitPercent = Math.Clamp((int)Math.Round(curMw.Value * 100.0 / defMw.Value), PowerMinPercent, PowerMaxPercent);
        }

        uint? tempLim = Nvml.GetTemperatureThreshold(_nvmlDevice, Nvml.TempThresholdAcoustic);
        if (tempLim.HasValue && tempLim.Value >= 60 && tempLim.Value <= 95)
        {
            DefaultTempLimitC = (int)tempLim.Value;
            TempLimitC = DefaultTempLimitC;
        }
    }

    /// <summary>Calcula o limite de energia em mW já limitado às restrições da VBIOS.</summary>
    public static uint ComputeClampedPowerMw(int powerPercent, uint defaultMw, uint minMw, uint maxMw)
    {
        if (defaultMw == 0) return minMw;
        uint targetMw = (uint)Math.Round(defaultMw * (powerPercent / 100.0));
        return Math.Clamp(targetMw, minMw, maxMw);
    }

    public bool SetClocks(int coreOffsetMhz, int memOffsetMhz)
    {
        LastError = null;
        int clampedCore = Math.Clamp(coreOffsetMhz, CoreOffsetRange.Min, CoreOffsetRange.Max);
        int clampedMem = Math.Clamp(memOffsetMhz, MemOffsetRange.Min, MemOffsetRange.Max);

        // Caminho principal: NVML moderno (nvmlDeviceSetClockOffsets v1, compatível com RTX 40/50 e Driver 555+/621+)
        if (_nvmlDevice != IntPtr.Zero)
        {
            int rcCore = Nvml.SetClockOffset(_nvmlDevice, Nvml.ClockGraphics, clampedCore);
            int rcMem = Nvml.SetClockOffset(_nvmlDevice, Nvml.ClockMem, clampedMem);

            if (rcCore == 0 && rcMem == 0)
            {
                CoreOffsetMhz = clampedCore;
                MemoryOffsetMhz = clampedMem;
                return true;
            }

            var errs = new List<string>();
            if (rcCore != 0) errs.Add($"Core: {Nvml.Explain(rcCore)}");
            else CoreOffsetMhz = clampedCore;

            if (rcMem != 0) errs.Add($"VRAM: {Nvml.Explain(rcMem)}");
            else MemoryOffsetMhz = clampedMem;

            LastError = string.Join(" · ", errs);

            // Se ambos falharam com "não suportado" (3), tenta fallback legado NvAPIWrapper
            if (rcCore != 3 || rcMem != 3)
                return rcCore == 0 && rcMem == 0;
        }

        // Fallback legado para placas/drivers antigos (pré-RTX 30 / NVML < 530)
        try
        {
            var gpus = PhysicalGPU.GetPhysicalGPUs();
            var gpu = gpus.FirstOrDefault();
            if (gpu == null) return false;

            var coreClock = new PerformanceStates20ClockEntryV1(
                PublicClockDomain.Graphics,
                new PerformanceStates20ParameterDelta(clampedCore * 1000)
            );

            var memClock = new PerformanceStates20ClockEntryV1(
                PublicClockDomain.Memory,
                new PerformanceStates20ParameterDelta(clampedMem * 1000)
            );

            var performanceStates = new[]
            {
                new PerformanceState20(
                    PerformanceStateId.P0_3DPerformance,
                    new[] { coreClock, memClock },
                    Array.Empty<PerformanceStates20BaseVoltageEntryV1>())
            };

            var overclock = new PerformanceStates20InfoV1(performanceStates, 2, 0);
            GPUApi.SetPerformanceStates20(gpu.Handle, overclock);
            CoreOffsetMhz = clampedCore;
            MemoryOffsetMhz = clampedMem;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError ??= $"NvAPI falhou: {ex.Message}";
            return false;
        }
    }

    public bool SetPowerAndTempLimits(int powerPercent, int tempLimitC)
    {
        LastError = null;
        PowerLimitPercent = Math.Clamp(powerPercent, PowerMinPercent, PowerMaxPercent);
        TempLimitC = Math.Clamp(tempLimitC, 65, 92);

        if (_nvmlDevice == IntPtr.Zero)
        {
            LastError = "NVML indisponível para ajustar energia/temperatura.";
            return false;
        }

        bool powerOk = false;
        var errs = new List<string>();

        try
        {
            var constraints = Nvml.PowerConstraintsMw(_nvmlDevice);
            uint defMw = Nvml.PowerDefaultMw(_nvmlDevice) ?? 150000;

            if (constraints.HasValue)
            {
                uint targetMw = ComputeClampedPowerMw(PowerLimitPercent, defMw, constraints.Value.Min, constraints.Value.Max);
                int rcPower = Nvml.SetPowerLimitMw(_nvmlDevice, targetMw);
                powerOk = rcPower == 0;
                if (!powerOk)
                    errs.Add($"Energia: {Nvml.Explain(rcPower)}");
            }
            else
            {
                errs.Add("Energia: limites não informados pela VBIOS");
            }

            int rcTemp = Nvml.SetTemperatureThreshold(_nvmlDevice, TempLimitC, Nvml.TempThresholdAcoustic);
            if (rcTemp != 0)
            {
                // Algumas VBIOS bloqueiam alteração do limite térmico acústico; informa sem mascarar o resultado de energia
                errs.Add($"Temp: {Nvml.Explain(rcTemp)}");
            }
        }
        catch (Exception ex)
        {
            errs.Add(ex.Message);
        }

        if (errs.Count > 0)
            LastError = string.Join(" · ", errs);

        return powerOk;
    }

    /// <summary>
    /// Aplica teto de clock para undervolt estável preservando economia em idle (min = 210 MHz, max = targetMhz).
    /// Combine com Core Offset positivo em SetClocks para deslocar a curva V/F para cima.
    /// </summary>
    public bool SetVfpLock(int targetMhz, int targetMv)
    {
        LastError = null;
        if (_nvmlDevice == IntPtr.Zero)
        {
            LastError = "NVML indisponível.";
            return false;
        }
        try
        {
            uint maxClock = (uint)Math.Clamp(targetMhz, 500, 3500);
            int rc = Nvml.LockGpuClocks(_nvmlDevice, MinIdleClockMhz, maxClock);
            if (rc != 0)
            {
                LastError = $"Trava de clock: {Nvml.Explain(rc)}";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public bool ResetVfpLock()
    {
        LastError = null;
        if (_nvmlDevice == IntPtr.Zero) return false;
        try
        {
            int rc = Nvml.ResetGpuClocks(_nvmlDevice);
            if (rc != 0)
            {
                LastError = $"Destravar clock: {Nvml.Explain(rc)}";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Captura e persiste a curva V/F stock de referência após zerar qualquer offset/trava ativa (anti-empilhamento).
    /// </summary>
    public VfReferenceCurveData? CaptureReferenceCurve(int currentTempC = 0)
    {
        LastError = null;
        if (!_vfCurve.IsAvailable)
        {
            LastError = _vfCurve.LastError ?? "NVAPI V/F indisponível nesta GPU.";
            return null;
        }

        // 1. Limpeza prévia anti-empilhamento
        _vfCurve.ResetCurve();
        if (_nvmlDevice != IntPtr.Zero)
        {
            Nvml.SetClockOffset(_nvmlDevice, Nvml.ClockGraphics, 0);
            Nvml.ResetGpuClocks(_nvmlDevice);
        }

        // 2. Leitura da curva stock
        var points = _vfCurve.ReadCurrentCurve();
        if (points == null || points.Count == 0)
        {
            LastError = _vfCurve.LastError ?? "Não foi possível ler os pontos da curva V/F.";
            return null;
        }

        var data = new VfReferenceCurveData
        {
            GpuName = Name,
            PciBusId = _vfCurve.PciBusId,
            CapturedTempC = currentTempC,
            CapturedAtUtc = DateTime.UtcNow,
            Points = points
        };

        try { NvApiVfCurve.SaveReferenceCurve(data); } catch { }
        _referenceCurve = data;
        return data;
    }

    /// <summary>
    /// Aplica undervolt de precisão (Tensão Alvo mV + Clock Alvo MHz) via curva V/F NVAPI,
    /// com fallback automático e transparente para NVML_VFP_LOCK_FALLBACK em caso de falha.
    /// </summary>
    public VfApplyResult ApplyTargetUndervolt(int targetMv, int targetMhz, int currentTempC = 0, bool forceFallbackForTest = false)
    {
        LastError = null;

        // 1. Isolamento de estado: zera ClockGraphics na NVML e remove trava anterior para não empilhar offsets
        if (_nvmlDevice != IntPtr.Zero)
        {
            Nvml.SetClockOffset(_nvmlDevice, Nvml.ClockGraphics, 0);
            Nvml.ResetGpuClocks(_nvmlDevice);
        }

        // 2. Caminho Principal: Curva V/F via NVAPI
        if (!forceFallbackForTest && _vfCurve.IsAvailable)
        {
            try
            {
                var refData = _referenceCurve ?? NvApiVfCurve.LoadReferenceCurve(Name, _vfCurve.PciBusId) ?? CaptureReferenceCurve(currentTempC);
                if (refData != null && refData.Points.Count > 0)
                {
                    var plan = VfCurvePlanner.ComputePlan(targetMv, targetMhz, refData.Points);
                    if (_vfCurve.WriteOffsets(plan.DeltasMhzByIndex))
                    {
                        // Readback obrigatório para confirmar o degrau real arredondado pela GPU (~15 MHz)
                        var actualPoints = _vfCurve.ReadCurrentCurve();
                        var actualPivot = actualPoints?.FirstOrDefault(p => p.Index == plan.PivotIndex);

                        int actualMv = actualPivot?.VoltageMv ?? plan.PivotVoltageMv;
                        int actualMhz = actualPivot?.StockFreqMhz ?? (plan.PivotStockMhz + plan.DeltaPivotMhz);

                        ActiveVfBackend = BackendNvApiVfCurve;
                        return new VfApplyResult(true, BackendNvApiVfCurve, actualMv, actualMhz, null);
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = $"NVAPI V/F falhou: {ex.Message}";
            }
        }

        // 3. Caminho de Fallback Automático: NVML_VFP_LOCK_FALLBACK
        string fallbackReason = forceFallbackForTest
            ? "Fallback simulado em modo de teste."
            : (_vfCurve.LastError ?? LastError ?? "NVAPI V/F indisponível; alternado para NVML.");

        ActiveVfBackend = BackendNvmlFallback;

        if (_nvmlDevice == IntPtr.Zero)
        {
            return new VfApplyResult(false, BackendNvmlFallback, targetMv, targetMhz, fallbackReason);
        }

        bool lockOk = SetVfpLock(targetMhz, targetMv);
        return new VfApplyResult(
            Success: lockOk,
            BackendUsed: BackendNvmlFallback,
            ActualMv: targetMv,
            ActualMhz: targetMhz,
            WarningMessage: lockOk
                ? $"Fallback NVML ativo ({fallbackReason})"
                : $"Falha no fallback NVML: {LastError ?? fallbackReason}"
        );
    }

    public bool ResetAll() => ResetToDefaults();

    public bool ResetToDefaults()
    {
        LastError = null;
        if (_vfCurve.IsAvailable)
            _vfCurve.ResetCurve();

        bool ok = SetClocks(0, 0);
        ResetVfpLock();

        if (_nvmlDevice != IntPtr.Zero)
        {
            uint def = Nvml.PowerDefaultMw(_nvmlDevice) ?? 0;
            if (def > 0)
            {
                int rc = Nvml.SetPowerLimitMw(_nvmlDevice, def);
                if (rc == 0) PowerLimitPercent = 100;
                else ok = false;
            }

            if (DefaultTempLimitC >= 65 && DefaultTempLimitC <= 95)
            {
                Nvml.SetTemperatureThreshold(_nvmlDevice, DefaultTempLimitC, Nvml.TempThresholdAcoustic);
                TempLimitC = DefaultTempLimitC;
            }
        }
        return ok;
    }
}
