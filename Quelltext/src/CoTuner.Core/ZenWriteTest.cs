namespace CoTuner.Core;

/// <summary>
/// Zugang für den Schreibtest an Curve Shaper und Taktgrenze. Die Umsetzung für die echte CPU lässt nur die
/// fest eingebauten Werte durch (siehe ZenStatesTestPort).
/// </summary>
public interface IZenTestPort
{
    ZenReadout Read();
    /// <summary>Setzt im Taktbereich den Wert für niedrige Temperatur; mittlere und hohe Temperatur bleiben 0. Liefert den Status.</summary>
    int WriteShaperLow(int tier, int low);
    /// <summary>Setzt die Taktgrenze für alle Kerne. Liefert den Status.</summary>
    int WriteBoostLimit(int mhz);
}

public enum ZenWriteStep { Shaper, Boost }

/// <summary>Ergebnis eines Schritts. Attempted = ein Schreibbefehl wurde gesendet. Restored = der Ausgangszustand ist nach dem Schritt nachweislich wieder da.</summary>
public sealed record ZenWriteStepResult(ZenWriteStep Step, bool Attempted, bool Written, bool Applied, bool Restored, string Summary)
{
    public bool Passed => Written && Applied && Restored;
}

/// <summary>
/// Schreibtest ohne Last, im festen Umfang:
///   Schritt 1: ein Curve-Shaper-Wert (Taktbereich Mittel, niedrige Temperatur) 0 -> -1 -> 0.
///   Schritt 2: Taktgrenze 5750 -> 5775 -> 5750 MHz.
/// Jeder Schritt liest vorher, schreibt nur bei erwartetem Ausgangszustand, liest zurück und stellt immer zurück.
/// Schritt 2 setzt voraus, dass der Curve Shaper nachweislich auf 0 steht.
/// </summary>
public sealed class ZenWriteTest(IZenTestPort port, Action<string> emit)
{
    public const int TestTier = 2;
    public const int TestShaperValue = -1;
    public const int BoostBaseMHz = 5750;
    public const int BoostTestMHz = 5775;

    public ZenWriteStepResult RunShaper()
    {
        emit($"Schritt Curve Shaper: Taktbereich {ZenReadout.Tiers[TestTier]}, niedrige Temperatur, 0 -> {TestShaperValue} -> 0");
        var before = Show("Vorher", port.Read());
        if (!CleanStart(before, out var why))
            return Skip(ZenWriteStep.Shaper, why);

        emit($"Schreibe: Taktbereich {ZenReadout.Tiers[TestTier]}, niedrige Temperatur = {TestShaperValue}");
        var status = port.WriteShaperLow(TestTier, TestShaperValue);
        emit($"  Status 0x{status:X8}");
        var after = Show("Nach dem Schreiben", port.Read());
        var expected = new ShaperTier(TestTier, TestTier, TestShaperValue, 0, 0, 0);
        var applied = after.ShaperFormatRecognised && after.ShaperTiers.All(t =>
            t.Index == TestTier ? (t.Low, t.Medium, t.High) == (expected.Low, 0, 0) : t is { Low: 0, Medium: 0, High: 0 });
        var changed = after.CurveShaperStatus != 0 || !after.CurveShaperArgs.SequenceEqual(before.CurveShaperArgs);
        emit(applied ? "  Der Wert steht genau dort, wo er erwartet wird."
            : changed ? "  Die Antwort hat sich geändert, aber NICHT wie erwartet. Die Werte oben sind das Ergebnis."
            : "  Die Antwort ist unverändert: Der Schreibbefehl hatte keine sichtbare Wirkung.");

        var restored = Restore(() => port.WriteShaperLow(TestTier, 0), r => r.ShaperFormatRecognised && r.CurveShaperAllZero, "Curve Shaper auf 0");
        return Finish(ZenWriteStep.Shaper, status == 0, applied, restored);
    }

    public ZenWriteStepResult RunBoost()
    {
        emit($"Schritt Taktgrenze: {BoostBaseMHz} -> {BoostTestMHz} -> {BoostBaseMHz} MHz");
        var before = Show("Vorher", port.Read());
        if (!CleanStart(before, out var why))
            return Skip(ZenWriteStep.Boost, why);

        emit($"Schreibe: Taktgrenze = {BoostTestMHz} MHz");
        var status = port.WriteBoostLimit(BoostTestMHz);
        emit($"  Status 0x{status:X8}");
        var after = Show("Nach dem Schreiben", port.Read());
        var applied = after.BoostLimitMHz == BoostTestMHz;
        emit(applied ? "  Die Taktgrenze steht auf dem gesetzten Wert."
            : after.BoostLimitMHz == BoostBaseMHz ? "  Die Taktgrenze ist unverändert: Der Schreibbefehl hatte keine sichtbare Wirkung."
            : "  Die Taktgrenze hat einen UNERWARTETEN Wert.");

        var restored = Restore(() => port.WriteBoostLimit(BoostBaseMHz), r => r.BoostLimitMHz == BoostBaseMHz, $"Taktgrenze auf {BoostBaseMHz} MHz");
        return Finish(ZenWriteStep.Boost, status == 0, applied, restored);
    }

    /// <summary>Geschrieben wird nur aus genau dem Zustand, der dem UEFI-Standard eines Ryzen 9 9950X3D entspricht (5750 MHz, Curve Shaper 0).</summary>
    private static bool CleanStart(ZenReadout r, out string why)
    {
        why = r.BoostLimitMHz != BoostBaseMHz ? $"Die Taktgrenze steht nicht auf {BoostBaseMHz} MHz."
            : !r.ShaperFormatRecognised ? "Die Antwort des Curve Shapers hat nicht das erwartete Format."
            : !r.CurveShaperAllZero ? "Der Curve Shaper steht nicht überall auf 0."
            : "";
        return why.Length == 0;
    }

    private bool Restore(Func<int> write, Func<ZenReadout, bool> isRestored, string what)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            emit($"Stelle zurück: {what}{(attempt > 1 ? " (zweiter Versuch)" : "")}");
            var status = write();
            emit($"  Status 0x{status:X8}");
            if (isRestored(Show("Nach dem Zurückstellen", port.Read()))) return true;
        }
        return false;
    }

    private ZenWriteStepResult Skip(ZenWriteStep step, string why)
    {
        emit("NICHT geschrieben: " + why);
        return new ZenWriteStepResult(step, false, false, false, false, "Nicht geschrieben: " + why);
    }

    private ZenWriteStepResult Finish(ZenWriteStep step, bool written, bool applied, bool restored)
    {
        var summary = !restored ? "ZURÜCKSTELLEN NICHT BESTÄTIGT. Siehe Hinweise unten."
            : written && applied ? "bestanden: gesetzt, zurückgelesen, zurückgestellt"
            : !written ? "Schreibbefehl vom Treiber oder der CPU abgelehnt; Ausgangszustand bestätigt"
            : "Schreibbefehl angenommen, Wert aber nicht wie erwartet zurückgelesen; Ausgangszustand bestätigt";
        emit("Ergebnis: " + summary);
        return new ZenWriteStepResult(step, true, written, applied, restored, summary);
    }

    private ZenReadout Show(string title, ZenReadout r)
    {
        emit(title + ":");
        foreach (var line in r.Describe().Skip(1)) emit("  " + line);
        return r;
    }
}
