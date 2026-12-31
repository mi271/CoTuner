using CoTuner.Core;
using ZenStates.Core.Hardware.Smu.Settings;
using ZenStates.Core.PawnIo;

namespace CoTuner.Zen;

/// <summary>
/// Einziger Schreibweg zu Curve Shaper und Taktgrenze, nur für den Schreibtest. Fester Umfang:
/// ein Curve-Shaper-Wert 0 -> -1 -> 0 und die Taktgrenze vom zuerst gelesenen Wert 25 MHz hinauf und wieder zurück, ohne Last.
/// Alles andere lehnt diese Klasse ab, unabhängig davon, was der Aufrufer verlangt.
/// Aufbau der Schreibbefehle wie in ZenStates-Core (SetCurveShaperMargin.cs, SetBoostLimitAllCore.cs).
/// </summary>
public sealed class ZenStatesTestPort : IZenTestPort, IDisposable
{
    public static bool IsShaperAllowed(int tier, int low) => tier == ZenWriteTest.TestTier && low is 0 or -1;

    /// <summary>Erlaubt sind genau der Ausgangswert und der Wert 25 MHz darüber; der Ausgangswert muss plausibel sein.</summary>
    public static bool IsBoostAllowed(int mhz, int startMHz) =>
        PlatformConfig.IsBoostStartPlausible(startMHz) && (mhz == startMHz || mhz == startMHz + ZenWriteTest.BoostTestStepMHz) && PlatformConfig.IsBoostAllowed(mhz, startMHz);

    /// <summary>Taktgrenze beim ersten Lesen über dieses Objekt.</summary>
    private int? _boostStartMHz;

    /// <summary>hoch (0) und mittel (0) in den oberen Bytes, niedrig in Bits 8 bis 15, Bit 7 gesetzt, Taktbereich in den unteren Bits.</summary>
    public static uint ShaperArgument(int tier, int low) => ((uint)unchecked((byte)(sbyte)low) << 8) | (1u << 7) | ((uint)tier & 0x7Fu);

    private readonly RyzenSmu _smu = ZenStatesReader.Open();

    public ZenReadout Read()
    {
        Thread.Sleep(20);
        var readout = ZenStatesReader.ReadWith(_smu);
        if (_boostStartMHz is null && readout.BoostLimitMHz is { } mhz) _boostStartMHz = (int)mhz;
        return readout;
    }

    public int WriteShaperLow(int tier, int low)
    {
        if (!IsShaperAllowed(tier, low)) throw new GuardViolationException($"Curve Shaper: Taktbereich {tier}, Wert {low} liegt außerhalb des Umfangs des Schreibtests.");
        var args = new uint[6];
        args[0] = ShaperArgument(tier, low);
        return _smu.SendRsmuCommand(new Zen5Settings().Rsmu.SMU_MSG_SetCurveShaperMargin, ref args);
    }

    public int WriteBoostLimit(int mhz)
    {
        if (_boostStartMHz is not { } start || !IsBoostAllowed(mhz, start)) throw new GuardViolationException($"Taktgrenze {mhz} MHz liegt außerhalb des Umfangs des Schreibtests.");
        var args = new uint[6];
        args[0] = (uint)mhz & 0xfffff;
        return _smu.SendRsmuCommand(new Zen5Settings().Rsmu.SMU_MSG_SetBoostLimitFrequencyAllCores, ref args);
    }

    public void Dispose() => _smu.Dispose();
}
