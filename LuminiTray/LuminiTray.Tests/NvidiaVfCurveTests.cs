using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LuminiTray.Tests;

[TestClass]
public class NvidiaVfCurveTests
{
    [TestMethod]
    public void NvApiVfStructs_ExactSizes_MatchAdaLovelaceDriver621()
    {
        Assert.AreEqual(24, Marshal.SizeOf<NvApiVfCurve.ClockBoostMaskEntry>());
        Assert.AreEqual(6188, Marshal.SizeOf<NvApiVfCurve.ClockBoostMaskV1>());
        Assert.AreEqual(6188u | (1u << 16), NvApiVfCurve.ClockBoostMaskV1.MakeVersion());

        Assert.AreEqual(28, Marshal.SizeOf<NvApiVfCurve.VfpCurveEntry>());
        Assert.AreEqual(7208, Marshal.SizeOf<NvApiVfCurve.VfpCurveV1>());
        Assert.AreEqual(7208u | (1u << 16), NvApiVfCurve.VfpCurveV1.MakeVersion());

        Assert.AreEqual(36, Marshal.SizeOf<NvApiVfCurve.ClockBoostTableEntry>());
        Assert.AreEqual(9248, Marshal.SizeOf<NvApiVfCurve.ClockBoostTableV1>());
        Assert.AreEqual(9248u | (1u << 16), NvApiVfCurve.ClockBoostTableV1.MakeVersion());
    }

    [TestMethod]
    public void VfCurvePlanner_ThreeBands_PreservesIdleAndFlattensAbovePivot()
    {
        var reference = new List<VfReferencePoint>
        {
            new(0, 700, 1200),  // Idle (< 750 mV)
            new(1, 740, 1500),  // Idle (< 750 mV)
            new(2, 800, 1900),  // Rampa
            new(3, 875, 2250),  // Rampa
            new(4, 925, 2445),  // Pivô (alvo 925 mV -> 2595 MHz => +150 MHz)
            new(5, 975, 2640),  // Acima do pivô (achatado para 2595 - 15 = 2580 => -60 MHz)
            new(6, 1050, 2760), // Acima do pivô (achatado para 2580 => -180 MHz)
        };

        var plan = VfCurvePlanner.ComputePlan(925, 2595, reference);

        Assert.AreEqual(4, plan.PivotIndex);
        Assert.AreEqual(150, plan.DeltaPivotMhz);

        // Idle preservado em 0 MHz
        Assert.AreEqual(0, plan.DeltasMhzByIndex[0]);
        Assert.AreEqual(0, plan.DeltasMhzByIndex[1]);

        // Rampa + pivô recebem +150 MHz
        Assert.AreEqual(150, plan.DeltasMhzByIndex[2]);
        Assert.AreEqual(150, plan.DeltasMhzByIndex[3]);
        Assert.AreEqual(150, plan.DeltasMhzByIndex[4]);

        // Acima do pivô achatado com margem -15 MHz
        Assert.AreEqual(2580 - 2640, plan.DeltasMhzByIndex[5]);
        Assert.AreEqual(2580 - 2760, plan.DeltasMhzByIndex[6]);
    }

    [TestMethod]
    public void VfCurvePlanner_SanityClamp_PreventsExtremeDeltas()
    {
        var reference = new List<VfReferencePoint>
        {
            new(0, 925, 2400)
        };

        var high = VfCurvePlanner.ComputePlan(925, 3500, reference);
        Assert.AreEqual(VfCurvePlanner.MaxDeltaClampMhz, high.DeltaPivotMhz);

        var low = VfCurvePlanner.ComputePlan(925, 1000, reference);
        Assert.AreEqual(VfCurvePlanner.MinDeltaClampMhz, low.DeltaPivotMhz);
    }

    [TestMethod]
    public void VfCurvePlanner_Idempotent_ThreeConsecutiveRunsProduceIdenticalDeltas()
    {
        var reference = new List<VfReferencePoint>
        {
            new(0, 725, 1400),
            new(1, 925, 2445),
            new(2, 1025, 2730)
        };

        var p1 = VfCurvePlanner.ComputePlan(925, 2595, reference);
        var p2 = VfCurvePlanner.ComputePlan(925, 2595, reference);
        var p3 = VfCurvePlanner.ComputePlan(925, 2595, reference);

        CollectionAssert.AreEqual(p1.DeltasMhzByIndex, p2.DeltasMhzByIndex);
        CollectionAssert.AreEqual(p2.DeltasMhzByIndex, p3.DeltasMhzByIndex);
    }
}
