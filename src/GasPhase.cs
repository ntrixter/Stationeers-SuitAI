using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Assets.Scripts.Atmospherics;

namespace SuitAI;

// Phase-change data for gas and liquid Stationpedia pages, computed with the same game functions
// the in-game phase diagram and the atmosphere simulation use (Mole, MoleHelper).
internal static class GasPhase
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly double[] StepSizes = { 1, 2, 5, 10, 20, 25, 50, 100, 200, 500 };
    private static readonly double[] PressureRows =
        { 10, 20, 50, 100, 200, 300, 500, 750, 1000, 1500, 2000, 3000, 4000, 5000 };

    // names: gas type to "Title (file.md)" for the pages in this dump.
    public static string Section(Chemistry.GasType type, IDictionary<Chemistry.GasType, string> names)
    {
        if (type == Chemistry.GasType.Undefined) return null;
        bool condenses, evaporates;
        try { condenses = MoleHelper.CanCondense(type); evaporates = MoleHelper.CanEvaporate(type); }
        catch (ArgumentOutOfRangeException) { return null; } // mixes such as Air
        if (!condenses && !evaporates) return null;

        double tFreeze = Mole.FreezingTemperature(type).ToDouble();
        double tMax = Mole.MaxLiquidTemperature(type).ToDouble();
        double pMin = Mole.MinLiquidPressure(type).ToDouble();
        double pMax = Mole.MinimumLiquidPressureAtMaxTemperature(type).ToDouble();
        if (!(tMax > tFreeze) || !(pMax > pMin)) return null;

        // The game's curve is P = A * T^B. Read A and B back from it so Claude can compute any point.
        double p1 = MoleHelper.EvaporationPressure(type, new TemperatureKelvin(100)).ToDouble();
        double p2 = MoleHelper.EvaporationPressure(type, new TemperatureKelvin(200)).ToDouble();
        double b = Math.Log(p2 / p1) / Math.Log(2);
        double a = p1 / Math.Pow(100, b);

        var sb = new StringBuilder();
        sb.Append("\n## Phase change\n");
        sb.Append("Computed from the game's own phase formulas, the same ones the in-game phase diagram and the atmosphere simulation use.\n\n");

        if (condenses)
        {
            var into = Name(MoleHelper.CondensationType(type), names);
            sb.Append("- Condenses into ").Append(into).Append(" when the pressure is at least ").Append(P(pMin))
              .Append(" and the temperature is below the boiling temperature for that pressure (table below).\n");
        }
        if (evaporates)
        {
            var into = MoleHelper.EvaporationType(type);
            sb.Append("- Evaporates");
            if (into != Chemistry.GasType.Undefined) sb.Append(" into ").Append(Name(into, names));
            sb.Append(" when the temperature is above the boiling temperature for the current pressure, or the pressure is below ").Append(P(pMin)).Append(".\n");
        }
        var sources = Enum.GetValues(typeof(Chemistry.GasType)).Cast<Chemistry.GasType>()
            .Where(t => t != type && t != Chemistry.GasType.Undefined && SafeEvaporationType(t) == type)
            .Select(t => Name(t, names)).ToList();
        if (sources.Count > 0) sb.Append("- Formed when these liquids evaporate: ").Append(string.Join(", ", sources)).Append(".\n");
        sb.Append("- Pressure here means the total gas pressure of the room, tank or pipe, not this gas's partial pressure.\n");
        sb.Append("- Above ").Append(T(tMax)).Append(" it cannot be liquid at any pressure.\n");
        sb.Append("- Freezing temperature: ").Append(T(tFreeze)).Append(".\n");

        sb.Append("\nKey points:\n");
        sb.Append("- Lowest liquid point: ").Append(P(pMin)).Append(" at ").Append(T(tFreeze)).Append('\n');
        double tAtm = MoleHelper.EvaporationTemperature(type, Chemistry.OneAtmosphere).ToDouble();
        if (Chemistry.OneAtmosphere.ToDouble() < pMin || tAtm < tFreeze)
            sb.Append("- At 101.3 kPa: no liquid phase (pressure is below the lowest liquid pressure)\n");
        else
            sb.Append("- Boiling temperature at 101.3 kPa: ").Append(T(Math.Min(tAtm, tMax))).Append('\n');
        sb.Append("- Highest liquid point: ").Append(P(pMax)).Append(" at ").Append(T(tMax)).Append('\n');

        sb.Append("\nBoiling curve formula: P(kPa) = A * T(K)^B, so T(K) = (P / A)^(1 / B)\n");
        sb.Append("- A = ").Append(a.ToString("G6", Inv)).Append(", B = ").Append(b.ToString("0.#####", Inv)).Append('\n');
        sb.Append("- Valid from ").Append(T(tFreeze)).Append(" to ").Append(T(tMax))
          .Append(". The game clamps the pressure to ").Append(P(pMin)).Append(" .. ").Append(P(pMax)).Append(".\n");

        sb.Append("\nBoiling pressure by temperature (liquid above this pressure, gas below):\nTemperature | pressure\n");
        foreach (var t in TemperatureRows(tFreeze, tMax))
            sb.Append(T(t)).Append(" | ").Append(P(PressureAt(type, t, pMin, pMax, tFreeze, tMax))).Append('\n');

        sb.Append("\nBoiling temperature by pressure (liquid below this temperature, gas above):\nPressure | temperature\n");
        var pressures = new List<double> { pMin };
        pressures.AddRange(PressureRows.Where(p => p > pMin && p < pMax));
        if (Chemistry.OneAtmosphere.ToDouble() > pMin && Chemistry.OneAtmosphere.ToDouble() < pMax)
            pressures.Add(Chemistry.OneAtmosphere.ToDouble());
        pressures.Add(pMax);
        foreach (var p in pressures.Distinct().OrderBy(p => p))
            sb.Append(P(p)).Append(" | ").Append(T(TemperatureAt(type, p, pMin, pMax, tFreeze, tMax))).Append('\n');

        return sb.ToString();
    }

    // Mole.EvaporationPressureClamped and EvaporationTemperatureClamped, without needing a Mole.
    private static double PressureAt(Chemistry.GasType type, double t, double pMin, double pMax, double tMin, double tMax)
    {
        t = Math.Max(tMin, Math.Min(tMax, t));
        var p = MoleHelper.EvaporationPressure(type, new TemperatureKelvin(t)).ToDouble();
        return Math.Max(pMin, Math.Min(pMax, p));
    }

    private static double TemperatureAt(Chemistry.GasType type, double p, double pMin, double pMax, double tMin, double tMax)
    {
        p = Math.Max(pMin, Math.Min(pMax, p));
        var t = MoleHelper.EvaporationTemperature(type, new PressurekPa(p)).ToDouble();
        return Math.Max(tMin, Math.Min(tMax, t));
    }

    private static IEnumerable<double> TemperatureRows(double from, double to)
    {
        double step = StepSizes.FirstOrDefault(s => (to - from) / s <= 16);
        if (step == 0) step = StepSizes[StepSizes.Length - 1];
        yield return from;
        for (double t = Math.Floor(from / step) * step + step; t < to - step * 0.25; t += step)
            if (t > from + step * 0.25) yield return t;
        yield return to;
    }

    private static Chemistry.GasType SafeEvaporationType(Chemistry.GasType t)
    {
        try { return MoleHelper.CanEvaporate(t) ? MoleHelper.EvaporationType(t) : Chemistry.GasType.Undefined; }
        catch { return Chemistry.GasType.Undefined; }
    }

    private static string Name(Chemistry.GasType t, IDictionary<Chemistry.GasType, string> names) =>
        names != null && names.TryGetValue(t, out var n) ? n : t.ToString();

    private static string T(double k)
    {
        double c = Math.Round(k - 273.15, 1);
        if (c == 0) c = 0; // no "-0"
        return k.ToString("0.#", Inv) + " K (" + c.ToString("0.#", Inv) + " °C)";
    }

    private static string P(double kpa)
    {
        if (Math.Round(kpa, 2) < 10) return kpa.ToString("0.##", Inv) + " kPa";
        if (Math.Round(kpa, 1) < 1000) return kpa.ToString("0.#", Inv) + " kPa";
        return kpa.ToString("#,0", Inv) + " kPa";
    }
}
