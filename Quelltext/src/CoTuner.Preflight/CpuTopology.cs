using System.Diagnostics;
using System.Runtime.Intrinsics.X86;

namespace CoTuner.Preflight;

/// <param name="CacheId">Kennung des L3-Cache, den der Prozessor teilt (APIC-ID ohne die Bits innerhalb des Cache); -1 = nicht lesbar.</param>
public sealed record LogicalCpu(int Index, int ApicId, int CoreId, int CacheId = -1);

/// <summary>
/// Liest je logischem Prozessor die APIC-ID über den CPUID-Befehl (Blatt 0x0B, sonst Blatt 1). Dazu bindet
/// sich der eigene Prozess nacheinander an jeden Prozessor und stellt danach die ursprüngliche Bindung
/// wieder her. Es wird nichts am System verändert, kein Treiber und kein Fremdprogramm benutzt.
/// DIESE DATEI startet keine Prozesse; sie verwendet System.Diagnostics nur für die eigene Prozessbindung.
/// </summary>
public static class CpuTopology
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public static IReadOnlyList<LogicalCpu> Read()
    {
        if (!X86Base.IsSupported) throw new PlatformNotSupportedException("CPUID ist auf dieser Plattform nicht verfügbar.");
        var count = Environment.ProcessorCount;
        if (count > 64) throw new PlatformNotSupportedException("Mehr als 64 logische Prozessoren werden nicht unterstützt.");
        using var self = Process.GetCurrentProcess();
        var original = self.ProcessorAffinity;
        var result = new List<LogicalCpu>();
        try
        {
            for (var cpu = 0; cpu < count; cpu++)
            {
                var mask = (nint)(1L << cpu);
                if ((original & mask) == 0) continue; // dem Prozess nicht zugeteilt
                self.ProcessorAffinity = mask;
                Thread.Sleep(1); // Wechsel auf den Zielprozessor abwarten
                var (apic, shift) = ReadApic();
                var cacheShift = ReadL3Shift();
                result.Add(new LogicalCpu(cpu, apic, apic >> shift, cacheShift < 0 ? -1 : apic >> cacheShift));
            }
        }
        finally
        {
            self.ProcessorAffinity = original;
        }
        // Gleiche APIC-IDs bedeuten, dass die Bindung nicht gewirkt hat. Dann ist das Ergebnis wertlos.
        if (result.Select(c => c.ApicId).Distinct().Count() != result.Count)
            throw new InvalidOperationException("Prozessbindung war nicht wirksam; die Zuordnung konnte nicht gelesen werden.");
        return result;
    }

    private static (int ApicId, int SmtShift) ReadApic()
    {
        var max = X86Base.CpuId(0, 0).Eax;
        if (max >= 0x0B)
        {
            var leaf = X86Base.CpuId(0x0B, 0);
            if (leaf.Ebx != 0) return (leaf.Edx, leaf.Eax & 0x1F);
        }
        return ((int)((uint)X86Base.CpuId(1, 0).Ebx >> 24), 0);
    }

    /// <summary>
    /// Anzahl der APIC-ID-Bits innerhalb eines L3-Cache (CPUID 0x8000001D, Cache der Ebene 3: Zahl der logischen Prozessoren,
    /// die ihn teilen, aufgerundet auf eine Zweierpotenz). Prozessoren mit gleicher APIC-ID oberhalb dieser Bits teilen den
    /// L3-Cache, liegen also im selben CCD. -1 = die CPU nennt keinen L3-Cache auf diesem Weg.
    /// </summary>
    private static int ReadL3Shift()
    {
        if ((uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax < 0x8000001D) return -1;
        for (var leaf = 0; leaf < 8; leaf++)
        {
            var eax = (uint)X86Base.CpuId(unchecked((int)0x8000001D), leaf).Eax;
            if ((eax & 0x1F) == 0) break;
            if (((eax >> 5) & 0x7) != 3) continue;
            var sharing = ((eax >> 14) & 0xFFF) + 1;
            var shift = 0;
            while ((1u << shift) < sharing) shift++;
            return shift;
        }
        return -1;
    }

    /// <summary>Hersteller, Familie, Modell und Name laut CPUID. Liest nur; braucht keine Prozessbindung.</summary>
    public static CoTuner.Core.CpuIdentity ReadIdentity()
    {
        if (!X86Base.IsSupported) throw new PlatformNotSupportedException("CPUID ist auf dieser Plattform nicht verfügbar.");
        static string Text(params int[] registers) => System.Text.Encoding.ASCII.GetString(registers.SelectMany(BitConverter.GetBytes).ToArray()).TrimEnd('\0');
        var zero = X86Base.CpuId(0, 0);
        var vendor = Text(zero.Ebx, zero.Edx, zero.Ecx);
        var eax = (uint)X86Base.CpuId(1, 0).Eax;
        var (baseFamily, baseModel) = ((int)((eax >> 8) & 0xF), (int)((eax >> 4) & 0xF));
        var family = baseFamily == 0xF ? baseFamily + (int)((eax >> 20) & 0xFF) : baseFamily;
        var model = baseFamily == 0xF ? ((int)((eax >> 16) & 0xF) << 4) | baseModel : baseModel;
        var name = "";
        if ((uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax >= 0x80000004)
            for (var leaf = 0x80000002; leaf <= 0x80000004; leaf++)
            {
                var r = X86Base.CpuId(unchecked((int)leaf), 0);
                name += Text(r.Eax, r.Ebx, r.Ecx, r.Edx);
            }
        return new CoTuner.Core.CpuIdentity(vendor, family, model, name.Replace("\0", "").Trim());
    }

    /// <summary>
    /// Aufbau des Prozessors (CCDs, Kerne je CCD, Threads je Kern) aus den APIC-IDs aller logischen Prozessoren.
    /// Null mit Begründung, wenn er sich nicht bestimmen lässt.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public static CoTuner.Core.CpuLayout? ReadLayout(out string? problem)
    {
        IReadOnlyList<LogicalCpu> cpus;
        try { cpus = Read(); }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { problem = ex.Message; return null; }
        if (cpus.Count != Environment.ProcessorCount) { problem = "Dem Programm sind nicht alle logischen Prozessoren zugeteilt."; return null; }
        if (cpus.Any(c => c.CacheId < 0)) { problem = "Die CPU nennt keinen L3-Cache (CPUID 0x8000001D)."; return null; }
        return CoTuner.Core.CpuLayout.FromLogical([.. cpus.OrderBy(c => c.Index).Select(c => (c.CoreId, c.CacheId))], out problem);
    }
}
