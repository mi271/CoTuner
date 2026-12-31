using CoTuner.Core;
using ZenStates.Core.Hardware.Smu.Settings;

namespace CoTuner.Zen;

/// <summary>
/// Curve Shaper und Taktgrenze der echten CPU für den Suchlauf "tune" (Phasen 2 und 3). Die Schranke steht hier,
/// unabhängig von der Suchlogik: Curve Shaper nur von -50 bis 0, in den beiden unteren Taktbereichen bis +15, im Taktbereich Maximum bis +6, Taktgrenze nur vom Ausgangswert
/// des Laufs bis 200 MHz darüber, nie über 5950 MHz, in 25-MHz-Schritten (<see cref="PlatformConfig.IsBoostAllowed"/>). Je Taktbereich wird EIN Wert geführt und für alle drei Temperaturstufen gesetzt.
/// Jeder Zugriff öffnet das PawnIO-Modul und schließt es wieder; zwischen den Tests hält dieses Objekt nichts offen.
/// Ob ein Schreibvorgang gewirkt hat, entscheidet das Zurücklesen im Ablauf, nicht der Status.
/// </summary>
public sealed class ZenPlatformPort : IPlatformPort
{
    /// <summary>Höchster Wert im Taktbereich Maximum (Stabilisieren nach Absturz unter wechselnder Last); gleich <see cref="PlatformConfig.HardTopLiftCeiling"/>.</summary>
    public const int MaxTopLift = 6;

    public static bool IsShaperAllowed(int tier, int value) => tier is >= 0 and <= 4 && value >= -50 && value <= (tier <= 1 ? 15 : tier == 4 ? MaxTopLift : 0);

    /// <summary>Taktgrenze beim Start des Laufs; ohne sie wird nichts geschrieben.</summary>
    private int? _boostStartMHz;

    public void Anchor(PlatformSettings start) => _boostStartMHz = start.BoostLimitMHz;

    public static bool IsBoostAllowed(int mhz, int startMHz) => PlatformConfig.IsBoostAllowed(mhz, startMHz);

    /// <summary>Derselbe Wert für hohe, mittlere und niedrige Temperatur, Bit 7 gesetzt, Taktbereich in den unteren Bits.</summary>
    public static uint ShaperArgument(int tier, int value)
    {
        var b = (uint)unchecked((byte)(sbyte)value);
        return (b << 24) | (b << 16) | (b << 8) | (1u << 7) | ((uint)tier & 0x7Fu);
    }

    public List<string> WriteProblems { get; } = [];

    public PlatformSettings Read()
    {
        using var smu = ZenStatesReader.Open();
        return ToSettings(ZenStatesReader.ReadWith(smu));
    }

    public static PlatformSettings ToSettings(ZenReadout r)
    {
        if (r.BoostLimitMHz is not { } mhz) throw new ZenUnavailableException("Taktgrenze nicht lesbar.");
        if (!r.ShaperFormatRecognised) throw new ZenUnavailableException("Curve Shaper nicht lesbar oder nicht im erwarteten Format.");
        if (r.ShaperTiers.Any(t => t.Low != t.Medium || t.Medium != t.High))
            throw new ZenUnavailableException("Im Curve Shaper stehen je Temperaturstufe verschiedene Werte. Dieser Lauf führt je Taktbereich nur einen Wert und fasst so einen Zustand nicht an.");
        return new PlatformSettings((int)mhz, r.ShaperTiers.Select(t => t.Low).ToArray());
    }

    public void Write(PlatformSettings settings)
    {
        if (settings.Shaper.Length != 5) throw new GuardViolationException("Curve Shaper: erwartet werden fünf Taktbereiche.");
        if (_boostStartMHz is not { } boostStart) throw new GuardViolationException("Der Ausgangswert der Taktgrenze ist nicht festgelegt; es wurde nichts geschrieben.");
        if (!IsBoostAllowed(settings.BoostLimitMHz, boostStart)) throw new GuardViolationException($"Taktgrenze {settings.BoostLimitMHz} MHz ist nicht zulässig (Ausgangswert {boostStart} MHz); es wurde nichts geschrieben.");
        for (var tier = 0; tier < 5; tier++)
            if (!IsShaperAllowed(tier, settings.Shaper[tier]))
                throw new GuardViolationException($"Curve Shaper Taktbereich {tier}: Wert {settings.Shaper[tier]} ist nicht zulässig; es wurde nichts geschrieben.");

        using var smu = ZenStatesReader.Open();
        var current = ToSettings(ZenStatesReader.ReadWith(smu));
        var ids = new Zen5Settings().Rsmu;
        for (var tier = 0; tier < 5; tier++)
        {
            if (current.Shaper[tier] == settings.Shaper[tier]) continue;
            var args = new uint[6];
            args[0] = ShaperArgument(tier, settings.Shaper[tier]);
            var status = smu.SendRsmuCommand(ids.SMU_MSG_SetCurveShaperMargin, ref args);
            if (status != 0) WriteProblems.Add($"Curve Shaper Taktbereich {tier} auf {settings.Shaper[tier]}: Status 0x{status:X8}");
            Thread.Sleep(5);
        }
        if (current.BoostLimitMHz != settings.BoostLimitMHz)
        {
            var args = new uint[6];
            args[0] = (uint)settings.BoostLimitMHz & 0xfffff;
            var status = smu.SendRsmuCommand(ids.SMU_MSG_SetBoostLimitFrequencyAllCores, ref args);
            if (status != 0) WriteProblems.Add($"Taktgrenze auf {settings.BoostLimitMHz} MHz: Status 0x{status:X8}");
            Thread.Sleep(5);
        }
    }
}
