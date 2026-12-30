using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace PcMaintenance.Maintenance;

/// <summary>
/// Réserve de téléchargements sur le NAS de l'atelier : un gros fichier (pilote NVIDIA, NVIDIA App) n'est téléchargé
/// qu'une fois, puis repris sur le NAS pour les PC suivants. La signature est revérifiée à chaque usage : un fichier
/// abîmé ou remplacé sur le NAS est ignoré et téléchargé à nouveau. Sans NAS (chez un client), rien ne change.
/// Dossier réglable dans Paramètres\reserve-nas.ini (ligne « dossier=… », vide = pas de réserve).
/// </summary>
internal static class NasReserve
{
    public const string DefaultFolder = @"\\192.168.1.112\jvtech\Telechargements PC Maintenance";
    private static readonly TimeSpan ReachTimeout = TimeSpan.FromSeconds(3);

    private static string SettingsFile => Path.Combine(PcInspector.AppPaths.SettingsFolder, "reserve-nas.ini");

    /// <summary>Dossier de la réserve, ou null si désactivée.</summary>
    public static string? Folder()
    {
        try { return Parse(File.Exists(SettingsFile) ? File.ReadAllLines(SettingsFile) : null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DefaultFolder; }
    }

    internal static string? Parse(string[]? lines)
    {
        var line = lines?.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("dossier=", StringComparison.OrdinalIgnoreCase));
        if (line is null) return DefaultFolder;
        var value = line.Substring("dossier=".Length).Trim().Trim('"');
        return value.Length == 0 ? null : value;
    }

    /// <summary>
    /// Fichier prêt dans <paramref name="localPath"/> : déjà là, sinon copié depuis le NAS, sinon téléchargé puis
    /// déposé sur le NAS. <paramref name="verify"/> (signature) est appliqué à chaque source.
    /// </summary>
    public static async Task GetAsync(string localPath, Func<string, Task> download, Func<string, bool> verify, IProgress<string> log)
    {
        if (File.Exists(localPath) && verify(localPath)) return;
        var part = localPath + ".part";
        TryDelete(part);
        var name = Path.GetFileName(localPath);
        var folder = Folder();
        var reachable = folder is not null && await ReachableAsync(folder);

        if (reachable && File.Exists(Path.Combine(folder!, name)))
        {
            try
            {
                log.Report($"Copie depuis le NAS : {name}…");
                await Task.Run(() => File.Copy(Path.Combine(folder!, name), part, true));
                if (verify(part)) { Replace(part, localPath); return; }
                log.Report("Fichier du NAS non valable (signature) : téléchargement depuis internet.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Report("Copie depuis le NAS impossible (" + ex.Message + ") : téléchargement depuis internet.");
            }
            TryDelete(part);
        }

        await download(part);
        if (!verify(part)) { TryDelete(part); throw new InvalidDataException("fichier reçu non signé par l'éditeur"); }
        Replace(part, localPath);

        if (!reachable) return;
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(folder!);
                var tmp = Path.Combine(folder!, name + ".part");
                File.Copy(localPath, tmp, true);
                var target = Path.Combine(folder!, name);
                if (File.Exists(target)) File.Delete(target);
                File.Move(tmp, target);
            });
            log.Report($"Copie gardée sur le NAS pour les PC suivants : {name}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Report("Copie sur le NAS impossible (" + ex.Message + ") : rien de grave.");
        }
    }

    /// <summary>Partage joignable en 3 secondes au plus (un NAS absent ne bloque pas la maintenance chez un client).</summary>
    private static async Task<bool> ReachableAsync(string folder)
    {
        var root = ShareRoot(folder);
        var check = Task.Run(() => { try { return Directory.Exists(root); } catch (Exception) { return false; } });
        return await Task.WhenAny(check, Task.Delay(ReachTimeout)) == check && check.Result;
    }

    /// <summary>\\serveur\partage pour un chemin réseau, sinon la racine du lecteur.</summary>
    internal static string ShareRoot(string folder)
    {
        if (!folder.StartsWith(@"\\", StringComparison.Ordinal)) return Path.GetPathRoot(folder) ?? folder;
        var parts = folder.Substring(2).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? @"\\" + parts[0] + "\\" + parts[1] : folder;
    }

    private static void Replace(string part, string target)
    {
        TryDelete(target);
        File.Move(part, target);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
