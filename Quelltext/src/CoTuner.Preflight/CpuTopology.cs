using System.Diagnostics;
using System.Runtime.Intrinsics.X86;

namespace CoTuner.Preflight;

public sealed record LogicalCpu(int Index, int ApicId, int CoreId);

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
                result.Add(new LogicalCpu(cpu, apic, apic >> shift));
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
}
