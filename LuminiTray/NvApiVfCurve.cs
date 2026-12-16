using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LuminiTray;

/// <summary>Curva V/F de referência (stock) persistida localmente por GPU.</summary>
public sealed class VfReferenceCurveData
{
    public string GpuName { get; set; } = "";
    public uint PciBusId { get; set; }
    public int CapturedTempC { get; set; }
    public DateTime CapturedAtUtc { get; set; }
    public List<VfReferencePoint> Points { get; set; } = new();
}

/// <summary>
/// Acesso direto à nvapi64.dll via nvapi_QueryInterface para leitura e escrita da Curva V/F
/// (ClockBoostMask, VFPCurve e ClockBoostTable) em GPUs NVIDIA Pascal / Turing / Ampere / Ada / Blackwell.
/// Tamanhos validados na RTX 4060 (Driver 621.40): Mask=6188B (v1), VFP=7208B (v1/v2), Table=9248B (v1/v2).
/// </summary>
public sealed class NvApiVfCurve
{
    private const string NvApiDll = "nvapi64.dll";
    public const int MaxEntries = 255;

    // IDs internos resolvidos via nvapi_QueryInterface
    private const uint ID_Initialize = 0x0150E828;
    private const uint ID_EnumPhysicalGPUs = 0xE5AC921F;
    private const uint ID_GPU_GetBusId = 0x1BE0B8E5;
    private const uint ID_GPU_GetClockBoostMask = 0x507B4B59;
    private const uint ID_GPU_GetVFPCurve = 0x21537AD4;
    private const uint ID_GPU_GetClockBoostTable = 0x23F1B133;
    private const uint ID_GPU_SetClockBoostTable = 0x0733E009;

    // =========================================================================
    // Structs NVAPI com tamanhos exatos (Pack = 8)
    // =========================================================================

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ClockBoostMaskEntry
    {
        public uint DomainId;
        public uint Enabled;
        public uint Unknown2;
        public uint Unknown3;
        public uint Unknown4;
        public uint Unknown5;
    } // 24 bytes

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ClockBoostMaskV1
    {
        public uint Version;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Mask;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxEntries)] public ClockBoostMaskEntry[] Entries;

        public static uint MakeVersion() => (uint)Marshal.SizeOf<ClockBoostMaskV1>() | (1u << 16);
    } // 4 + 32 + 32 + 255*24 = 6188 bytes

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct VfpCurveEntry
    {
        public uint Unknown0;
        public uint FreqKHz;
        public uint VoltUV;
        public uint Unknown3;
        public uint Unknown4;
        public uint Unknown5;
        public uint Unknown6;
    } // 28 bytes

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct VfpCurveV1
    {
        public uint Version;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Mask;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxEntries)] public VfpCurveEntry[] Entries;

        public static uint MakeVersion() => (uint)Marshal.SizeOf<VfpCurveV1>() | (1u << 16);
    } // 4 + 32 + 32 + 255*28 = 7208 bytes

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ClockBoostTableEntry
    {
        public uint Unknown0;
        public uint Unknown1;
        public uint Unknown2;
        public uint Unknown3;
        public uint Unknown4;
        public int FreqDeltaKHz;
        public uint Unknown6;
        public uint Unknown7;
        public uint Unknown8;
    } // 36 bytes

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ClockBoostTableV1
    {
        public uint Version;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Mask;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Reserved;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxEntries)] public ClockBoostTableEntry[] Entries;

        public static uint MakeVersion() => (uint)Marshal.SizeOf<ClockBoostTableV1>() | (1u << 16);
    } // 4 + 32 + 32 + 255*36 = 9248 bytes

    // =========================================================================
    // Delegates P/Invoke
    // =========================================================================

    [DllImport(NvApiDll, EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitDel();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EnumPhysicalGpusDel([Out] IntPtr[] handles, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetBusIdDel(IntPtr handle, out uint busId);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetClockBoostMaskDel(IntPtr handle, ref ClockBoostMaskV1 mask);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetVfpCurveDel(IntPtr handle, ref VfpCurveV1 curve);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetClockBoostTableDel(IntPtr handle, ref ClockBoostTableV1 table);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetClockBoostTableDel(IntPtr handle, ref ClockBoostTableV1 table);

    private InitDel? _init;
    private EnumPhysicalGpusDel? _enumGpus;
    private GetBusIdDel? _getBusId;
    private GetClockBoostMaskDel? _getMask;
    private GetVfpCurveDel? _getVfp;
    private GetClockBoostTableDel? _getTable;
    private SetClockBoostTableDel? _setTable;

    private IntPtr _gpuHandle = IntPtr.Zero;
    private uint[]? _cachedMask;

    public bool IsAvailable { get; private set; }
    public uint PciBusId { get; private set; }
    public string? LastError { get; private set; }

    public static string ReferenceFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LuminiTray",
        "vf_reference.json");

    public NvApiVfCurve(uint? preferredPciBusId = null)
    {
        TryInitialize(preferredPciBusId);
    }

    private void TryInitialize(uint? preferredPciBusId)
    {
        try
        {
            _init = Resolve<InitDel>(ID_Initialize);
            _enumGpus = Resolve<EnumPhysicalGpusDel>(ID_EnumPhysicalGPUs);
            _getBusId = Resolve<GetBusIdDel>(ID_GPU_GetBusId);
            _getMask = Resolve<GetClockBoostMaskDel>(ID_GPU_GetClockBoostMask);
            _getVfp = Resolve<GetVfpCurveDel>(ID_GPU_GetVFPCurve);
            _getTable = Resolve<GetClockBoostTableDel>(ID_GPU_GetClockBoostTable);
            _setTable = Resolve<SetClockBoostTableDel>(ID_GPU_SetClockBoostTable);

            if (_init == null || _enumGpus == null || _getBusId == null ||
                _getMask == null || _getVfp == null || _getTable == null || _setTable == null)
            {
                LastError = "Endpoints NVAPI V/F indisponíveis na nvapi64.dll.";
                return;
            }

            int rcInit = _init();
            if (rcInit != 0)
            {
                LastError = $"NvAPI_Initialize falhou (código {rcInit}).";
                return;
            }

            var handles = new IntPtr[64];
            int rcEnum = _enumGpus(handles, out uint count);
            if (rcEnum != 0 || count == 0)
            {
                LastError = $"NvAPI_EnumPhysicalGPUs falhou (código {rcEnum}, count={count}).";
                return;
            }

            // Pareia pelo PciBusId da NVML quando informado (sistemas com iGPU + dGPU)
            IntPtr selected = handles[0];
            uint selectedBus = 0;
            _getBusId(selected, out selectedBus);

            if (preferredPciBusId.HasValue)
            {
                for (int i = 0; i < count; i++)
                {
                    if (_getBusId(handles[i], out uint bus) == 0 && bus == preferredPciBusId.Value)
                    {
                        selected = handles[i];
                        selectedBus = bus;
                        break;
                    }
                }
            }

            _gpuHandle = selected;
            PciBusId = selectedBus;
            IsAvailable = _gpuHandle != IntPtr.Zero;
        }
        catch (Exception ex)
        {
            LastError = $"NVAPI indisponível: {ex.Message}";
            IsAvailable = false;
        }
    }

    private static T? Resolve<T>(uint id) where T : Delegate
    {
        IntPtr ptr = QueryInterface(id);
        return ptr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(ptr) : null;
    }

    public bool TryGetMask(out uint[] mask)
    {
        mask = new uint[8];
        if (!IsAvailable || _getMask == null) return false;

        var s = new ClockBoostMaskV1
        {
            Version = ClockBoostMaskV1.MakeVersion(),
            Mask = new uint[8],
            Reserved = new uint[8],
            Entries = new ClockBoostMaskEntry[MaxEntries]
        };

        int rc = _getMask(_gpuHandle, ref s);
        if (rc != 0)
        {
            LastError = $"GetClockBoostMask falhou (código {rc}).";
            return false;
        }

        _cachedMask = (uint[])s.Mask.Clone();
        mask = _cachedMask;
        return true;
    }

    /// <summary>Lê a curva V/F atual (freqMHz, voltMv) para todos os pontos gráficos válidos.</summary>
    public List<VfReferencePoint>? ReadCurrentCurve()
    {
        if (!IsAvailable || _getVfp == null) return null;
        if (_cachedMask == null && !TryGetMask(out _)) return null;

        var curve = new VfpCurveV1
        {
            Version = VfpCurveV1.MakeVersion(),
            Mask = (uint[])_cachedMask!.Clone(),
            Reserved = new uint[8],
            Entries = new VfpCurveEntry[MaxEntries]
        };

        int rc = _getVfp(_gpuHandle, ref curve);
        if (rc != 0)
        {
            LastError = $"GetVFPCurve falhou (código {rc}).";
            return null;
        }

        var points = new List<VfReferencePoint>();
        for (int i = 0; i < MaxEntries; i++)
        {
            var e = curve.Entries[i];
            if (e.FreqKHz == 0 || e.VoltUV == 0) continue;

            int freqMhz = (int)Math.Round(e.FreqKHz / 1000.0);
            int voltMv = (int)Math.Round(e.VoltUV / 1000.0);
            // Filtra apenas pontos reais do domínio gráfico (exclui ruído/memória fora da faixa de tensão)
            if (voltMv >= 400 && voltMv <= 1400 && freqMhz >= 150 && freqMhz <= 4000)
            {
                points.Add(new VfReferencePoint(i, voltMv, freqMhz));
            }
        }

        return points;
    }

    /// <summary>Grava o dicionário de deltas em MHz na tabela ClockBoostTable.</summary>
    public bool WriteOffsets(IReadOnlyDictionary<int, int> deltasMhzByIndex)
    {
        if (!IsAvailable || _getTable == null || _setTable == null) return false;
        if (_cachedMask == null && !TryGetMask(out _)) return false;

        var table = new ClockBoostTableV1
        {
            Version = ClockBoostTableV1.MakeVersion(),
            Mask = (uint[])_cachedMask!.Clone(),
            Reserved = new uint[8],
            Entries = new ClockBoostTableEntry[MaxEntries]
        };

        int rcGet = _getTable(_gpuHandle, ref table);
        if (rcGet != 0)
        {
            LastError = $"GetClockBoostTable falhou (código {rcGet}).";
            return false;
        }

        foreach (var kv in deltasMhzByIndex)
        {
            if (kv.Key >= 0 && kv.Key < MaxEntries)
            {
                table.Entries[kv.Key].FreqDeltaKHz = kv.Value * 1000;
            }
        }

        int rcSet = _setTable(_gpuHandle, ref table);
        if (rcSet != 0)
        {
            LastError = $"SetClockBoostTable falhou (código {rcSet}).";
            return false;
        }

        LastError = null;
        return true;
    }

    /// <summary>Zera todos os deltas da tabela de boost na NVAPI.</summary>
    public bool ResetCurve()
    {
        if (!IsAvailable || _getTable == null || _setTable == null) return false;
        if (_cachedMask == null && !TryGetMask(out _)) return false;

        var table = new ClockBoostTableV1
        {
            Version = ClockBoostTableV1.MakeVersion(),
            Mask = (uint[])_cachedMask!.Clone(),
            Reserved = new uint[8],
            Entries = new ClockBoostTableEntry[MaxEntries]
        };

        int rcGet = _getTable(_gpuHandle, ref table);
        if (rcGet != 0)
        {
            LastError = $"GetClockBoostTable falhou ao resetar (código {rcGet}).";
            return false;
        }

        for (int i = 0; i < MaxEntries; i++)
            table.Entries[i].FreqDeltaKHz = 0;

        int rcSet = _setTable(_gpuHandle, ref table);
        if (rcSet != 0)
        {
            LastError = $"SetClockBoostTable falhou ao resetar (código {rcSet}).";
            return false;
        }

        LastError = null;
        return true;
    }

    public static VfReferenceCurveData? LoadReferenceCurve(string gpuName, uint pciBusId)
    {
        try
        {
            if (!File.Exists(ReferenceFilePath)) return null;
            string json = File.ReadAllText(ReferenceFilePath);
            var data = JsonSerializer.Deserialize<VfReferenceCurveData>(json);
            if (data == null || data.Points.Count == 0) return null;
            if (!string.Equals(data.GpuName, gpuName, StringComparison.OrdinalIgnoreCase) || data.PciBusId != pciBusId)
                return null;
            return data;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveReferenceCurve(VfReferenceCurveData data)
    {
        string? dir = Path.GetDirectoryName(ReferenceFilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ReferenceFilePath, json);
    }
}
