using System.Globalization;
using System.Text.Json;
using CoTuner.Core;

namespace CoTuner.Preflight;

/// <summary>
/// Anzeige eines laufenden Suchlaufs. Der Lauf meldet hier, was gerade geschieht; was daraus am Bildschirm wird,
/// entscheidet die Oberfläche. Das vollständige Protokoll geht unabhängig davon als Text in die Dateien des Laufs.
/// Jede Umsetzung muss Fehler der Anzeige selbst abfangen: Die Anzeige darf einen Lauf nie beenden.
/// </summary>
public interface IRunView
{
    /// <summary>Abschnitt des Laufs, zum Beispiel "Vorlauf: Kernzuordnung" oder "Phase 1: Curve Optimizer".</summary>
    void Stage(string title);
    void TestStarted(TrialSpec trial, string description, int totalSeconds);
    /// <summary>Testteil: Aufwärmen, Lastwechsel, Leerlauf oder Volllast.</summary>
    void Part(string part);
    void Sample(SensorSample sample);
    /// <summary>
    /// Kerne, auf denen das Programm in diesem Augenblick Last laufen lässt (leer = Pause oder Leerlauf). Gemeldet wird die
    /// laufende Laststufe, nicht ein Messwert: Hintergrundlast und kurze Messlücken ändern daran nichts.
    /// </summary>
    void Loaded(IReadOnlyCollection<int> cores) { }
    /// <summary>
    /// Das Suchverfahren hat einen Fehler einem Kern zugeordnet (auch nach einem Einfrieren, beim Fortsetzen): Dieser Kern hat
    /// den Wert nicht bestanden. Fehler ohne eindeutigen Kern werden hier nicht gemeldet.
    /// </summary>
    void CoreFailed(int core, int value) { }
    void TestFinished(TrialSpec trial, Observation observation);
    /// <summary>Entscheidung oder Ereignis des Suchverfahrens in einem Satz.</summary>
    void Message(string text, Tone tone);
    /// <summary>Stand der CO-Suche nach jedem gespeicherten Schritt.</summary>
    void CoState(TunerState state);
    /// <summary>Stand der Phasen 2 und 3 nach jedem gespeicherten Schritt.</summary>
    void PlatformState(PlatformState state);
}

/// <summary>Speichert wie der umhüllte Speicher und zeigt der Anzeige danach den gespeicherten Stand.</summary>
public sealed class ViewingCheckpointStore(ICheckpointStore inner, IRunView view) : ICheckpointStore
{
    public TunerState? Load() => inner.Load();
    public void Save(TunerState state)
    {
        inner.Save(state);
        try { view.CoState(state); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* Anzeige darf den Lauf nie stören */ }
    }
}

public sealed class ViewingPlatformStore(IStateStore<PlatformState> inner, IRunView view) : IStateStore<PlatformState>
{
    public PlatformState? Load() => inner.Load();
    public void Save(PlatformState state)
    {
        inner.Save(state);
        try { view.PlatformState(state); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* Anzeige darf den Lauf nie stören */ }
    }
}

/// <summary>Ruft die Anzeige so auf, dass ein Fehler darin den Lauf nie beendet.</summary>
public static class RunViewCalls
{
    public static void Safe(this IRunView? view, Action<IRunView> call)
    {
        if (view is null) return;
        try { call(view); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* Anzeige darf den Lauf nie stören */ }
    }
}

/// <summary>
/// Reicht jedes Ereignis unverändert an das Ereignisprotokoll weiter und meldet die Entscheidungen des Suchverfahrens
/// zusätzlich der Anzeige. Die Texte entstehen aus den Feldern des Ereignisses, nicht aus der Textausgabe.
/// </summary>
public sealed class ViewingEventLog(IEventLog inner, IRunView view) : IEventLog
{
    public void Write(string type, object data)
    {
        inner.Write(type, data);
        try
        {
            if (type == "candidate_failed" && JsonSerializer.SerializeToElement(data, Json.Options) is { ValueKind: JsonValueKind.Object } failed
                && failed.TryGetProperty("core", out var failedCore) && failedCore.TryGetInt32(out var core)
                && failed.TryGetProperty("value", out var failedValue) && failedValue.TryGetInt32(out var value))
                view.CoreFailed(core, value);
            if (Describe(type, data) is { } message) view.Message(message.Text, message.Tone);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Anzeige darf den Lauf nie stören */ }
    }

    public static (string Text, Tone Tone)? Describe(string type, object data)
    {
        JsonElement d;
        try { d = JsonSerializer.SerializeToElement(data, Json.Options); }
        catch (NotSupportedException) { return null; }
        string S(string name) => d.ValueKind == JsonValueKind.Object && d.TryGetProperty(name, out var v) ? Text(v) : "";
        // Liste von Kernen, auch wenn das Ereignis je Kern ein Objekt mit weiteren Feldern führt.
        string Cores(string name) => d.ValueKind == JsonValueKind.Object && d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? string.Join(", ", v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("core", out var c) ? Text(c) : Text(e)))
            : S(name);
        return Clean(type switch
        {
            "candidate_failed" => ($"Kern {S("core")}: {S("value")} nicht bestanden, zurück auf {S("fallback")}", Tone.Warn),
            "core_parked" => ($"Kern {S("core")} ist fertig: {S("reason")}", Tone.Strong),
            "descent_stopped_no_gain" => ($"Kein Taktgewinn mehr: Kern {Cores("cores")} sinkt nicht weiter", Tone.Strong),
            "no_gain_reopened" => ($"Kern {S("cores")} sucht wieder: fehlender Taktgewinn beendet die Suche nicht mehr", Tone.Strong),
            "finished_early" => ("CO-Suche auf Wunsch vorzeitig abgeschlossen", Tone.Strong),
            "isolation_started" => ($"Fehler ohne eindeutigen Kern: Auslöser wird gesucht unter Kern {S("suspects")}", Tone.Warn),
            "final_relaxed" => ($"Schlussprüfung nicht bestanden: Kern {S("cores")} geht einen Punkt zurück", Tone.Warn),
            "start_crash_inconclusive" => ($"Absturz vor Testbeginn (Test {S("trial")}): kein Ergebnis, Test wird wiederholt", Tone.Warn),
            "timeout_inconclusive" => ($"Test ohne klares Ergebnis: {S("action")}", Tone.Warn),
            "halted" or "platform_halted" => ($"Der Lauf hält an: {S("detail")}", Tone.Bad),
            "paused" or "platform_paused" => ($"Unterbrochen ohne Stabilitätsergebnis: {S("detail")}", Tone.Warn),
            "done" => ("CO-Suche abgeschlossen: CO je Kern gefunden", Tone.Good),
            "idle_relief" => ($"Einfrieren im Leerlauf: untere Taktbereiche des Curve Shaper angehoben ({S("shaper")})", Tone.Warn),
            "idle_raise_refused" => ("Curve-Shaper-Anhebung von der CPU nicht angenommen: stattdessen CO einen Punkt zurück", Tone.Warn),
            "baseline_relaxed" => null,
            "idle_co_relief" => ("Einfrieren im Leerlauf: alle CO-Werte einen Punkt zurück", Tone.Warn),
            "shaper_region_closed" => ($"Curve Shaper, Taktbereich {S("region")}: fertig bei {S("value")} ({S("reason")})", Tone.Strong),
            "boost_closed" => ($"Taktgrenze: fertig bei {S("limit")} MHz ({S("reason")})", Tone.Strong),
            "platform_phase" => ($"Weiter mit Abschnitt {S("phase")}", Tone.None),
            "platform_trial_finished" when S("decision").Length > 0 => (S("decision"), Tone.None),
            _ => null,
        });
    }

    private static (string Text, Tone Tone)? Clean((string Text, Tone Tone)? message) =>
        message is { } m ? (SingleLine(m.Text), m.Tone) : null;

    /// <summary>Macht aus beliebigem Text genau eine Zeile: Zeilenumbrüche und andere Steuerzeichen werden zu einem Leerzeichen.</summary>
    public static string SingleLine(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var space = false;
        foreach (var ch in text)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) sb.Append(' ');
            space = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string Text(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(Text)),
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.Number => v.TryGetInt64(out var i) ? i.ToString(CultureInfo.InvariantCulture) : v.GetDouble().ToString("0.#", CultureInfo.InvariantCulture),
        JsonValueKind.Object => string.Join(", ", v.EnumerateObject().Select(p => p.Name + " " + Text(p.Value))),
        _ => v.ToString(),
    };
}
