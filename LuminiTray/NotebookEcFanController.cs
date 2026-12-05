using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LuminiTray;

/// <summary>Perfil pré-configurado de registradores EC (estilo NBFC) por família de notebook.</summary>
public sealed record EcLaptopProfile(
    string Id,
    string DisplayName,
    byte WriteRegister,
    byte ReadRegister,
    byte MinValue,
    byte MaxValue,
    byte BiosRestoreValue);

/// <summary>
/// Camada 3 (Opt-In Experimental) — Controle direto via Embedded Controller (EC) estilo NBFC,
/// utilizando driver PawnIO (LpcACPIEC / LpcIO) quando disponível, com fail-safe para a BIOS.
/// </summary>
public sealed class NotebookEcFanController : IDisposable
{
    public static readonly IReadOnlyList<EcLaptopProfile> BuiltInProfiles = new[]
    {
        new EcLaptopProfile("clevo_vaio", "Clevo / Positivo / VAIO (EC Padrão)", 0x68, 0x68, 0x00, 0xFF, 0x00),
        new EcLaptopProfile("tongfang_avell", "TongFang / Avell (EC)", 0x6A, 0x6A, 0x00, 0x64, 0x00),
        new EcLaptopProfile("acer_nitro", "Acer Nitro / Aspire (EC)", 0x21, 0x13, 0x00, 0x64, 0x00),
        new EcLaptopProfile("asus_nb", "ASUS Notebook (EC)", 0x94, 0x94, 0x00, 0xFF, 0x00),
        new EcLaptopProfile("lenovo_ideapad", "Lenovo IdeaPad (EC)", 0x2F, 0x2F, 0x00, 0x07, 0x00),
        new EcLaptopProfile("msi_modern", "MSI Modern / Katana (EC)", 0x72, 0x71, 0x00, 0x64, 0x00),
        new EcLaptopProfile("hp_victus", "HP Pavilion / Victus (EC)", 0x2E, 0x2E, 0x00, 0x64, 0x00),
        new EcLaptopProfile("custom", "Personalizado (Hex Manual)", 0x68, 0x68, 0x00, 0xFF, 0x00)
    };

    private const uint IOCTL_PIO_LOAD_BINARY = 0x41008004;
    private const uint IOCTL_PIO_EXECUTE_FN = 0x41008008;

    private SafeFileHandle? _pawnHandle;
    private bool _moduleLoaded;
    private bool _hasWritten;
    private byte _lastWrittenVal = 0xFF;

    public bool IsEnabled { get; set; }
    public EcLaptopProfile ActiveProfile { get; private set; } = BuiltInProfiles[0];
    public string LastStatus { get; private set; } = "Desativado (Opt-In seguro)";

    public static EcLaptopProfile GetProfileById(string? id, int customWrite = 0x68, int customRead = 0x68, int customMax = 0xFF, int customReset = 0x00)
    {
        if (string.Equals(id, "custom", StringComparison.OrdinalIgnoreCase))
        {
            return new EcLaptopProfile(
                "custom",
                "Personalizado (Hex Manual)",
                (byte)Math.Clamp(customWrite, 0, 255),
                (byte)Math.Clamp(customRead, 0, 255),
                0x00,
                (byte)Math.Clamp(customMax, 1, 255),
                (byte)Math.Clamp(customReset, 0, 255));
        }
        return BuiltInProfiles.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? BuiltInProfiles[0];
    }

    public static byte MapPwmToRegisterValue(double pwmPercent, byte minVal, byte maxVal)
    {
        double clamped = Math.Clamp(pwmPercent, 0.0, 100.0) / 100.0;
        double scaled = minVal + clamped * (maxVal - minVal);
        return (byte)Math.Clamp(Math.Round(scaled), Math.Min(minVal, maxVal), Math.Max(minVal, maxVal));
    }

    public void Configure(bool enabled, string? profileId, int customWrite = 0x68, int customRead = 0x68, int customMax = 0xFF, int customReset = 0x00)
    {
        if (!enabled && IsEnabled)
            RestoreToBios();

        IsEnabled = enabled;
        ActiveProfile = GetProfileById(profileId, customWrite, customRead, customMax, customReset);
        LastStatus = enabled
            ? $"EC Ativo: {ActiveProfile.DisplayName} (Reg 0x{ActiveProfile.WriteRegister:X2})"
            : "Desativado (Opt-In seguro)";
    }

    public (bool Success, string Message) TestEcRead()
    {
        if (!EnsureEcBackendReady(out string err))
        {
            LastStatus = err;
            return (false, err);
        }

        if (TryReadEcByte(ActiveProfile.ReadRegister, out byte val))
        {
            string msg = $"Leitura OK no registrador 0x{ActiveProfile.ReadRegister:X2}: valor atual = 0x{val:X2} ({val}).";
            LastStatus = msg;
            return (true, msg);
        }

        const string failMsg = "Módulo EC não respondeu neste modelo de notebook (protegido pelo firmware/BIOS).";
        LastStatus = failMsg;
        return (false, failMsg);
    }

    public void ApplyPwm(double pwmPercent)
    {
        if (!IsEnabled) return;
        if (!EnsureEcBackendReady(out string err))
        {
            LastStatus = err;
            return;
        }

        byte targetVal = MapPwmToRegisterValue(pwmPercent, ActiveProfile.MinValue, ActiveProfile.MaxValue);
        if (_hasWritten && targetVal == _lastWrittenVal) return;

        if (TryWriteEcByte(ActiveProfile.WriteRegister, targetVal))
        {
            _hasWritten = true;
            _lastWrittenVal = targetVal;
            LastStatus = $"EC 0x{ActiveProfile.WriteRegister:X2} <- 0x{targetVal:X2} ({pwmPercent:0}%)";
        }
        else
        {
            LastStatus = $"Falha ao escrever no registrador EC 0x{ActiveProfile.WriteRegister:X2}";
        }
    }

    public void RestoreToBios()
    {
        if (!_hasWritten) return;
        try
        {
            if (EnsureEcBackendReady(out _))
                TryWriteEcByte(ActiveProfile.WriteRegister, ActiveProfile.BiosRestoreValue);
        }
        catch { }
        finally
        {
            _hasWritten = false;
            _lastWrittenVal = 0xFF;
            LastStatus = "EC devolvido ao controle automático da BIOS";
        }
    }

    private bool EnsureEcBackendReady(out string error)
    {
        if (_moduleLoaded && _pawnHandle != null && !_pawnHandle.IsInvalid && !_pawnHandle.IsClosed)
        {
            error = "";
            return true;
        }

        if (!SystemProcessHelper.IsProcessElevated())
        {
            error = "Modo Experimental EC exige abrir o Lumini Tray como Administrador.";
            return false;
        }

        try
        {
            string[] paths = { @"\\?\GLOBALROOT\Device\PawnIO", @"\\.\PawnIO" };
            foreach (var p in paths)
            {
                var h = CreateFile(p, 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
                if (!h.IsInvalid)
                {
                    _pawnHandle = h;
                    break;
                }
            }

            if (_pawnHandle == null || _pawnHandle.IsInvalid)
            {
                error = "Driver PawnIO não encontrado ou bloqueado (HVCI/Core Isolation).";
                return false;
            }

            string[] candidateBins =
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "EC", "PawnIO", "LpcACPIEC.bin"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "PawnIO", "LpcACPIEC.bin"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "modules", "LpcACPIEC.bin")
            };

            string? binPath = candidateBins.FirstOrDefault(File.Exists);
            if (binPath == null)
            {
                error = "Módulo LpcACPIEC.bin do PawnIO não instalado; use o Controle Térmico Universal V2.";
                return false;
            }

            byte[] bin = File.ReadAllBytes(binPath);
            if (DeviceIoControl(_pawnHandle, IOCTL_PIO_LOAD_BINARY, bin, (uint)bin.Length, null, 0, out _, IntPtr.Zero))
            {
                _moduleLoaded = true;
                error = "";
                return true;
            }

            error = "Falha ao carregar LpcACPIEC.bin no PawnIO.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Erro ao inicializar EC: {ex.Message}";
            return false;
        }
    }

    private bool TryReadEcByte(byte reg, out byte value)
    {
        value = 0;
        if (_pawnHandle == null || !_moduleLoaded) return false;
        long[] inBuf = { reg };
        long[] outBuf = new long[1];
        if (ExecutePawnFunction("ioctl_ec_read", inBuf, outBuf))
        {
            value = (byte)(outBuf[0] & 0xFF);
            return true;
        }
        return false;
    }

    private bool TryWriteEcByte(byte reg, byte value)
    {
        if (_pawnHandle == null || !_moduleLoaded) return false;
        long[] inBuf = { reg, value };
        return ExecutePawnFunction("ioctl_ec_write", inBuf, Array.Empty<long>());
    }

    private bool ExecutePawnFunction(string fnName, long[] inArgs, long[] outArgs)
    {
        if (_pawnHandle == null || _pawnHandle.IsInvalid || !_moduleLoaded) return false;
        try
        {
            byte[] inBytes = new byte[32 + inArgs.Length * 8];
            byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes(fnName);
            Array.Copy(nameBytes, inBytes, Math.Min(nameBytes.Length, 31));
            for (int i = 0; i < inArgs.Length; i++)
                Buffer.BlockCopy(BitConverter.GetBytes(inArgs[i]), 0, inBytes, 32 + i * 8, 8);

            byte[] outBytes = new byte[Math.Max(8, outArgs.Length * 8)];
            bool ok = DeviceIoControl(_pawnHandle, IOCTL_PIO_EXECUTE_FN, inBytes, (uint)inBytes.Length, outBytes, (uint)outBytes.Length, out uint retBytes, IntPtr.Zero);
            if (ok && outArgs.Length > 0 && retBytes >= 8)
            {
                for (int i = 0; i < outArgs.Length && i * 8 + 8 <= retBytes; i++)
                    outArgs[i] = BitConverter.ToInt64(outBytes, i * 8);
            }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        RestoreToBios();
        _pawnHandle?.Dispose();
        _pawnHandle = null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, byte[]? lpInBuffer, uint nInBufferSize, byte[]? lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);
}
