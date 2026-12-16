using System.Runtime.InteropServices;

namespace LuminiTray.Tests;

[TestClass]
public class NvidiaOcControllerTests
{
    [TestMethod]
    public void NvmlClockOffsetV1_StructLayout_Is24BytesWithExpectedVersion()
    {
        int size = Marshal.SizeOf<Nvml.ClockOffsetV1>();
        Assert.AreEqual(24, size);
        Assert.AreEqual(0x01000018u, Nvml.ClockOffsetV1.Version1);
    }

    [DataTestMethod]
    [DataRow(100, 115000u, 90000u, 115000u, 115000u)]
    [DataRow(130, 115000u, 90000u, 115000u, 115000u)]
    [DataRow(50, 115000u, 90000u, 115000u, 90000u)]
    [DataRow(85, 115000u, 90000u, 115000u, 97750u)]
    [DataRow(110, 200000u, 100000u, 240000u, 220000u)]
    public void ComputeClampedPowerMw_ClampsWithinVbiosConstraints(
        int percent, uint defaultMw, uint minMw, uint maxMw, uint expectedMw)
    {
        uint actual = NvidiaGpuController.ComputeClampedPowerMw(percent, defaultMw, minMw, maxMw);
        Assert.AreEqual(expectedMw, actual);
    }

    [TestMethod]
    public void MinIdleClockMhz_PreservesLowIdleClock()
    {
        Assert.AreEqual(210u, NvidiaGpuController.MinIdleClockMhz);
    }
}
