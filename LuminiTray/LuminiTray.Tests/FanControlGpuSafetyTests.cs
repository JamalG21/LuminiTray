namespace LuminiTray.Tests;

[TestClass]
public class FanControlGpuSafetyTests
{
    [TestMethod]
    public void ResolveSafeGpuPwm_EnforcesZeroRpmAutoAndDeadZoneHysteresis()
    {
        // Abaixo de 5% deve usar Auto (Zero RPM) em vez de enviar Manual(0)
        var (auto0, pwm0) = FanChannel.ResolveSafeGpuPwm(0f, 30f, currentlyInZeroRpm: false);
        Assert.IsTrue(auto0);
        Assert.AreEqual(0f, pwm0);

        // Na zona morta (ex.: 20%) partindo do Zero RPM, mantém Zero RPM até atingir o piso mínimo (30%)
        var (autoDeadUp, _) = FanChannel.ResolveSafeGpuPwm(20f, 30f, currentlyInZeroRpm: true);
        Assert.IsTrue(autoDeadUp);

        // Quando já está girando e cai para 25%, trava no mínimo seguro (30%) sem enviar < 30% inválido
        var (autoSpinDown, safe25) = FanChannel.ResolveSafeGpuPwm(25f, 30f, currentlyInZeroRpm: false);
        Assert.IsFalse(autoSpinDown);
        Assert.AreEqual(30f, safe25);

        // Quando cai abaixo da histerese (<= 22% com piso 30%), retorna para Auto (Zero RPM)
        var (autoDrop, _) = FanChannel.ResolveSafeGpuPwm(21f, 30f, currentlyInZeroRpm: false);
        Assert.IsTrue(autoDrop);

        // Acima ou igual ao piso mínimo, envia PWM manual normalmente
        var (auto35, safe35) = FanChannel.ResolveSafeGpuPwm(35f, 30f, currentlyInZeroRpm: true);
        Assert.IsFalse(auto35);
        Assert.AreEqual(35f, safe35);
    }

    [TestMethod]
    public void RecalibratedCurves_HaveSixMonotonicPointsAndSafeGpuMinimums()
    {
        var curves = new[]
        {
            FanCurve.CreateQuiet(),
            new FanCurve(),
            FanCurve.CreatePerformance(),
            FanCurve.CreateGpuQuiet(),
            FanCurve.CreateGpuDefault(),
            FanCurve.CreateGpuPerformance()
        };

        foreach (var curve in curves)
        {
            Assert.AreEqual(6, curve.Points.Count, $"Curva {curve.Name} deve ter 6 pontos.");
            for (int i = 1; i < curve.Points.Count; i++)
            {
                Assert.IsTrue(curve.Points[i].Temp > curve.Points[i - 1].Temp, $"Temp não monotônica em {curve.Name}");
                Assert.IsTrue(curve.Points[i].Pwm >= curve.Points[i - 1].Pwm, $"PWM não monotônico em {curve.Name}");
            }
        }

        // Garante que nenhuma curva de GPU peça valores na zona proibida 1..29% nos seus pontos definidos
        foreach (var gpuCurve in new[] { FanCurve.CreateGpuQuiet(), FanCurve.CreateGpuDefault(), FanCurve.CreateGpuPerformance() })
        {
            foreach (var pt in gpuCurve.Points)
            {
                Assert.IsTrue(pt.Pwm == 0 || pt.Pwm >= 30, $"Ponto inválido {pt.Pwm}% na curva GPU {gpuCurve.Name}");
            }
        }
    }

    [TestMethod]
    public void GpuCurves_PreserveCoreOrHotSpotTempSource()
    {
        Assert.AreEqual(CurveTempSource.Gpu, FanCurve.CreateGpuDefault().TempSource);
        Assert.AreEqual(CurveTempSource.GpuHotSpot, FanCurve.CreateGpuQuiet(CurveTempSource.GpuHotSpot).TempSource);
        Assert.AreEqual(CurveTempSource.GpuHotSpot, FanCurve.CreateGpuDefault(CurveTempSource.GpuHotSpot).TempSource);
        Assert.AreEqual(CurveTempSource.GpuHotSpot, FanCurve.CreateGpuPerformance(CurveTempSource.GpuHotSpot).TempSource);
    }
}
