using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace PcMaintenance.Maintenance;

/// <summary>
/// Étapes déjà faites sur ce PC (nettoyage, pilote NVIDIA…) : au lancement suivant, elles s'affichent en vert et ne
/// sont plus cochées d'office. Fichier « etapes-faites.txt » dans le dossier des réglages (sur la clé en mode clé USB),
/// une ligne par PC et par étape : PC|étape|date. Oublié au bout de 3 jours.
/// </summary>
internal static class StepMemory
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(3);
    private const string Format = "yyyy-MM-ddTHH:mm:ss";

    private static string FilePath => Path.Combine(PcInspector.AppPaths.SettingsFolder, "etapes-faites.txt");

    /// <summary>Étapes faites sur ce PC depuis moins de 3 jours, avec leur date.</summary>
    public static Dictionary<string, DateTime> Read(string computer)
    {
        try { return Parse(File.Exists(FilePath) ? File.ReadAllLines(FilePath) : Array.Empty<string>(), computer, DateTime.Now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new Dictionary<string, DateTime>(); }
    }

    /// <summary>Note une étape faite maintenant (les lignes de plus de 3 jours sont retirées au passage).</summary>
    public static void Save(string computer, string step)
    {
        try
        {
            var lines = File.Exists(FilePath) ? File.ReadAllLines(FilePath) : Array.Empty<string>();
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllLines(FilePath, Update(lines, computer, step, DateTime.Now));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* rien de grave : l'étape sera simplement recochée */ }
    }

    internal static Dictionary<string, DateTime> Parse(IEnumerable<string> lines, string computer, DateTime now)
    {
        var done = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pc, step, when) in Entries(lines))
            if (string.Equals(pc, computer, StringComparison.OrdinalIgnoreCase) && now - when < KeepFor && when <= now.AddMinutes(5)
                && (!done.TryGetValue(step, out var other) || when > other))
                done[step] = when;
        return done;
    }

    internal static List<string> Update(IEnumerable<string> lines, string computer, string step, DateTime now)
    {
        var kept = Entries(lines)
            .Where(e => now - e.When < KeepFor)
            .Where(e => !(string.Equals(e.Pc, computer, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Step, step, StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"{e.Pc}|{e.Step}|{e.When.ToString(Format, CultureInfo.InvariantCulture)}")
            .ToList();
        kept.Add($"{computer}|{step}|{now.ToString(Format, CultureInfo.InvariantCulture)}");
        return kept;
    }

    private static IEnumerable<(string Pc, string Step, DateTime When)> Entries(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var parts = line.Split('|');
            if (parts.Length == 3 && DateTime.TryParseExact(parts[2].Trim(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
                yield return (parts[0].Trim(), parts[1].Trim(), when);
        }
    }
}
