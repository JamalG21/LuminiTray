using System;
using System.Collections.Generic;
using System.Linq;

namespace LuminiTray;

/// <summary>Ponto individual da curva V/F de referência (stock).</summary>
public sealed record VfReferencePoint(int Index, int VoltageMv, int StockFreqMhz);

/// <summary>Resultado do cálculo puro de deltas da curva V/F.</summary>
public sealed record VfCurvePlan(
    int PivotIndex,
    int PivotVoltageMv,
    int PivotStockMhz,
    int DeltaPivotMhz,
    Dictionary<int, int> DeltasMhzByIndex
);

/// <summary>
/// Serviço puro de planejamento da curva V/F NVIDIA (sem dependência de hardware).
/// Calcula os deltas em MHz para atingir (targetMv, targetMhz) preservando idle (&lt; 750 mV),
/// aplicando rampa de eficiência até o pivô e achatando todos os pontos acima do pivô.
/// </summary>
public static class VfCurvePlanner
{
    public const int IdleVoltageThresholdMv = 750;
    public const int MinDeltaClampMhz = -500;
    public const int MaxDeltaClampMhz = 300;
    public const int FlattenMarginMhz = 15;

    /// <summary>
    /// Calcula os deltas em MHz por índice da tabela NVAPI a partir da curva de referência stock.
    /// </summary>
    public static VfCurvePlan ComputePlan(int targetMv, int targetMhz, IReadOnlyList<VfReferencePoint> referencePoints)
    {
        if (referencePoints == null || referencePoints.Count == 0)
            throw new ArgumentException("A curva de referência não pode estar vazia.", nameof(referencePoints));

        // 1. Localiza o ponto pivô: prefere o menor VoltageMv >= targetMv; se todos forem menores, pega o mais próximo.
        VfReferencePoint pivot = referencePoints
            .Where(p => p.VoltageMv >= targetMv)
            .OrderBy(p => p.VoltageMv)
            .FirstOrDefault()
            ?? referencePoints.OrderBy(p => Math.Abs(p.VoltageMv - targetMv)).First();

        // 2. Calcula delta do pivô com Sanity Clamp (-500 a +300 MHz)
        int rawDelta = targetMhz - pivot.StockFreqMhz;
        int deltaPivot = Math.Clamp(rawDelta, MinDeltaClampMhz, MaxDeltaClampMhz);
        int effectiveTargetMhz = pivot.StockFreqMhz + deltaPivot;

        // 3. Monta o dicionário de deltas nas 3 faixas
        var deltas = new Dictionary<int, int>(referencePoints.Count);
        foreach (var pt in referencePoints)
        {
            int delta;
            if (pt.VoltageMv < IdleVoltageThresholdMv)
            {
                // Faixa de Idle: mantém stock (0 MHz) para preservar downclock e estabilidade no desktop
                delta = 0;
            }
            else if (pt.VoltageMv <= pivot.VoltageMv)
            {
                // Faixa de Subida: desloca a rampa para cima com deltaPivot
                delta = deltaPivot;
            }
            else
            {
                // Faixa Achatada: força teto abaixo do pivô (-15 MHz de margem anti-boost)
                int flatDelta = (effectiveTargetMhz - FlattenMarginMhz) - pt.StockFreqMhz;
                delta = Math.Clamp(flatDelta, -1000, MaxDeltaClampMhz);
            }

            deltas[pt.Index] = delta;
        }

        return new VfCurvePlan(
            PivotIndex: pivot.Index,
            PivotVoltageMv: pivot.VoltageMv,
            PivotStockMhz: pivot.StockFreqMhz,
            DeltaPivotMhz: deltaPivot,
            DeltasMhzByIndex: deltas
        );
    }
}
