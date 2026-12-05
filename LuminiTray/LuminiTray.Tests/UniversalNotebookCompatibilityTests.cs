using System;
using System.IO;
using LibreHardwareMonitor.Hardware;

namespace LuminiTray.Tests;

[TestClass]
public class UniversalNotebookCompatibilityTests
{
    [TestMethod]
    public void SystemProcessHelper_SetsSystem32WorkingDirectoryAndResolvesTool()
    {
        var psi = SystemProcessHelper.CreateSystemToolStartInfo("schtasks.exe", "/query");
        Assert.AreEqual(Environment.SystemDirectory, psi.WorkingDirectory);
        Assert.IsTrue(psi.FileName.EndsWith("schtasks.exe", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(Path.IsPathRooted(psi.FileName));
    }

    [TestMethod]
    public void SensorMonitor_RyzenApuPrioritizesCpuPackageAndUsesGfxForIgpu()
    {
        int pkgPrio = SensorMonitor.GetCpuTempPriority("CPU Package", HardwareType.Cpu);
        int coresMaxPrio = SensorMonitor.GetCpuTempPriority("Cores (Max)", HardwareType.Cpu);
        int gfxCpuPrio = SensorMonitor.GetCpuTempPriority("GFX", HardwareType.Cpu);

        Assert.IsTrue(pkgPrio > coresMaxPrio);
        Assert.IsTrue(coresMaxPrio > gfxCpuPrio);

        var monitor = new SensorMonitor();
        int gfxGpuPrio = monitor.GetGpuTempPriority("GFX", "AMD Ryzen 7 5825U", HardwareType.Cpu);
        Assert.IsTrue(gfxGpuPrio > 0);
    }

    [TestMethod]
    public void NotebookThermalBackend_ExtendedTargetsCoverQuietBalancedPerfAndLock100()
    {
        var quiet = FanCurve.CreateQuiet();
        var (polQ, maxQ, boostQ, _, _) = NotebookThermalBackend.ComputeExtendedThermalTarget(45.0, quiet, forceMax: false);
        Assert.AreEqual(0u, polQ);
        Assert.AreEqual(0u, boostQ); // Boost Desativado no modo silencioso
        Assert.AreEqual(70u, maxQ);

        var balanced = new FanCurve();
        var (_, maxB, boostB, _, _) = NotebookThermalBackend.ComputeExtendedThermalTarget(55.0, balanced, forceMax: false);
        Assert.AreEqual(3u, boostB); // Boost Eficiente
        Assert.AreEqual(85u, maxB);

        var perf = FanCurve.CreatePerformance();
        var (polP, maxP, boostP, _, _) = NotebookThermalBackend.ComputeExtendedThermalTarget(75.0, perf, forceMax: false);
        Assert.AreEqual(1u, polP);
        Assert.AreEqual(2u, boostP); // Boost Agressivo
        Assert.AreEqual(100u, maxP);

        var (polL, maxL, boostL, _, labelL) = NotebookThermalBackend.ComputeExtendedThermalTarget(35.0, quiet, forceMax: true);
        Assert.AreEqual(1u, polL);
        Assert.AreEqual(100u, maxL);
        Assert.AreEqual(2u, boostL);
        StringAssert.Contains(labelL, "100%");
    }

    [TestMethod]
    public void NotebookEcFanController_SafeDefaultsAndPwmMappingWork()
    {
        var cfg = new FanControlSaveSettings();
        Assert.IsFalse(cfg.ExperimentalEcEnabled);

        Assert.AreEqual((byte)0x00, NotebookEcFanController.MapPwmToRegisterValue(0.0, 0x00, 0xFF));
        Assert.AreEqual((byte)0xFF, NotebookEcFanController.MapPwmToRegisterValue(100.0, 0x00, 0xFF));
        Assert.AreEqual((byte)0x32, NotebookEcFanController.MapPwmToRegisterValue(50.0, 0x00, 0x64));
    }
}
