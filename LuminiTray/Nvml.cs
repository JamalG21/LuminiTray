using System.Runtime.InteropServices;
using System.Text;

namespace LuminiTray;

/// <summary>P/Invoke mínimo da NVML (nvml.dll, instalada junto com o driver NVIDIA).</summary>
public static class Nvml
{
    private const string Dll = "nvml.dll";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct PciInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string BusIdLegacy;
        public uint Domain, Bus, Device;
        public uint PciDeviceId;    // (device << 16) | vendor
        public uint PciSubSystemId; // (subsys << 16) | subvendor
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string BusId;
    }

    public struct Memory { public ulong Total, Free, Used; } // mesmo layout de nvmlBAR1Memory_t
    public struct Utilization { public uint Gpu, Memory; }

    [StructLayout(LayoutKind.Explicit, Size = 8)]
    public struct NvmlValue
    {
        [FieldOffset(0)] public double DoubleVal;
        [FieldOffset(0)] public uint UintVal;
        [FieldOffset(0)] public ulong UlongVal;
        [FieldOffset(0)] public long LongVal;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlSample
    {
        public ulong TimeStamp;
        public NvmlValue SampleValue;
    }

    public const int ClockGraphics = 0, ClockSm = 1, ClockMem = 2, ClockVideo = 3;
    public const int PState0 = 0;
    public const int TempThresholdAcoustic = 3;
    private const int SamplingTotalPower = 0;

    /// <summary>
    /// Struct nvmlClockOffset_v1_t (NVML 555+ / Ada Lovelace / Blackwell).
    /// Tamanho: 24 bytes; Version = 24 | (1 &lt;&lt; 24) = 0x01000018.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ClockOffsetV1
    {
        public uint Version;
        public int Type;
        public int Pstate;
        public int ClockOffsetMhz;
        public int MinClockOffsetMhz;
        public int MaxClockOffsetMhz;

        public const uint Version1 = 24u | (1u << 24);
    }

    [DllImport(Dll, EntryPoint = "nvmlInit_v2")] private static extern int nvmlInit();
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetCount_v2")] private static extern int nvmlDeviceGetCount(out uint count);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] private static extern int nvmlDeviceGetHandleByIndex(uint index, out IntPtr device);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetPciInfo_v3")] private static extern int nvmlDeviceGetPciInfo(IntPtr device, out PciInfo pci);
    [DllImport(Dll, CharSet = CharSet.Ansi)] private static extern int nvmlDeviceGetVbiosVersion(IntPtr device, StringBuilder version, uint length);
    [DllImport(Dll, CharSet = CharSet.Ansi)] private static extern int nvmlSystemGetDriverVersion(StringBuilder version, uint length);
    [DllImport(Dll, EntryPoint = "nvmlSystemGetCudaDriverVersion_v2")] private static extern int nvmlSystemGetCudaDriverVersion(out int version);
    [DllImport(Dll)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out Memory memory);
    [DllImport(Dll)] private static extern int nvmlDeviceGetBAR1MemoryInfo(IntPtr device, out Memory bar1);
    [DllImport(Dll)] private static extern int nvmlDeviceGetMemoryBusWidth(IntPtr device, out uint width);
    [DllImport(Dll)] private static extern int nvmlDeviceGetNumGpuCores(IntPtr device, out uint cores);
    [DllImport(Dll)] private static extern int nvmlDeviceGetCudaComputeCapability(IntPtr device, out int major, out int minor);
    [DllImport(Dll)] private static extern int nvmlDeviceGetMaxPcieLinkGeneration(IntPtr device, out uint gen);
    [DllImport(Dll)] private static extern int nvmlDeviceGetMaxPcieLinkWidth(IntPtr device, out uint width);
    [DllImport(Dll)] private static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr device, out uint gen);
    [DllImport(Dll)] private static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr device, out uint width);
    [DllImport(Dll)] private static extern int nvmlDeviceGetMaxClockInfo(IntPtr device, int type, out uint mhz);
    [DllImport(Dll)] private static extern int nvmlDeviceGetClockInfo(IntPtr device, int type, out uint mhz);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint mw);
    [DllImport(Dll)] private static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint mw);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minMw, out uint maxMw);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint mw);
    [DllImport(Dll)] private static extern int nvmlDeviceGetSamples(IntPtr device, int type, ulong lastSeenTimeStamp, out int sampleValType, ref uint sampleCount, [Out] NvmlSample[]? samples);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPerformanceState(IntPtr device, out int pstate);
    [DllImport(Dll)] private static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);
    [DllImport(Dll)] private static extern int nvmlDeviceGetEncoderUtilization(IntPtr device, out uint util, out uint periodUs);
    [DllImport(Dll)] private static extern int nvmlDeviceGetDecoderUtilization(IntPtr device, out uint util, out uint periodUs);
    [DllImport(Dll)] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization util);
    [DllImport(Dll)] private static extern int nvmlDeviceSetPowerManagementLimit(IntPtr device, uint mw);
    [DllImport(Dll)] private static extern int nvmlDeviceSetGpuLockedClocks(IntPtr device, uint minMhz, uint maxMhz);
    [DllImport(Dll)] private static extern int nvmlDeviceResetGpuLockedClocks(IntPtr device);
    [DllImport(Dll)] private static extern int nvmlDeviceGetClockOffsets(IntPtr device, ref ClockOffsetV1 info);
    [DllImport(Dll)] private static extern int nvmlDeviceSetClockOffsets(IntPtr device, ref ClockOffsetV1 info);
    [DllImport(Dll)] private static extern int nvmlDeviceGetGpcClkVfOffset(IntPtr device, out int offsetMhz);
    [DllImport(Dll)] private static extern int nvmlDeviceSetGpcClkVfOffset(IntPtr device, int offsetMhz);
    [DllImport(Dll)] private static extern int nvmlDeviceGetMemClkVfOffset(IntPtr device, out int offsetMhz);
    [DllImport(Dll)] private static extern int nvmlDeviceSetMemClkVfOffset(IntPtr device, int offsetMhz);
    [DllImport(Dll)] private static extern int nvmlDeviceGetTemperatureThreshold(IntPtr device, int thresholdType, out uint tempC);
    [DllImport(Dll)] private static extern int nvmlDeviceSetTemperatureThreshold(IntPtr device, int thresholdType, ref int tempC);

    private static bool? _ok;

    /// <summary>Inicializa uma única vez; false se não houver driver NVIDIA.</summary>
    public static bool Available
    {
        get
        {
            _ok ??= Call(() => nvmlInit());
            return _ok.Value;
        }
    }

    /// <summary>Executa uma chamada NVML tolerando DLL/função ausentes (drivers antigos).</summary>
    private static bool Call(Func<int> f)
    {
        try { return f() == 0; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    // ---- Escrita (LUMINI OC): exige administrador e só vale até reiniciar o PC ----

    /// <summary>Traduz o código de retorno da NVML; null = sucesso.</summary>
    public static string? Explain(int code) => code switch
    {
        0 => null,
        3 => "o driver não permite este ajuste nesta placa",
        4 => "sem permissão (abra o Lumini Tray como administrador)",
        2 => "valor fora da faixa aceita",
        _ => $"erro NVML {code}"
    };

    public static int SetPowerLimitMw(IntPtr h, uint mw) => Raw(() => nvmlDeviceSetPowerManagementLimit(h, mw));
    public static int LockGpuClocks(IntPtr h, uint min, uint max) => Raw(() => nvmlDeviceSetGpuLockedClocks(h, min, max));
    public static int ResetGpuClocks(IntPtr h) => Raw(() => nvmlDeviceResetGpuLockedClocks(h));

    public static (int OffsetMhz, int MinMhz, int MaxMhz)? GetClockOffset(IntPtr h, int clockType, int pstate = PState0)
    {
        var info = new ClockOffsetV1
        {
            Version = ClockOffsetV1.Version1,
            Type = clockType,
            Pstate = pstate
        };
        if (Call(() => nvmlDeviceGetClockOffsets(h, ref info)))
            return (info.ClockOffsetMhz, info.MinClockOffsetMhz, info.MaxClockOffsetMhz);

        if (clockType == ClockGraphics)
        {
            int v = 0;
            if (Call(() => nvmlDeviceGetGpcClkVfOffset(h, out v)))
                return (v, -500, 1000);
        }
        else if (clockType == ClockMem)
        {
            int v = 0;
            if (Call(() => nvmlDeviceGetMemClkVfOffset(h, out v)))
                return (v, -1000, 2000);
        }
        return null;
    }

    public static int SetClockOffset(IntPtr h, int clockType, int offsetMhz, int pstate = PState0)
    {
        var info = new ClockOffsetV1
        {
            Version = ClockOffsetV1.Version1,
            Type = clockType,
            Pstate = pstate,
            ClockOffsetMhz = offsetMhz
        };
        int rc = Raw(() => nvmlDeviceSetClockOffsets(h, ref info));
        if (rc == 0) return 0;

        // Fallback para drivers 530-550 ou GPUs que só aceitam VfOffset legado
        if (rc == 3)
        {
            if (clockType == ClockGraphics)
                return Raw(() => nvmlDeviceSetGpcClkVfOffset(h, offsetMhz));
            if (clockType == ClockMem)
                return Raw(() => nvmlDeviceSetMemClkVfOffset(h, offsetMhz));
        }
        return rc;
    }

    public static uint? GetTemperatureThreshold(IntPtr h, int thresholdType = TempThresholdAcoustic)
    {
        uint v = 0;
        return Call(() => nvmlDeviceGetTemperatureThreshold(h, thresholdType, out v)) ? v : null;
    }

    public static int SetTemperatureThreshold(IntPtr h, int tempC, int thresholdType = TempThresholdAcoustic)
    {
        int t = tempC;
        return Raw(() => nvmlDeviceSetTemperatureThreshold(h, thresholdType, ref t));
    }

    private static int Raw(Func<int> f)
    {
        try { return f(); }
        catch (DllNotFoundException) { return 999; }
        catch (EntryPointNotFoundException) { return 3; }
    }

    public static List<(IntPtr Handle, PciInfo Pci)> Devices()
    {
        var list = new List<(IntPtr, PciInfo)>();
        uint n = 0;
        if (!Available || !Call(() => nvmlDeviceGetCount(out n))) return list;
        for (uint i = 0; i < n; i++)
        {
            IntPtr h = IntPtr.Zero;
            PciInfo pci = default;
            if (Call(() => nvmlDeviceGetHandleByIndex(i, out h)) && Call(() => nvmlDeviceGetPciInfo(h, out pci)))
                list.Add((h, pci));
        }
        return list;
    }

    public static string? DriverVersion()
    {
        var sb = new StringBuilder(96);
        return Call(() => nvmlSystemGetDriverVersion(sb, (uint)sb.Capacity)) ? sb.ToString() : null;
    }

    public static string? CudaVersion()
    {
        int v = 0;
        return Call(() => nvmlSystemGetCudaDriverVersion(out v)) ? $"{v / 1000}.{v % 1000 / 10}" : null;
    }

    public static string? Vbios(IntPtr h)
    {
        var sb = new StringBuilder(64);
        return Call(() => nvmlDeviceGetVbiosVersion(h, sb, (uint)sb.Capacity)) ? sb.ToString() : null;
    }

    public static Memory? MemoryInfo(IntPtr h) { Memory m = default; return Call(() => nvmlDeviceGetMemoryInfo(h, out m)) ? m : null; }
    public static Memory? Bar1(IntPtr h) { Memory m = default; return Call(() => nvmlDeviceGetBAR1MemoryInfo(h, out m)) ? m : null; }
    public static uint? BusWidth(IntPtr h) => U(h, nvmlDeviceGetMemoryBusWidth);
    public static uint? Cores(IntPtr h) => U(h, nvmlDeviceGetNumGpuCores);
    public static uint? MaxPcieGen(IntPtr h) => U(h, nvmlDeviceGetMaxPcieLinkGeneration);
    public static uint? MaxPcieWidth(IntPtr h) => U(h, nvmlDeviceGetMaxPcieLinkWidth);
    public static uint? CurPcieGen(IntPtr h) => U(h, nvmlDeviceGetCurrPcieLinkGeneration);
    public static uint? CurPcieWidth(IntPtr h) => U(h, nvmlDeviceGetCurrPcieLinkWidth);
    public static uint? PowerDefaultMw(IntPtr h) => U(h, nvmlDeviceGetPowerManagementDefaultLimit);
    public static uint? PowerLimitMw(IntPtr h) => U(h, nvmlDeviceGetEnforcedPowerLimit);
    public static uint? PowerUsageMw(IntPtr h) => U(h, nvmlDeviceGetPowerUsage);

    /// <summary>
    /// Fallback para placas/drivers onde nvmlDeviceGetPowerUsage retorna N/A (ex.: RTX 4060 / Driver 621.40):
    /// lê a amostra mais recente de energia via nvmlDeviceGetSamples (NVML_TOTAL_POWER_SAMPLES).
    /// </summary>
    public static uint? PowerSampleMw(IntPtr h)
    {
        try
        {
            uint count = 0;
            int valType = 0;
            if (!Call(() => nvmlDeviceGetSamples(h, SamplingTotalPower, 0, out valType, ref count, null)) || count == 0)
                return null;

            uint allocCount = Math.Min(count, 256u);
            var samples = new NvmlSample[allocCount];
            if (!Call(() => nvmlDeviceGetSamples(h, SamplingTotalPower, 0, out valType, ref allocCount, samples)) || allocCount == 0)
                return null;

            ulong bestTs = 0;
            uint bestMw = 0;
            int n = (int)Math.Min(allocCount, (uint)samples.Length);
            for (int i = 0; i < n; i++)
            {
                var s = samples[i];
                uint mw = valType switch
                {
                    0 => s.SampleValue.DoubleVal > 0 && !double.IsNaN(s.SampleValue.DoubleVal)
                        ? (uint)Math.Min(uint.MaxValue, Math.Round(s.SampleValue.DoubleVal))
                        : 0u,
                    1 => s.SampleValue.UintVal,
                    2 or 3 => (uint)Math.Min(uint.MaxValue, s.SampleValue.UlongVal),
                    4 => s.SampleValue.LongVal > 0 ? (uint)Math.Min(uint.MaxValue, s.SampleValue.LongVal) : 0u,
                    _ => 0u
                };
                if (mw > 0 && s.TimeStamp >= bestTs)
                {
                    bestTs = s.TimeStamp;
                    bestMw = mw;
                }
            }
            return bestMw > 0 ? bestMw : null;
        }
        catch
        {
            return null;
        }
    }

    public static uint? MaxClock(IntPtr h, int type) { uint v = 0; return Call(() => nvmlDeviceGetMaxClockInfo(h, type, out v)) ? v : null; }
    public static uint? Clock(IntPtr h, int type) { uint v = 0; return Call(() => nvmlDeviceGetClockInfo(h, type, out v)) ? v : null; }

    public static (uint Min, uint Max)? PowerConstraintsMw(IntPtr h)
    {
        uint a = 0, b = 0;
        return Call(() => nvmlDeviceGetPowerManagementLimitConstraints(h, out a, out b)) ? (a, b) : null;
    }

    public static string? ComputeCapability(IntPtr h)
    {
        int a = 0, b = 0;
        return Call(() => nvmlDeviceGetCudaComputeCapability(h, out a, out b)) ? $"{a}.{b}" : null;
    }

    public static int? PState(IntPtr h) { int v = 0; return Call(() => nvmlDeviceGetPerformanceState(h, out v)) ? v : null; }
    public static ulong? ThrottleReasons(IntPtr h) { ulong v = 0; return Call(() => nvmlDeviceGetCurrentClocksThrottleReasons(h, out v)) ? v : null; }
    public static uint? EncoderUtil(IntPtr h) { uint v = 0; return Call(() => nvmlDeviceGetEncoderUtilization(h, out v, out _)) ? v : null; }
    public static uint? DecoderUtil(IntPtr h) { uint v = 0; return Call(() => nvmlDeviceGetDecoderUtilization(h, out v, out _)) ? v : null; }
    public static Utilization? Util(IntPtr h) { Utilization u = default; return Call(() => nvmlDeviceGetUtilizationRates(h, out u)) ? u : null; }

    private delegate int UFunc(IntPtr h, out uint v);
    private static uint? U(IntPtr h, UFunc f) { uint v = 0; return Call(() => f(h, out v)) ? v : null; }
}
