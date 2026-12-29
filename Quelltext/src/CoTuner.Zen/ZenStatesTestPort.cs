using CoTuner.Core;
using ZenStates.Core.Hardware.Smu.Settings;
using ZenStates.Core.PawnIo;

namespace CoTuner.Zen;

/// <summary>
/// Einziger Schreibweg zu Curve Shaper und Taktgrenze, nur für den Schreibtest. Fester Umfang:
/// ein Curve-Shaper-Wert 0 -> -1 -> 0 und die Taktgrenze 5750 -> 5775 -> 5750 MHz, ohne Last.
/// Alles andere lehnt diese Klasse ab, unabhängig davon, was der Aufrufer verlangt.
/// Aufbau der Schreibbefehle wie in ZenStates-Core (SetCurveShaperMargin.cs, SetBoostLimitAllCore.cs).
/// </summary>
public sealed class ZenStatesTestPort : IZenTestPort, IDisposable
{
    public static bool IsShaperAllowed(int tier, int low) => tier == ZenWriteTest.TestTier && low is 0 or -1;

    public static bool IsBoostAllowed(int mhz) => mhz is 5750 or 5775;

    /// <summary>hoch (0) und mittel (0) in den oberen Bytes, niedrig in Bits 8 bis 15, Bit 7 gesetzt, Taktbereich in den unteren Bits.</summary>
    public static uint ShaperArgument(int tier, int low) => ((uint)unchecked((byte)(sbyte)low) << 8) | (1u << 7) | ((uint)tier & 0x7Fu);

    private readonly RyzenSmu _smu = ZenStatesReader.Open();

    public ZenReadout Read()
    {
        Thread.Sleep(20);
        return ZenStatesReader.ReadWith(_smu);
    }

    public int WriteShaperLow(int tier, int low)
    {
        if (!IsShaperAllowed(tier, low)) throw new GuardViolationException($"Curve Shaper: Taktbereich {tier}, Wert {low} liegt ausserhalb des Umfangs des Schreibtests.");
        var args = new uint[6];
        args[0] = ShaperArgument(tier, low);
        return _smu.SendRsmuCommand(new Zen5Settings().Rsmu.SMU_MSG_SetCurveShaperMargin, ref args);
    }

    public int WriteBoostLimit(int mhz)
    {
        if (!IsBoostAllowed(mhz)) throw new GuardViolationException($"Taktgrenze {mhz} MHz liegt ausserhalb des Umfangs des Schreibtests.");
        var args = new uint[6];
        args[0] = (uint)mhz & 0xfffff;
        return _smu.SendRsmuCommand(new Zen5Settings().Rsmu.SMU_MSG_SetBoostLimitFrequencyAllCores, ref args);
    }

    public void Dispose() => _smu.Dispose();
}
