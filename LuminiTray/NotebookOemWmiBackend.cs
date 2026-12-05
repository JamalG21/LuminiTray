using System;
using System.Management;

namespace LuminiTray;

/// <summary>
/// Camada 2 de Controle Térmico para Notebooks: detecção automática não-intrusiva de interfaces WMI oficiais
/// (ASUS ATK WMI, Lenovo GameZone) sem escrita direta em registradores EC.
/// </summary>
public sealed class NotebookOemWmiBackend
{
    public bool IsProbed { get; private set; }
    public bool IsDetected => DetectedProvider != OemWmiProvider.None;
    public OemWmiProvider DetectedProvider { get; private set; } = OemWmiProvider.None;
    public string OemName => DetectedProvider switch
    {
        OemWmiProvider.AsusAtk => "ASUS ATK WMI (AsusAtkWmi_WMNB)",
        OemWmiProvider.LenovoGameZone => "Lenovo GameZone WMI (LENOVO_GAMEZONE_DATA)",
        _ => "Nenhum WMI térmico OEM exposto"
    };
    public string StatusText { get; private set; } = "Não detectado (usando Controle Térmico Universal V2)";

    private int _lastMode = -1;

    public enum OemWmiProvider
    {
        None = 0,
        AsusAtk = 1,
        LenovoGameZone = 2
    }

    public void Probe()
    {
        if (IsProbed) return;
        IsProbed = true;

        try
        {
            using var lenovo = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_GAMEZONE_DATA");
            foreach (ManagementObject mo in lenovo.Get())
            {
                using (mo)
                {
                    DetectedProvider = OemWmiProvider.LenovoGameZone;
                    StatusText = "Detectado (Lenovo GameZone WMI pronto)";
                    return;
                }
            }
        }
        catch { }

        try
        {
            using var asus = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AsusAtkWmi_WMNB");
            foreach (ManagementObject mo in asus.Get())
            {
                using (mo)
                {
                    DetectedProvider = OemWmiProvider.AsusAtk;
                    StatusText = "Detectado (ASUS ATK WMI pronto)";
                    return;
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Mapeia o alvo PWM / ForceMax para modo OEM oficial (0=Silencioso, 1=Equilibrado, 2=Desempenho/Máximo).
    /// </summary>
    public static int MapPwmToOemMode(double targetPwm, bool forceMax)
    {
        if (forceMax || targetPwm > 60.0) return 2;
        if (targetPwm <= 40.0) return 0;
        return 1;
    }

    public void ApplyProfile(double targetPwm, bool forceMax)
    {
        if (!IsProbed) Probe();
        if (!IsDetected) return;

        int mode = MapPwmToOemMode(targetPwm, forceMax);
        if (mode == _lastMode) return;

        try
        {
            if (DetectedProvider == OemWmiProvider.LenovoGameZone)
            {
                // SmartFanMode Lenovo: 1=Quiet, 2=Balance, 3=Performance
                uint smartMode = mode switch { 0 => 1u, 1 => 2u, _ => 3u };
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_GAMEZONE_DATA");
                foreach (ManagementObject mo in searcher.Get())
                {
                    using (mo)
                    {
                        var inParams = mo.GetMethodParameters("SetSmartFanMode");
                        inParams["Data"] = smartMode;
                        mo.InvokeMethod("SetSmartFanMode", inParams, null);
                        _lastMode = mode;
                        StatusText = $"Lenovo WMI: {(mode == 0 ? "Quiet" : mode == 1 ? "Balance" : "Performance")}";
                        return;
                    }
                }
            }
            else if (DetectedProvider == OemWmiProvider.AsusAtk)
            {
                // Throttle/Thermal Policy ASUS DEVS 0x00120075: 0=Balanced, 1=Turbo/Overboost, 2=Silent
                uint asusMode = mode switch { 0 => 2u, 1 => 0u, _ => 1u };
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AsusAtkWmi_WMNB");
                foreach (ManagementObject mo in searcher.Get())
                {
                    using (mo)
                    {
                        var inParams = mo.GetMethodParameters("DEVS");
                        inParams["Device_ID"] = 0x00120075u;
                        inParams["Control_status"] = asusMode;
                        mo.InvokeMethod("DEVS", inParams, null);
                        _lastMode = mode;
                        StatusText = $"ASUS WMI: {(mode == 0 ? "Silent" : mode == 1 ? "Balanced" : "Turbo")}";
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Falha OEM WMI: {ex.Message}";
        }
    }

    public void RestoreDefault()
    {
        if (!IsDetected || _lastMode < 0) return;
        try
        {
            ApplyProfile(50.0, forceMax: false);
            _lastMode = -1;
            StatusText = "Restaurado ao modo padrão OEM";
        }
        catch { }
    }
}
