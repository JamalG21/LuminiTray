using System.Windows;
using System.Windows.Controls;
using LibreHardwareMonitor.Hardware;

namespace LuminiTray;

/// <summary>Overlay: o que mostrar (escolhido na aba Overlay) e a montagem das linhas de sensores.</summary>
public partial class MainWindow
{
    private HashSet<string>? _ovShow;
    private HashSet<string> OvShow => _ovShow ??= _settings.OverlayItems is { } l ? l.ToHashSet() : OverlayMetrics.Defaults();

    /// <summary>Cria as caixas de seleção da aba Overlay, agrupadas por componente.</summary>
    private void BuildOverlayPicker()
    {
        OvItemsPanel.Children.Clear();
        foreach (var group in OverlayMetrics.All.GroupBy(m => m.Group))
        {
            OvItemsPanel.Children.Add(new TextBlock
            {
                Text = group.Key.ToUpperInvariant(), Style = (Style)FindResource("Label"), Margin = new Thickness(0, 10, 0, 4),
            });
            var wrap = new WrapPanel();
            foreach (var m in group)
            {
                var cb = new CheckBox { Content = m.Label, Tag = m.Key, IsChecked = OvShow.Contains(m.Key), Margin = new Thickness(0, 0, 18, 6) };
                cb.Click += (_, _) =>
                {
                    if (cb.IsChecked == true) OvShow.Add(m.Key); else OvShow.Remove(m.Key);
                    SaveOverlayItems();
                };
                wrap.Children.Add(cb);
            }
            OvItemsPanel.Children.Add(wrap);
        }
    }

    private void SaveOverlayItems()
    {
        _settings.OverlayItems = OverlayMetrics.All.Select(m => m.Key).Where(OvShow.Contains).ToList();
        _settings.Save();
        UpdateOverlay();
    }

    private void OvPreset_Click(object sender, RoutedEventArgs e)
    {
        var keys = (string)((FrameworkElement)sender).Tag switch
        {
            "all" => OverlayMetrics.All.Select(m => m.Key).ToHashSet(),
            "min" => new HashSet<string> { "fps", "frametime", "low1" },
            _ => OverlayMetrics.Defaults(),
        };
        _ovShow = keys;
        SaveOverlayItems();
        BuildOverlayPicker();
    }

    private void InitOverlayUnitsUi()
    {
        if (CmbOverlayTempUnit != null)
            CmbOverlayTempUnit.SelectedValue = string.IsNullOrWhiteSpace(_settings.OverlayTempUnit) ? "C" : _settings.OverlayTempUnit;
        if (CmbOverlayClockUnit != null)
            CmbOverlayClockUnit.SelectedValue = string.IsNullOrWhiteSpace(_settings.OverlayClockUnit) ? "Auto" : _settings.OverlayClockUnit;
    }

    private void OverlayUnit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_overlayReady) return;
        if (CmbOverlayTempUnit?.SelectedValue is string tu)
            _settings.OverlayTempUnit = tu;
        if (CmbOverlayClockUnit?.SelectedValue is string cu)
            _settings.OverlayClockUnit = cu;
        _settings.Save();
        UpdateOverlay();
    }

    private void InitOverlayOutlineUi()
    {
        if (ChkOverlayTextOutline == null) return;
        ChkOverlayTextOutline.IsChecked = _settings.OverlayTextOutlineEnabled;
        ChkOverlayTextOutlineAutoOnly.IsChecked = _settings.OverlayTextOutlineAutoOnly;

        SliderOverlayOutlineThickness.Value = _settings.OverlayTextOutlineThickness;
        TxtOverlayOutlineThicknessVal.Text = $"{_settings.OverlayTextOutlineThickness:F1} px";

        SliderOverlayOutlineOpacity.Value = Math.Round(_settings.OverlayTextOutlineOpacity * 100);
        TxtOverlayOutlineOpacityVal.Text = $"{Math.Round(_settings.OverlayTextOutlineOpacity * 100):F0}%";
    }

    private void OverlayOutlineOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_overlayReady || ChkOverlayTextOutline == null) return;
        _settings.OverlayTextOutlineEnabled = ChkOverlayTextOutline.IsChecked == true;
        _settings.OverlayTextOutlineAutoOnly = ChkOverlayTextOutlineAutoOnly.IsChecked == true;
        _settings.Save();
        SyncOverlayOutline();
    }

    private void SliderOverlayOutline_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_overlayReady || SliderOverlayOutlineThickness == null || SliderOverlayOutlineOpacity == null) return;
        double thick = Math.Round(SliderOverlayOutlineThickness.Value, 1);
        double op = Math.Round(SliderOverlayOutlineOpacity.Value) / 100.0;

        _settings.OverlayTextOutlineThickness = thick;
        _settings.OverlayTextOutlineOpacity = op;
        _settings.Save();

        if (TxtOverlayOutlineThicknessVal != null) TxtOverlayOutlineThicknessVal.Text = $"{thick:F1} px";
        if (TxtOverlayOutlineOpacityVal != null) TxtOverlayOutlineOpacityVal.Text = $"{Math.Round(op * 100):F0}%";

        SyncOverlayOutline();
    }

    private void SyncOverlayOutline()
    {
        _overlay?.UpdateTextOutline(
            _settings.OverlayTextOutlineEnabled,
            _settings.OverlayTextOutlineThickness,
            _settings.OverlayTextOutlineOpacity,
            _settings.OverlayTextOutlineAutoOnly);

        if (MiniTaskManagerWindow.IsWindowVisible)
        {
            MiniTaskManagerWindow.Instance.UpdateTextOutline(
                _settings.OverlayTextOutlineEnabled,
                _settings.OverlayTextOutlineThickness,
                _settings.OverlayTextOutlineOpacity,
                _settings.OverlayTextOutlineAutoOnly);
        }
    }

    // ------------------------------------------------------------------ leitura dos sensores

    private SensorRow? GpuRow(SensorType type, string name, bool startsWith = false)
    {
        if (_gpus.Count > 0)
        {
            string target = _gpus[0].Name;
            var exact = _monitor.Rows.FirstOrDefault(r =>
                r.Type == type && r.RawValue != null &&
                (r.Hardware.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                 r.Hardware.Contains(target, StringComparison.OrdinalIgnoreCase) ||
                 target.Contains(r.Hardware, StringComparison.OrdinalIgnoreCase)) &&
                (startsWith ? r.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                            : r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
            if (exact != null) return exact;
        }

        return _monitor.Rows.FirstOrDefault(r =>
            r.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel &&
            r.Type == type && r.RawValue != null &&
            (startsWith ? r.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                        : r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
    }

    private float? MainGpuVoltage() =>
        _monitor.GpuCoreVoltage
        ?? GpuRow(SensorType.Voltage, "GPU Core Voltage")?.RawValue
        ?? GpuRow(SensorType.Voltage, "GPU Core")?.RawValue;

    private uint? MainGpuClock(int nvmlType, string lhmName)
    {
        if (_gpus.Count > 0 && _gpus[0].NvmlHandle != IntPtr.Zero && Nvml.Clock(_gpus[0].NvmlHandle, nvmlType) is uint c) return c;
        return GpuRow(SensorType.Clock, lhmName)?.RawValue is float v && v > 0 ? (uint)v : null;
    }

    /// <summary>VRAM usada e total em GB: NVML quando disponível, senão LibreHardwareMonitor (MB).</summary>
    private (double Used, double Total)? MainGpuVram()
    {
        if (_gpus.Count == 0) return null;
        if (_gpus[0].NvmlHandle != IntPtr.Zero && Nvml.MemoryInfo(_gpus[0].NvmlHandle) is Nvml.Memory m && m.Total > 0)
            return (m.Used / 1073741824.0, m.Total / 1073741824.0);
        if (GpuRow(SensorType.SmallData, "GPU Memory Used")?.RawValue is float u && GpuRow(SensorType.SmallData, "GPU Memory Total")?.RawValue is float t && t > 0)
            return (u / 1024.0, t / 1024.0);
        return null;
    }

    private (float? Avg, float? Max) CpuClocks()
    {
        var cores = _monitor.Rows.Where(r => r.HardwareType == HardwareType.Cpu && r.Type == SensorType.Clock &&
                                             r.Name.StartsWith("Core #") && !r.Name.Contains("Effective") && r.RawValue > 0)
                                 .Select(r => r.RawValue!.Value).ToList();
        return cores.Count > 0 ? (cores.Average(), cores.Max()) : (null, null);
    }

    private static readonly System.Windows.Media.Brush OverlayDefaultBrush = CreateOverlayDefaultBrush();
    private static System.Windows.Media.Brush CreateOverlayDefaultBrush()
    {
        var b = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xF5, 0xF5));
        b.Freeze();
        return b;
    }

    /// <summary>Monta as linhas GPU / VRAM / CPU / RAM só com o que foi escolhido; linha vazia não aparece.</summary>
    private List<OverlayLine> BuildOverlayLines(FrameStats? f)
    {
        var show = OvShow;
        var s = BottleneckAnalyzer.Sample(_monitor, _gpus.FirstOrDefault(), f);
        var lines = new List<OverlayLine>();
        string tempUnit = _settings.OverlayTempUnit;
        string clockUnit = _settings.OverlayClockUnit;
        string T(float? v) => OverlayMetrics.FormatTemperature(v, tempUnit);
        string P(double? v) => v is double x ? $"{x:0}%" : "—";
        System.Windows.Media.Brush TempBrush(float? tempC) =>
            TemperatureAlertHelper.GetOverlayBrush(tempC, _settings.FanControl) ?? OverlayDefaultBrush;

        void Line(string label, List<(string Text, System.Windows.Media.Brush Brush)> parts)
        {
            if (parts.Count == 0) return;
            var segs = new List<OverlaySegment>(parts.Count);
            for (int i = 0; i < parts.Count; i++)
                segs.Add(new OverlaySegment(parts[i].Text, parts[i].Brush, new Thickness(i > 0 ? 14 : 0, 0, 0, 0)));
            lines.Add(new OverlayLine(label, string.Join("  ", parts.Select(p => p.Text)), segs));
        }

        var gpu = new List<(string Text, System.Windows.Media.Brush Brush)>();
        if (show.Contains("gpu_load")) gpu.Add((P(s.GpuLoad), OverlayDefaultBrush));
        if (show.Contains("gpu_temp")) gpu.Add((T(s.GpuTemp), TempBrush(s.GpuTemp)));
        if (show.Contains("gpu_hotspot"))
        {
            float? hs = GpuRow(SensorType.Temperature, "GPU Hot Spot")?.RawValue;
            gpu.Add(("HS " + T(hs), TempBrush(hs)));
        }
        if (show.Contains("gpu_clock")) gpu.Add((OverlayMetrics.FormatClock(MainGpuClock(Nvml.ClockGraphics, "GPU Core"), clockUnit, defaultGHz: false), OverlayDefaultBrush));
        if (show.Contains("gpu_power")) gpu.Add((MainGpuPower() is float w ? $"{w:0} W" : "— W", OverlayDefaultBrush));
        if (show.Contains("gpu_volt")) gpu.Add((MainGpuVoltage() is float v ? $"{v:0.000} V" : "— V", OverlayDefaultBrush));
        if (show.Contains("gpu_fan"))
            gpu.Add((GpuRow(SensorType.Fan, "GPU Fan", true)?.RawValue is float rpm && rpm > 0 ? $"{rpm:0} RPM"
                  : GpuRow(SensorType.Control, "GPU Fan", true)?.RawValue is float pct ? $"fan {pct:0}%" : "fan —", OverlayDefaultBrush));
        if (show.Contains("gpu_perfcap") && MainGpuPerfCap() is { Length: > 0 } cap) gpu.Add((cap, OverlayDefaultBrush));
        Line("GPU", gpu);

        var vram = new List<(string Text, System.Windows.Media.Brush Brush)>();
        var vr = MainGpuVram();
        if (show.Contains("vram_pct")) vram.Add((P(s.VramPct), OverlayDefaultBrush));
        if (show.Contains("vram_used")) vram.Add((vr is { } a ? $"{a.Used:0.0} GB" : "—", OverlayDefaultBrush));
        if (show.Contains("vram_temp"))
        {
            float? vt = GpuRow(SensorType.Temperature, "GPU Memory")?.RawValue;
            vram.Add((T(vt), TempBrush(vt)));
        }
        if (show.Contains("gpu_memclock")) vram.Add((OverlayMetrics.FormatClock(MainGpuClock(Nvml.ClockMem, "GPU Memory"), clockUnit, defaultGHz: false), OverlayDefaultBrush));
        Line("VRAM", vram);

        var cpu = new List<(string Text, System.Windows.Media.Brush Brush)>();
        var (avg, max) = CpuClocks();
        if (show.Contains("cpu_load")) cpu.Add((P(s.CpuTotal), OverlayDefaultBrush));
        if (show.Contains("cpu_maxcore")) cpu.Add((s.CpuMaxCore is float mx ? $"núcleo {mx:0}%" : "núcleo —", OverlayDefaultBrush));
        if (show.Contains("cpu_temp")) cpu.Add((T(s.CpuTemp), TempBrush(s.CpuTemp)));
        if (show.Contains("cpu_clock")) cpu.Add((OverlayMetrics.FormatClock(avg, clockUnit, defaultGHz: true), OverlayDefaultBrush));
        if (show.Contains("cpu_clockmax")) cpu.Add(("pico " + OverlayMetrics.FormatClock(max, clockUnit, defaultGHz: true), OverlayDefaultBrush));
        if (show.Contains("cpu_power")) cpu.Add((_monitor.CpuPower is float cw && cw > 0 ? $"{cw:0} W" : "— W", OverlayDefaultBrush)); // 0 = sem leitura (precisa de administrador)
        Line("CPU", cpu);

        var ram = new List<(string Text, System.Windows.Media.Brush Brush)>();
        var (total, availB) = Optimizer.MemoryStatus();
        if (show.Contains("ram_pct")) ram.Add((P(s.RamPct), OverlayDefaultBrush));
        if (show.Contains("ram_used")) ram.Add((total > 0 ? $"{(total - availB) / 1073741824.0:0.0} GB" : "—", OverlayDefaultBrush));
        if (show.Contains("ram_swap"))
        {
            var (swapUsed, _) = Optimizer.GetSwapUsage();
            ram.Add((swapUsed > 0 ? $"swap {FormatMemory(swapUsed)}" : "swap 0 MB", OverlayDefaultBrush));
        }
        if (show.Contains("proc_ram"))
            ram.Add((f != null && ProcessMemoryText(f.ProcessId) is { } pm ? $"jogo {pm}" : "jogo —", OverlayDefaultBrush));
        if (show.Contains("app_ram"))
            ram.Add(($"app {FormatMemory(GetTotalLuminiAppWorkingSet())}", OverlayDefaultBrush));
        Line("RAM", ram);
        return lines;
    }

    /// <summary>Formata bytes como "512 MB" ou "3.4 GB".</summary>
    internal static string FormatMemory(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / 1073741824.0:0.0} GB" : $"{bytes / 1048576.0:0} MB";

    /// <summary>Memória (working set) do processo do jogo, ou null se não puder ser lida.</summary>
        /// <summary>
    /// Retorna a soma do WorkingSet (memória física) de todos os processos do ecossistema Lumini Tray
    /// (processo principal + player de papel de parede animado + subtarefas ativas).
    /// </summary>
    internal static long GetTotalLuminiAppWorkingSet()
    {
        long total = 0;
        try
        {
            total = ProcessTree.GetTreeWorkingSet(Environment.ProcessId);
        }
        catch
        {
            total = Environment.WorkingSet;
        }

        // Consolida memória do player de papel de parede caso executado fora da árvore direta
        try
        {
            long wallpaperWs = LivelyWallpaperService.Instance.GetTotalProcessesWorkingSet();
            if (wallpaperWs > 0)
            {
                var descendants = ProcessTree.GetDescendantPids(Environment.ProcessId);
                if (!descendants.Any(pid => LivelyWallpaperService.Instance.ContainsProcess(pid)))
                {
                    total += wallpaperWs;
                }
            }
        }
        catch { }

        // Consolida memória das subtarefas ativas (caso Toolhelp32Snapshot tenha falhado)
        try
        {
            long subtasksWs = SubtaskProcessManager.GetSubtasksWorkingSet();
            if (subtasksWs > 0)
            {
                var descendants = ProcessTree.GetDescendantPids(Environment.ProcessId);
                if (descendants.Count == 0)
                {
                    total += subtasksWs;
                }
            }
        }
        catch { }

        return Math.Max(total, Environment.WorkingSet);
    }

    private static string? ProcessMemoryText(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return FormatMemory(p.WorkingSet64);
        }
        catch { return null; }
    }
}
