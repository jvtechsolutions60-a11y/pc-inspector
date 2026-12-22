using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PcInspector.Report;

/// <summary>En-tête du rapport : qui intervient, pour quel client.</summary>
public sealed class ReportInfo
{
    public string Company { get; set; } = "";
    public string Technician { get; set; } = "";
    /// <summary>Téléphone, e-mail ou site, repris sur l'étiquette collée sur le PC.</summary>
    public string Contact { get; set; } = "";
    public string LogoPath { get; set; } = "";
    public string Client { get; set; } = "";
    public string JobNumber { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTime Date { get; set; } = DateTime.Now;

    /// <summary>
    /// Numéro unique du rapport, imprimé en tête et utilisé comme nom de fichier sur le serveur JVTECH :
    /// « SERIE-AAAAMMJJ-HHMM-XXXX » (numéro de série du PC, date et heure, 4 caractères tirés au hasard).
    /// Vide tant que le rapport n'est pas enregistré.
    /// </summary>
    public string ReportId { get; set; } = "";

    /// <summary>Caractères du tirage : ni 0/O, ni 1/I/L, pour qu'on puisse le recopier à la main sans erreur.</summary>
    internal const string IdAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    private static readonly Regex IdPattern = new("^[A-Z0-9]{1,20}-[0-9]{8}-[0-9]{4}-[2-9A-HJKMNP-Z]{4}$", RegexOptions.CultureInvariant);

    /// <summary>Nouveau numéro de rapport pour ce PC. Le numéro de série vide donne le nom du PC, puis « PC ».</summary>
    public static string NewReportId(string? serial, DateTime date)
    {
        var bytes = new byte[4];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        var random = new StringBuilder(4);
        foreach (var b in bytes) random.Append(IdAlphabet[b % IdAlphabet.Length]);
        return $"{IdSerial(serial)}-{date:yyyyMMdd}-{date:HHmm}-{random}";
    }

    /// <summary>Le numéro de série réduit aux lettres et chiffres (20 au plus), « (carte mère) » retiré.</summary>
    internal static string IdSerial(string? serial)
    {
        static string Clean(string? s) => new string((s ?? "").Replace("(carte mère)", "").ToUpperInvariant()
            .Where(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9').Take(20).ToArray());
        var id = Clean(serial);
        if (id.Length == 0) id = Clean(Environment.MachineName);
        return id.Length == 0 ? "PC" : id;
    }

    /// <summary>Vrai si le texte a la forme d'un numéro de rapport (le serveur fait le même contrôle).</summary>
    public static bool IsReportId(string? id) => id is not null && IdPattern.IsMatch(id);

    private static string SettingsPath => Path.Combine(AppPaths.SettingsFolder, "settings.ini");

    /// <summary>Société, technicien et logo sont mémorisés d'un rapport à l'autre.</summary>
    public static ReportInfo LoadDefaults()
    {
        var info = new ReportInfo();
        try
        {
            if (!File.Exists(SettingsPath)) return info;
            var values = File.ReadAllLines(SettingsPath)
                .Select(l => l.Split(new[] { '=' }, 2))
                .Where(p => p.Length == 2)
                .GroupBy(p => p[0].Trim())
                .ToDictionary(g => g.Key, g => g.First()[1].Trim());
            info.Company = values.TryGetValue("Company", out var c) ? c : "";
            info.Technician = values.TryGetValue("Technician", out var t) ? t : "";
            info.LogoPath = values.TryGetValue("LogoPath", out var l) ? l : "";
            info.Contact = values.TryGetValue("Contact", out var contact) ? contact : "";
            // Même client et même n° d'intervention dans les trois logiciels pendant la journée : un seul dossier client.
            if (values.TryGetValue("LastDate", out var day) && day == DateTime.Today.ToString("yyyy-MM-dd"))
            {
                info.Client = values.TryGetValue("LastClient", out var client) ? client : "";
                info.JobNumber = values.TryGetValue("LastJob", out var job) ? job : "";
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return info;
    }

    public void SaveDefaults()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllLines(SettingsPath, new List<string>
            {
                "Company=" + OneLine(Company),
                "Technician=" + OneLine(Technician),
                "LogoPath=" + OneLine(LogoPath),
                "Contact=" + OneLine(Contact),
                "LastDate=" + Date.ToString("yyyy-MM-dd"),
                "LastClient=" + OneLine(Client),
                "LastJob=" + OneLine(JobNumber),
            });
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string OneLine(string value) => value.Replace("\r", " ").Replace("\n", " ").Trim();
}
