namespace LuminiTray.Tests;

[TestClass]
public class OverlayGpuTelemetryTests
{
    [TestMethod]
    public void SensorMonitor_PrioritizesGpuVoltageSensorsAndExcludesConnectors()
    {
        int coreVolt = SensorMonitor.GetGpuVoltagePriority("GPU Core Voltage");
        int coreLegacy = SensorMonitor.GetGpuVoltagePriority("GPU Core");
        int pin12v = SensorMonitor.GetGpuVoltagePriority("12VHPWR Pin 1");
        int pcieVolt = SensorMonitor.GetGpuVoltagePriority("PCIe +12V");

        Assert.IsTrue(coreVolt > coreLegacy);
        Assert.IsTrue(coreLegacy > 0);
        Assert.IsTrue(pin12v < 0);
        Assert.IsTrue(pcieVolt < 0);
    }

    [TestMethod]
    public void SensorMonitor_PrioritizesTotalGpuPowerOverIndividualPins()
    {
        int pkg = SensorMonitor.GetGpuPowerPriority("GPU Package");
        int board = SensorMonitor.GetGpuPowerPriority("GPU Board Power");
        int gpuPwr = SensorMonitor.GetGpuPowerPriority("GPU Power");
        int pin = SensorMonitor.GetGpuPowerPriority("12VHPWR Pin 1");

        Assert.IsTrue(pkg > board);
        Assert.IsTrue(board > gpuPwr);
        Assert.IsTrue(gpuPwr > pin);
    }

    [TestMethod]
    public void NvmlPowerSampleMw_DoesNotThrowOnLiveHardware()
    {
        var devs = Nvml.Devices();
        if (devs.Count == 0) return;

        uint? sample = Nvml.PowerSampleMw(devs[0].Handle);
        if (sample.HasValue)
            Assert.IsTrue(sample.Value > 0 && sample.Value < 1_000_000);
    }
}
