// ---------------------------------------------------------------
//  Suppressors for everyone
//
//  Adjusts the values of ALL suppressors at once - including those
//  that other mods (WTT-Armory & co.) only bring along later.
//  One mode per value: aus (original), Wert (set fixed),
//  Plus (original + number), Prozent (original x (1 + number/100)).
//
//  "Original" = the value the suppressor would have without this mod
//  - including changes by other mods (e.g. SVM halves
//  the weight). Only BetterSuppressors' fixed numbers are
//  reverted: it runs with priority 1000, i.e. BEFORE
//  WTT-Armory & co. (100002) create their suppressors as copies of
//  base game suppressors - without the revert these
//  copies inherit its numbers, and Plus/Prozent would compute on top.
//
//  Timing:
//    a. VorBS (IOnLoad, priority 999): back up values.
//       NachBS (priority 1001): immediately revert what BetterSuppressors
//       changed in its six values.
//    b. BeimStart  (IOnLoad, int.MaxValue = last): apply.
//    c. Nachziehen (IHttpListener, once on the first request):
//       everything that was added after startup.
//  The original is recorded on first apply and afterwards
//  always computed from there - Plus/Prozent never apply twice.
//
//  Settings: config.json next to this DLL. If missing, as
//  before the config.json of BetterSuppressors, then
//  schalldaempfer.json, then the built-in defaults are read
//  (all six values in mode "Wert") and a config.json is created
//  from them once - the numbers stay the same.
// ---------------------------------------------------------------
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers.Http;
using SPTarkov.Common.Models.Logging;

using Pfad = System.IO.Path;

namespace SchalldaempferFuerAlle;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.kaan.schalldaempferfueralle";
    public string Name { get; init; } = "Schalldaempfer fuer alle";
    public string Author { get; init; } = "Kaan";
    public List<string>? Contributors { get; init; } = new();
    public SemanticVersioning.Version Version { get; init; } = new(2, 0, 0);
    public SemanticVersioning.Range SptVersion { get; init; } = new("~5.0.0");
    public bool HasPrepatcher { get; init; } = false;
    public List<string>? Incompatibilities { get; init; } = new();
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; } = new();
    public string? Url { get; init; } = "";
    public string License { get; init; } = "MIT";
}

public enum Modus { Aus, Wert, Plus, Prozent }

/// <summary>Description of an adjustable suppressor value.</summary>
public sealed record Parameter(
    string Name,                    // Key in config.json
    string[] Aliase,                // other allowed keys
    Func<TemplateItemProperties, double?> Lesen,
    Action<TemplateItemProperties, double> Schreiben,
    double Neutral,                 // value if a template doesn't have it
    bool Ganzzahl,                  // an int field in the game -> round
    double StdMin, double StdMax,   // suggested limits
    double HartMin, double HartMax, // above/below this it breaks
    string De, string En);

/// <summary>Setting for one value, as it comes from the file.</summary>
public sealed class Regel
{
    public Modus Modus = Modus.Aus;
    public double Zahl;
    public double Min, Max;
}

public sealed class Einstellungen
{
    public Regel[] Regeln = new Regel[Arbeit.Werte.Length];
    public HashSet<string> Ausnahmen = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> NurDiese = new(StringComparer.OrdinalIgnoreCase);
    public string Quelle = "";
}

public static class Arbeit
{
    // Base class "Silencer" - all suppressor templates hang off it.
    public const string SchalldaempferBasis = "550aa4cd4bdc2dd8348b456c";

    private const string Kopf = "[Schalldaempfer fuer alle] ";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // Effect in the game verified on the client (Assembly-CSharp, EFT.InventoryLogic):
    //  - Ergonomics, Recoil, Accuracy, Velocity: Weapon sums the values
    //    of all attachments (percentage points, Weapon.RecoilDelta /
    //    CenterOfImpactDelta / VelocityDelta).
    //  - DurabilityBurn, HeatFactor, CoolFactor: Weapon multiplies the
    //    factors of all attachments (GetDurabilityLossOnShot,
    //    GetShotOverheat, GetCurrentOverheat). 1 = neutral.
    //  - Accuracy and Loudness are int fields in the client (ModTemplate).
    //  - Loudness is only displayed by the client; SAIN adds it onto the
    //    bots' hearing range (BaseAudibleRange + Loudness).
    public static readonly Parameter[] Werte =
    {
        new("Ergonomics", Array.Empty<string>(),
            p => p.Ergonomics, (p, v) => p.Ergonomics = v, 0, false,
            -50, 50, double.NegativeInfinity, double.PositiveInfinity,
            "Ergonomie-Punkte der Waffe. Hoeher = besser. Original im Grundspiel -30 bis -2.",
            "Weapon ergonomics points. Higher = better. Base-game originals -30 to -2."),
        new("Recoil", Array.Empty<string>(),
            p => p.Recoil, (p, v) => p.Recoil = v, 0, false,
            -50, 50, -100, double.PositiveInfinity,
            "Rueckstoss in Prozent. Niedriger (negativer) = weniger Rueckstoss. Original im Grundspiel -15 bis -1. Nie unter -100.",
            "Recoil in percent. Lower (more negative) = less recoil. Base-game originals -15 to -1. Never below -100."),
        new("Accuracy", Array.Empty<string>(),
            p => p.Accuracy, (p, v) => p.Accuracy = v, 0, true,
            -50, 50, double.NegativeInfinity, double.PositiveInfinity,
            "Genauigkeit in Prozent. Hoeher = genauer. Ganze Zahl (wird gerundet). Original im Grundspiel -5 bis +1.",
            "Accuracy in percent. Higher = more accurate. Whole number (rounded). Base-game originals -5 to +1."),
        new("Velocity", Array.Empty<string>(),
            p => p.Velocity, (p, v) => p.Velocity = v, 0, false,
            -50, 50, -90, double.PositiveInfinity,
            "Muendungsgeschwindigkeit in Prozent. Hoeher = schnellere Kugel (mehr Reichweite, kann Unterschallmunition ueberschallschnell machen). Original im Grundspiel 0,2 bis 1,2.",
            "Muzzle velocity in percent. Higher = faster bullet (more range, can push subsonic ammo past the speed of sound). Base-game originals 0.2 to 1.2."),
        new("Loudness", Array.Empty<string>(),
            p => p.Loudness, (p, v) => p.Loudness = v, 0, true,
            -100, 100, double.NegativeInfinity, double.PositiveInfinity,
            "Lautstaerke. Niedriger = leiser. Wirkt mit SAIN auf die Hoerweite der Bots (in Metern dazugerechnet). Ganze Zahl. Original im Grundspiel -39 bis 0.",
            "Loudness. Lower = quieter. With SAIN it changes how far bots hear the shot (added in meters). Whole number. Base-game originals -39 to 0."),
        new("DurabilityBurn", new[] { "DurabilityBurnModificator" },
            p => p.DurabilityBurnModificator, (p, v) => p.DurabilityBurnModificator = v, 1, false,
            0, 10, 0, double.PositiveInfinity,
            "Faktor fuer den Verschleiss der Waffe je Schuss. 1 = neutral, niedriger = weniger Verschleiss. Original im Grundspiel 1,2 bis 2,15.",
            "Factor for weapon wear per shot. 1 = neutral, lower = less wear. Base-game originals 1.2 to 2.15."),
        new("HeatFactor", Array.Empty<string>(),
            p => p.HeatFactor, (p, v) => p.HeatFactor = v, 1, false,
            0, 10, 0, double.PositiveInfinity,
            "Faktor fuer die Erhitzung je Schuss. 1 = neutral, niedriger = Waffe wird langsamer heiss. Original im Grundspiel 1,05 bis 1,34.",
            "Factor for heat per shot. 1 = neutral, lower = weapon heats up more slowly. Base-game originals 1.05 to 1.34."),
        new("CoolFactor", Array.Empty<string>(),
            p => p.CoolFactor, (p, v) => p.CoolFactor = v, 1, false,
            0, 10, 0, double.PositiveInfinity,
            "Faktor fuer das Abkuehlen. 1 = neutral, HOEHER = kuehlt schneller ab (unter 1 = langsamer!). Original im Grundspiel 1,0 bis 1,2.",
            "Factor for cooling down. 1 = neutral, HIGHER = cools faster (below 1 = slower!). Base-game originals 1.0 to 1.2."),
        new("Weight", Array.Empty<string>(),
            p => p.Weight, (p, v) => p.Weight = v, 0, false,
            0, 5, 0, double.PositiveInfinity,
            "Gewicht in kg. Niedriger = leichter (Waffe und Inventar). Original im Grundspiel 0,13 bis 1,1.",
            "Weight in kg. Lower = lighter (weapon and inventory). Base-game originals 0.13 to 1.1."),
    };

    // Default without any file = previous behaviour (values as BetterSuppressors).
    private static readonly Dictionary<string, double> AltStandard = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ergonomics"] = 0.0, ["DurabilityBurn"] = 1.0, ["HeatFactor"] = 0.90,
        ["CoolFactor"] = 0.92, ["Accuracy"] = 6.0, ["Velocity"] = 6.0,
    };

    private static readonly JsonDocumentOptions Leseweise = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    // BetterSuppressors' TypePriority (checked in BetterSuppressors.dll 1.0.0)
    public const int BsPrioritaet = 1000;

    // The six values that BetterSuppressors sets to fixed numbers.
    private static readonly HashSet<string> BsWerte = new(StringComparer.OrdinalIgnoreCase)
    { "Ergonomics", "DurabilityBurn", "HeatFactor", "CoolFactor", "Accuracy", "Velocity" };

    // Snapshot before BetterSuppressors and the recorded
    // originals (template ID -> value per parameter).
    private static readonly Dictionary<string, double?[]> VorBs = new();
    private static readonly Dictionary<string, double?[]> Originale = new();

    // What BetterSuppressors had changed and was reverted.
    public static readonly int[] BsZurueck = new int[Werte.Length];
    public static int BsVorlagen;
    private static readonly object Sperre = new();
    private static Einstellungen? _einstellungen;

    // ------------------------------------------------------------
    //  Back up originals
    // ------------------------------------------------------------

    private static IEnumerable<(string id, TemplateItemProperties eig)> Schalldaempfer(TemplateTable vorlagen)
    {
        foreach (var (id, vorlage) in vorlagen.Items)
        {
            if (vorlage.Parent != SchalldaempferBasis) continue;
            if (vorlage.Type != "Item") continue;
            if (vorlage.Properties is null) continue;
            yield return (id.ToString(), vorlage.Properties);
        }
    }

    private static double?[] Lesen(TemplateItemProperties eig)
    {
        var w = new double?[Werte.Length];
        for (int i = 0; i < Werte.Length; i++) w[i] = Werte[i].Lesen(eig);
        return w;
    }

    /// <summary>Point VorBS: back up the values of all suppressors.</summary>
    public static void VorBsSichern(TemplateTable vorlagen)
    {
        lock (Sperre)
        {
            foreach (var (id, eig) in Schalldaempfer(vorlagen))
                VorBs[id] = Lesen(eig);
        }
    }

    /// <summary>Point NachBS: reset what BetterSuppressors changed in its six
    /// values to the state before.</summary>
    public static void BsZuruecknehmen(TemplateTable vorlagen)
    {
        lock (Sperre)
        {
            foreach (var (id, eig) in Schalldaempfer(vorlagen))
            {
                if (!VorBs.TryGetValue(id, out var vor)) continue;
                bool geaendert = false;
                for (int i = 0; i < Werte.Length; i++)
                {
                    var p = Werte[i];
                    if (!BsWerte.Contains(p.Name)) continue;
                    var jetzt = p.Lesen(eig);
                    if (jetzt == vor[i] || vor[i] is not { } alt) continue;
                    p.Schreiben(eig, alt);
                    BsZurueck[i]++;
                    geaendert = true;
                }
                if (geaendert) BsVorlagen++;
            }
            VorBs.Clear();
        }
    }

    /// <summary>Records a suppressor's original on the first
    /// apply; later it is always computed from there.</summary>
    private static double?[] Original(string id, TemplateItemProperties eig)
    {
        if (!Originale.TryGetValue(id, out var o))
            Originale[id] = o = Lesen(eig);
        return o;
    }

    // ------------------------------------------------------------
    //  Read settings
    // ------------------------------------------------------------

    public static bool BetterSuppressorsDa =>
        File.Exists(Pfad.Combine(EigenerOrdner, "..", "BetterSuppressors", "BetterSuppressors.dll"));

    private static string EigenerOrdner =>
        Pfad.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location) ?? ".";

    public static Einstellungen Einstellungen(ISptLogger<BeimStart>? logger)
    {
        lock (Sperre)
        {
            return _einstellungen ??= EinstellungenLesen(logger);
        }
    }

    private static Einstellungen EinstellungenLesen(ISptLogger<BeimStart>? logger)
    {
        var neu = Pfad.Combine(EigenerOrdner, "config.json");
        bool neuKaputt = false;

        if (File.Exists(neu))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(neu), Leseweise);
                var e = AusJson(doc.RootElement, "config.json", logger);
                if (e is not null) return e;
                logger?.Error(Kopf + "config.json is empty or not a JSON object.");
            }
            catch (Exception ex)
            {
                logger?.Error(Kopf + "config.json unreadable: " + ex.Message);
            }
            // Deliberately loud and without overwriting the file: continue with
            // the old way, so that at least the previous values apply.
            neuKaputt = true;
            logger?.Error(Kopf + "config.json is NOT used - the old sources apply (see below). Check the file (dot as decimal separator, commas, quotation marks).");
        }

        var alt = AltLesen(logger, out bool altLesbar);
        if (!neuKaputt && altLesbar)
            Anlegen(neu, alt, logger);
        return alt;
    }

    /// <summary>Previous way: BetterSuppressors config.json, then
    /// schalldaempfer.json, then built-in defaults.</summary>
    private static Einstellungen AltLesen(ISptLogger<BeimStart>? logger, out bool lesbar)
    {
        var geteilt = Pfad.GetFullPath(Pfad.Combine(EigenerOrdner, "..", "BetterSuppressors", "config.json"));
        var eigen = Pfad.Combine(EigenerOrdner, "schalldaempfer.json");
        lesbar = true;

        foreach (var (pfad, name) in new[]
                 {
                     (geteilt, "BetterSuppressors' config.json"),
                     (eigen, "schalldaempfer.json")
                 })
        {
            if (!File.Exists(pfad)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(pfad), Leseweise);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return AltesFormat(null, name + " was empty - built-in defaults");
                // A schalldaempfer.json may already use the new format.
                var e = AusJson(doc.RootElement, name, logger);
                if (e is not null) return e;
            }
            catch (Exception ex)
            {
                lesbar = false;
                logger?.Error(Kopf + name + " unreadable (" + ex.Message + ") - built-in defaults");
                return AltesFormat(null, name + " unreadable - built-in defaults");
            }
        }

        return AltesFormat(null, "built-in defaults (no file found)");
    }

    /// <summary>Old, flat format: six numbers, all in mode "Wert".</summary>
    private static Einstellungen AltesFormat(JsonElement? wurzel, string quelle)
    {
        var e = new Einstellungen { Quelle = quelle };
        for (int i = 0; i < Werte.Length; i++)
        {
            var p = Werte[i];
            var r = new Regel { Min = p.StdMin, Max = p.StdMax };
            if (AltStandard.TryGetValue(p.Name, out var std))
            {
                r.Modus = Modus.Wert;
                r.Zahl = std;
                if (wurzel is { } w && Feld(w, p.Name, p.Aliase) is { } f && Zahl(f) is { } z)
                    r.Zahl = z;
                // Limits so wide that the old value passes through unchanged.
                r.Min = Math.Min(r.Min, r.Zahl);
                r.Max = Math.Max(r.Max, r.Zahl);
            }
            e.Regeln[i] = r;
        }
        return e;
    }

    /// <summary>Reads new or old format. null = no object.</summary>
    private static Einstellungen? AusJson(JsonElement wurzel, string name, ISptLogger<BeimStart>? logger)
    {
        if (wurzel.ValueKind != JsonValueKind.Object) return null;

        var parameter = Feld(wurzel, "Parameter", new[] { "Parameters" });
        if (parameter is not { ValueKind: JsonValueKind.Object })
            return AltesFormat(wurzel, name);   // flat format like BetterSuppressors

        var e = new Einstellungen { Quelle = name };
        for (int i = 0; i < Werte.Length; i++)
        {
            var p = Werte[i];
            var r = new Regel { Min = p.StdMin, Max = p.StdMax };
            e.Regeln[i] = r;

            if (Feld(parameter.Value, p.Name, p.Aliase) is not { ValueKind: JsonValueKind.Object } block)
                continue;   // not listed = off

            var modusText = (Feld(block, "Modus", new[] { "Mode" }) is { ValueKind: JsonValueKind.String } m
                ? m.GetString() : "aus") ?? "aus";
            switch (modusText.Trim().ToLowerInvariant())
            {
                case "aus": case "off": case "": r.Modus = Modus.Aus; break;
                case "wert": case "set": case "value": r.Modus = Modus.Wert; break;
                case "plus": case "add": r.Modus = Modus.Plus; break;
                case "prozent": case "percent": case "%": r.Modus = Modus.Prozent; break;
                default:
                    logger?.Error(Kopf + $"{name}: {p.Name} has the unknown mode \"{modusText}\" - stays off. Allowed: aus, Wert, Plus, Prozent.");
                    r.Modus = Modus.Aus;
                    break;
            }

            var zahlFeld = Feld(block, "Zahl", new[] { "Value", "Wert" });
            if (zahlFeld is { } zf && Zahl(zf) is { } z) r.Zahl = z;
            else if (r.Modus != Modus.Aus)
            {
                logger?.Error(Kopf + $"{name}: {p.Name} has no valid \"Zahl\" - stays off.");
                r.Modus = Modus.Aus;
            }

            if (Feld(block, "Min", Array.Empty<string>()) is { } mi && Zahl(mi) is { } min) r.Min = min;
            if (Feld(block, "Max", Array.Empty<string>()) is { } ma && Zahl(ma) is { } max) r.Max = max;
            if (r.Min > r.Max)
            {
                logger?.Warning(Kopf + $"{name}: {p.Name} Min is greater than Max - swapped.");
                (r.Min, r.Max) = (r.Max, r.Min);
            }
            if (r.Min < p.HartMin)
            {
                logger?.Warning(Kopf + $"{name}: {p.Name} Min {F(r.Min)} is not possible, the game needs at least {F(p.HartMin)}.");
                r.Min = p.HartMin;
            }
            if (r.Max > p.HartMax) r.Max = p.HartMax;
        }

        // Report unknown keys (typos should be noticed).
        foreach (var feld in parameter.Value.EnumerateObject())
        {
            if (feld.Name.StartsWith('_')) continue;
            bool bekannt = Werte.Any(p => string.Equals(p.Name, feld.Name, StringComparison.OrdinalIgnoreCase)
                                          || p.Aliase.Any(a => string.Equals(a, feld.Name, StringComparison.OrdinalIgnoreCase)));
            if (!bekannt)
                logger?.Warning(Kopf + $"{name}: unknown value \"{feld.Name}\" is ignored. Known: {string.Join(", ", Werte.Select(p => p.Name))}.");
        }

        Liste(wurzel, "Ausnahmen", new[] { "Exclude", "Exceptions" }, e.Ausnahmen);
        Liste(wurzel, "NurDiese", new[] { "OnlyThese", "Only" }, e.NurDiese);
        return e;
    }

    private static JsonElement? Feld(JsonElement obj, string name, string[] aliase)
    {
        foreach (var f in obj.EnumerateObject())
        {
            if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) return f.Value;
            foreach (var a in aliase)
                if (string.Equals(f.Name, a, StringComparison.OrdinalIgnoreCase)) return f.Value;
        }
        return null;
    }

    private static double? Zahl(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.String when double.TryParse(e.GetString(), NumberStyles.Float, Inv, out var d) => d,
        _ => null
    };

    private static void Liste(JsonElement wurzel, string name, string[] aliase, HashSet<string> ziel)
    {
        if (Feld(wurzel, name, aliase) is not { ValueKind: JsonValueKind.Array } arr) return;
        foreach (var x in arr.EnumerateArray())
            if (x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                ziel.Add(x.GetString()!.Trim());
    }

    // ------------------------------------------------------------
    //  Create config.json (one-time takeover of the old values)
    // ------------------------------------------------------------

    private static string F(double d) => d.ToString("0.####", Inv);

    private static readonly JsonSerializerOptions Schreibweise = new()
    { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string J(string s) => JsonSerializer.Serialize(s, Schreibweise);

    private static string ModusName(Modus m) => m switch
    {
        Modus.Wert => "Wert", Modus.Plus => "Plus", Modus.Prozent => "Prozent", _ => "aus"
    };

    private static void Anlegen(string pfad, Einstellungen e, ISptLogger<BeimStart>? logger)
    {
        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append("  \"_Anleitung\": [\n");
        sb.Append("    \"Gilt fuer ALLE Schalldaempfer gleichzeitig, auch fuer die aus anderen Mods (z. B. WTT-Armory). Aenderungen wirken beim naechsten Serverstart.\",\n");
        sb.Append("    \"Modus je Wert: aus = Originalwert | Wert = Zahl fest setzen | Plus = Original + Zahl | Prozent = Original x (1 + Zahl/100).\",\n");
        sb.Append("    \"Prozent rechnet mit dem Vorzeichen des Originals: Ergonomie -20 und Prozent -50 ergibt -10, Rueckstoss -6 und Prozent 50 ergibt -9.\",\n");
        sb.Append("    \"Original = der Wert ohne diese Mod, samt Aenderungen anderer Mods (z. B. SVM-Gewicht). Feste Zahlen von BetterSuppressors werden zurueckgenommen.\",\n");
        sb.Append("    \"Min und Max begrenzen das Ergebnis. Dezimalzahlen mit Punkt schreiben (0.9, nicht 0,9).\",\n");
        sb.Append("    \"Ausnahmen: Template-IDs, die ihre Originalwerte behalten. NurDiese: wenn nicht leer, werden NUR diese IDs angepasst.\"\n");
        sb.Append("  ],\n");
        sb.Append("  \"_Guide\": [\n");
        sb.Append("    \"Applies to ALL suppressors at once, including those added by other mods (e.g. WTT-Armory). Changes take effect on the next server start.\",\n");
        sb.Append("    \"Mode per value: aus = original value | Wert = set to Zahl | Plus = original + Zahl | Prozent = original x (1 + Zahl/100). English names work too: off, set, add, percent.\",\n");
        sb.Append("    \"Prozent keeps the sign of the original: ergonomics -20 with Prozent -50 gives -10, recoil -6 with Prozent 50 gives -9.\",\n");
        sb.Append("    \"Original = the value without this mod, including changes by other mods (e.g. SVM weight). Fixed numbers set by BetterSuppressors are undone.\",\n");
        sb.Append("    \"Min and Max clamp the result. Use a dot for decimals (0.9, not 0,9).\",\n");
        sb.Append("    \"Ausnahmen (exclude): template IDs that keep their original values. NurDiese (only these): if not empty, ONLY these IDs are changed.\"\n");
        sb.Append("  ],\n\n");
        sb.Append("  \"Parameter\": {\n");
        for (int i = 0; i < Werte.Length; i++)
        {
            var p = Werte[i];
            var r = e.Regeln[i];
            sb.Append($"    {J(p.Name)}: {{\n");
            sb.Append($"      \"Modus\": {J(ModusName(r.Modus))}, \"Zahl\": {F(r.Zahl)}, \"Min\": {F(r.Min)}, \"Max\": {F(r.Max)},\n");
            sb.Append($"      \"_de\": {J(p.De)},\n");
            sb.Append($"      \"_en\": {J(p.En)}\n");
            sb.Append(i < Werte.Length - 1 ? "    },\n" : "    }\n");
        }
        sb.Append("  },\n\n");
        sb.Append("  \"Ausnahmen\": [],\n");
        sb.Append("  \"NurDiese\": []\n");
        sb.Append("}\n");

        try
        {
            File.WriteAllText(pfad, sb.ToString(), new UTF8Encoding(false));
            logger?.Success(Kopf + $"config.json created, values taken from: {e.Quelle}. From now on only this file counts.");
        }
        catch (Exception ex)
        {
            logger?.Warning(Kopf + "config.json could not be created (" + ex.Message + ") - the values read still apply.");
        }
    }

    // ------------------------------------------------------------
    //  Apply
    // ------------------------------------------------------------

    public static double? Ergebnis(Parameter p, Regel r, double? original)
    {
        if (r.Modus == Modus.Aus) return original;
        double basis = original ?? p.Neutral;
        double neu = r.Modus switch
        {
            Modus.Wert => r.Zahl,
            Modus.Plus => basis + r.Zahl,
            Modus.Prozent => basis * (1.0 + r.Zahl / 100.0),
            _ => basis
        };
        neu = Math.Clamp(neu, r.Min, r.Max);
        if (p.Ganzzahl)
        {
            neu = Math.Round(neu, MidpointRounding.AwayFromZero);
            // Rounded, not beyond a fractional limit.
            if (neu < r.Min) neu = Math.Ceiling(r.Min);
            if (neu > r.Max) neu = Math.Floor(r.Max);
        }
        else
        {
            neu = Math.Round(neu, 4);   // no 0.30000000000000004
        }
        return neu;
    }

    public sealed class Bericht
    {
        public int Gesamt, Bearbeitet, Uebersprungen, Geaendert;
        public double[] VorMin = new double[Werte.Length], VorMax = new double[Werte.Length];
        public double[] NachMin = new double[Werte.Length], NachMax = new double[Werte.Length];
        public Bericht()
        {
            Array.Fill(VorMin, double.PositiveInfinity); Array.Fill(VorMax, double.NegativeInfinity);
            Array.Fill(NachMin, double.PositiveInfinity); Array.Fill(NachMax, double.NegativeInfinity);
        }
    }

    /// <summary>Sets the values on every suppressor template, always from
    /// the backed-up original. erledigt: templates that have been
    /// processed before (is added to).</summary>
    public static Bericht Anwenden(TemplateTable vorlagen, Einstellungen e, HashSet<string> erledigt)
    {
        var b = new Bericht();

        lock (Sperre)
        {
            foreach (var (id, eig) in Schalldaempfer(vorlagen))
            {
                b.Gesamt++;
                if (e.Ausnahmen.Contains(id) || (e.NurDiese.Count > 0 && !e.NurDiese.Contains(id)))
                {
                    b.Uebersprungen++;
                    continue;
                }
                erledigt.Add(id);
                b.Bearbeitet++;

                var orig = Original(id, eig);
                bool weichtAb = false;
                for (int i = 0; i < Werte.Length; i++)
                {
                    var p = Werte[i];
                    var jetzt = p.Lesen(eig);
                    var ziel = Ergebnis(p, e.Regeln[i], orig[i]);
                    if (orig[i] is { } o) { b.VorMin[i] = Math.Min(b.VorMin[i], o); b.VorMax[i] = Math.Max(b.VorMax[i], o); }
                    if (ziel is { } z)
                    {
                        if (jetzt != z) p.Schreiben(eig, z);
                        b.NachMin[i] = Math.Min(b.NachMin[i], z); b.NachMax[i] = Math.Max(b.NachMax[i], z);
                    }
                    if (ziel != orig[i]) weichtAb = true;
                }
                if (weichtAb) b.Geaendert++;
            }
        }
        return b;
    }

    public static IEnumerable<string> Zeilen(Einstellungen e, Bericht b)
    {
        static string Bereich(double lo, double hi) =>
            double.IsInfinity(lo) ? "-" : (lo == hi ? F(lo) : $"{F(lo)} .. {F(hi)}");

        for (int i = 0; i < Werte.Length; i++)
        {
            var r = e.Regeln[i];
            string regel = r.Modus switch
            {
                Modus.Aus => "aus",
                Modus.Wert => $"Wert {F(r.Zahl)}",
                Modus.Plus => $"Plus {(r.Zahl >= 0 ? "+" : "")}{F(r.Zahl)}",
                Modus.Prozent => $"Prozent {(r.Zahl >= 0 ? "+" : "")}{F(r.Zahl)} %",
                _ => "?"
            };
            if (r.Modus != Modus.Aus) regel += $", limits {F(r.Min)} .. {F(r.Max)}";
            yield return $"  {Werte[i].Name,-15} [{regel}]: original {Bereich(b.VorMin[i], b.VorMax[i])}  ->  now {Bereich(b.NachMin[i], b.NachMax[i])}"
                         + (BsZurueck[i] > 0 ? $"  (BetterSuppressors' value undone on {BsZurueck[i]})" : "");
        }
    }
}

/// <summary>Point a: back up values, right BEFORE BetterSuppressors.</summary>
[Injectable(InjectionType.Singleton, TypePriority = Arbeit.BsPrioritaet - 1)]
public class VorBetterSuppressors(TemplateTable vorlagen) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken abbruch)
    {
        Arbeit.VorBsSichern(vorlagen);
        return Task.CompletedTask;
    }
}

/// <summary>Point a: right AFTER BetterSuppressors, revert its fixed numbers
/// - before other mods create copies of them.</summary>
[Injectable(InjectionType.Singleton, TypePriority = Arbeit.BsPrioritaet + 1)]
public class NachBetterSuppressors(TemplateTable vorlagen) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken abbruch)
    {
        Arbeit.BsZuruecknehmen(vorlagen);
        return Task.CompletedTask;
    }
}

/// <summary>Point b: at server start, as the last IOnLoad.</summary>
[Injectable(InjectionType.Singleton)]
public class BeimStart(
    ISptLogger<BeimStart> logger,
    TemplateTable vorlagen) : IOnLoad
{
    internal static readonly HashSet<string> Erledigt = new();

    public Task OnLoadAsync(CancellationToken abbruch)
    {
        try
        {
            var e = Arbeit.Einstellungen(logger);
            var b = Arbeit.Anwenden(vorlagen, e, Erledigt);

            if (b.Gesamt == 0)
            {
                logger.Warning("[Schalldaempfer fuer alle] No suppressor templates "
                               + "found - has the base class changed?");
                return Task.CompletedTask;
            }

            logger.Success($"[Schalldaempfer fuer alle] Start: {b.Gesamt} suppressors, {b.Bearbeitet} adjusted"
                           + (b.Uebersprungen > 0 ? $", {b.Uebersprungen} excluded" : "")
                           + $" ({b.Geaendert} of them now differ from the original). Source: {e.Quelle}.");
            foreach (var z in Arbeit.Zeilen(e, b)) logger.Info("[Schalldaempfer fuer alle] " + z);

            if (Arbeit.BsVorlagen > 0)
                logger.Info($"[Schalldaempfer fuer alle] BetterSuppressors had set {Arbeit.BsVorlagen} suppressors to fixed values - "
                            + "undone right afterwards, the values from before are used. "
                            + "With this mod, BetterSuppressors is unnecessary.");
            else if (Arbeit.BetterSuppressorsDa)
                logger.Warning("[Schalldaempfer fuer alle] BetterSuppressors is installed, but its changes could "
                               + "not be detected (different version/priority?). Plus/Prozent then work on its numbers.");
        }
        catch (Exception ex)
        {
            logger.Error("[Schalldaempfer fuer alle] " + ex.Message);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Point c: once on the first client request, to also
/// catch templates added after server start.
/// Never answers a request itself.</summary>
[Injectable(InjectionType.Singleton)]
public class Nachziehen(
    ISptLogger<Nachziehen> logger,
    TemplateTable vorlagen) : IHttpListener
{
    private int _erledigt;

    public bool CanHandle(HttpContext context)
    {
        // Interlocked: the server may check several requests at once.
        if (Interlocked.Exchange(ref _erledigt, 1) == 0)
        {
            try
            {
                int vorher = BeimStart.Erledigt.Count;
                var e = Arbeit.Einstellungen(null);
                var b = Arbeit.Anwenden(vorlagen, e, BeimStart.Erledigt);
                int neu = BeimStart.Erledigt.Count - vorher;

                if (neu > 0)
                {
                    logger.Success($"[Schalldaempfer fuer alle] Caught up: {neu} of {b.Gesamt} "
                                   + "suppressors were added only after server start and are now adjusted too.");
                    foreach (var z in Arbeit.Zeilen(e, b)) logger.Info("[Schalldaempfer fuer alle] " + z);
                }
                else
                {
                    logger.Info($"[Schalldaempfer fuer alle] Caught up: nothing left, "
                                + $"all {b.Bearbeitet} were already adjusted.");
                }

                // List IDs that don't exist at all (typos?)
                var bekannt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (id, v) in vorlagen.Items)
                    if (v.Parent == Arbeit.SchalldaempferBasis) bekannt.Add(id.ToString());
                var fremd = e.Ausnahmen.Concat(e.NurDiese).Where(id => !bekannt.Contains(id)).ToList();
                if (fremd.Count > 0)
                    logger.Warning("[Schalldaempfer fuer alle] These IDs from Ausnahmen/NurDiese are not suppressors: "
                                   + string.Join(", ", fremd));
            }
            catch (Exception ex)
            {
                logger.Error("[Schalldaempfer fuer alle] Catch-up failed: " + ex.Message);
            }
        }

        return false;   // always: this mod answers no requests
    }

    public Task HandleAsync(MongoId sessionId, HttpContext context,
                            CancellationToken abbruch = default)
        => Task.CompletedTask;
}
