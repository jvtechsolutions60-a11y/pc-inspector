using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PcInspector.Report;

/// <summary>
/// Copie de chaque rapport envoyée en ligne, pour qu'un rapport ne soit jamais perdu avec la clé USB : vers le
/// Google Drive de JVTECH (choix du 30/11/2026, voir GoogleDrive.cs) ou vers un serveur JVTECH (deploy/serveur-rapports).
///
///   - Réglage : « envoi.ini » à côté des autres réglages (sur la clé en mode clé USB). Sans ce fichier, rien n'est
///     envoyé ni mis de côté : les logiciels marchent comme avant.
///   - Chaque rapport enregistré est d'abord copié dans une file d'attente (« a-envoyer », sur la clé en mode clé),
///     puis envoyé en HTTPS (port 443, le seul presque toujours ouvert chez les clients). Si l'envoi échoue (pas
///     d'Internet, serveur éteint, proxy), le fichier reste dans la file et l'envoi est retenté au prochain
///     lancement de PC Inspector ou de PC Maintenance, et après chaque nouveau rapport, où que ce soit.
///   - Le serveur range le fichier sous son numéro de rapport (ReportInfo.ReportId) : un même rapport envoyé deux fois
///     n'est enregistré qu'une fois. Le point de dépôt ne sert qu'à déposer : la clé d'envoi ne permet pas de lire
///     les rapports.
/// </summary>
public static class ReportUpload
{
    public sealed class Settings
    {
        /// <summary>Adresse du point de dépôt, en https:// seulement.</summary>
        public string Url { get; private set; } = "";
        /// <summary>Clé d'envoi propre à chaque technicien (ou à chaque clé USB), révocable sur le serveur.</summary>
        public string Key { get; private set; } = "";
        public List<string> Problems { get; } = new();

        /// <summary>« google-drive » ou « serveur » (par défaut si une adresse est donnée).</summary>
        public string Destination { get; private set; } = "";
        /// <summary>Identifiants du projet Google Cloud de JVTECH (application de bureau : ce ne sont pas des secrets forts).</summary>
        public string ClientId { get; private set; } = "";
        public string ClientSecret { get; private set; } = "";
        /// <summary>Jeton Google de cette clé USB, limité aux fichiers que PC Inspector a lui-même créés (drive.file).</summary>
        public string RefreshToken { get; private set; } = "";
        /// <summary>Dossier « Rapports JVTECH » créé dans le Drive à la connexion de la clé.</summary>
        public string FolderId { get; private set; } = "";

        public bool IsGoogleDrive => Destination == GoogleDriveName;

        /// <summary>Google Drive réglé (projet Google Cloud) mais clé USB pas encore connectée.</summary>
        public bool NeedsGoogleConnection => IsGoogleDrive && ClientId.Length > 0 && ClientSecret.Length > 0 && RefreshToken.Length == 0;

        public bool Enabled => Problems.Count == 0 && (IsGoogleDrive
            ? ClientId.Length > 0 && ClientSecret.Length > 0 && RefreshToken.Length > 0 && FolderId.Length > 0
            : Url.Length > 0 && Key.Length > 0);

        public static Settings Parse(string text)
        {
            var s = new Settings();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is ';' or '#' or '[') continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line.Substring(0, eq).Trim().ToLowerInvariant();
                var value = line.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "adresse": s.Url = value; break;
                    case "cle" or "clé": s.Key = value; break;
                    case "destination": s.Destination = value.ToLowerInvariant().Replace(' ', '-'); break;
                    case "client_id": s.ClientId = value; break;
                    case "client_secret": s.ClientSecret = value; break;
                    case "jeton": s.RefreshToken = value; break;
                    case "dossier": s.FolderId = value; break;
                }
            }
            if (s.IsGoogleDrive) return s;
            if (s.Url.Length > 0 && !(Uri.TryCreate(s.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
                s.Problems.Add("adresse refusée : elle doit commencer par https:// (jamais d'envoi en clair)");
            if (s.Url.Length > 0 && s.Key.Length == 0) s.Problems.Add("cle vide dans envoi.ini");
            return s;
        }

        public static Settings Load()
        {
            try { return File.Exists(SettingsPath) ? Parse(File.ReadAllText(SettingsPath, Encoding.UTF8)) : new Settings(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new Settings(); }
        }
    }

    public const string GoogleDriveName = "google-drive";

    public static string SettingsPath => Path.Combine(AppPaths.SettingsFolder, "envoi.ini");

    /// <summary>
    /// Écrit le jeton et le dossier obtenus à la connexion Google dans envoi.ini, en gardant les autres lignes.
    /// </summary>
    internal static string WithGoogleConnection(string ini, string refreshToken, string folderId)
    {
        var lines = ini.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
        void Set(string key, string value)
        {
            var i = lines.FindIndex(l => l.IndexOf('=') is var eq && eq > 0
                                         && string.Equals(l.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase));
            var line = $"{key} = {value}";
            if (i >= 0) lines[i] = line; else lines.Add(line);
        }
        Set("jeton", refreshToken);
        Set("dossier", folderId);
        return string.Join("\r\n", lines) + "\r\n";
    }

    public static string QueueFolder => Path.Combine(AppPaths.SettingsFolder, "a-envoyer");

    /// <summary>Fichiers refusés par le serveur (contenu différent sous le même numéro) : gardés à part, plus renvoyés.</summary>
    internal static string RejectedFolder(string queue) => Path.Combine(queue, "refuses");

    /// <summary>Extensions envoyées : la page web et le PDF du rapport.</summary>
    internal static readonly string[] Extensions = { ".html", ".pdf" };

    /// <summary>
    /// Met les fichiers du rapport dans la file d'attente, sous le nom « numéro.extension ». Ne fait rien si l'envoi
    /// n'est pas réglé. Ne lève jamais d'exception : un échec est noté dans rapport.log.
    /// </summary>
    public static void Queue(string reportId, params string?[] files) => Queue(Settings.Load(), QueueFolder, reportId, files);

    internal static void Queue(Settings settings, string queue, string reportId, IEnumerable<string?> files)
    {
        if (!settings.Enabled || !ReportInfo.IsReportId(reportId)) return;
        foreach (var file in files.Where(f => !string.IsNullOrEmpty(f)).Select(f => f!))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (!Extensions.Contains(ext)) continue;
            try
            {
                Directory.CreateDirectory(queue);
                File.Copy(file, Path.Combine(queue, reportId + ext), overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                InspectorReport.Log($"Envoi au serveur : mise en attente impossible de {Path.GetFileName(file)} : {ex.Message}");
            }
        }
    }

    /// <summary>Un fichier à déposer.</summary>
    public sealed record Upload(string ReportId, string FileName, byte[] Content, string Sha256);

    /// <summary>Réponse du serveur : code HTTP (0 si le serveur n'a pas répondu) et message.</summary>
    public sealed record Answer(int Status, string Message);

    /// <summary>Bilan d'un passage : envoyés, encore en attente, et la dernière erreur.</summary>
    public sealed record Result(int Sent, int Pending, string? Error)
    {
        public string Summary => Sent == 0 && Pending == 0 && Error is null
            ? "rien à envoyer"
            : $"{Sent} fichier(s) envoyé(s) en ligne" + (Pending > 0 ? $", {Pending} en attente" : "") + (Error is null ? "" : $" ({Error})");
    }

    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>
    /// Envoie ce qui attend, sans bloquer la fenêtre. Renvoie null si l'envoi n'est pas réglé ou qu'un autre envoi est
    /// déjà en cours. Ne lève jamais d'exception.
    /// </summary>
    public static async Task<Result?> SendPendingAsync()
    {
        var settings = Settings.Load();
        if (!settings.Enabled)
        {
            if (settings.Problems.Count > 0) InspectorReport.Log("Envoi au serveur désactivé : " + string.Join(" ; ", settings.Problems));
            return null;
        }
        if (!await Gate.WaitAsync(0).ConfigureAwait(false)) return null;
        try
        {
            return await Task.Run(() =>
            {
                // Deux logiciels lancés depuis la même clé : un seul envoie à la fois.
                FileStream? lockFile = null;
                try
                {
                    Directory.CreateDirectory(QueueFolder);
                    lockFile = new FileStream(Path.Combine(QueueFolder, ".envoi-en-cours"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException ex) { return new Result(0, 0, ex.Message); }
                try
                {
                    Func<Upload, Answer> send = settings.IsGoogleDrive ? new GoogleDrive(settings, GoogleDrive.WebHttp).Upload : u => Post(settings, u);
                    var result = SendPending(QueueFolder, send);
                    if (result.Sent > 0 || result.Error is not null) InspectorReport.Log("Envoi au serveur : " + result.Summary);
                    return result;
                }
                finally { lockFile!.Dispose(); }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            InspectorReport.Log("Envoi au serveur : échec inattendu : " + ex.Message);
            return new Result(0, 0, ex.Message);
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Envoie les fichiers de la file un par un, du plus ancien au plus récent. Un fichier n'est retiré de la file que
    /// si le serveur confirme l'avoir (201 enregistré, 200 déjà reçu). Sans réponse ou clé refusée : arrêt, tout reste.
    /// </summary>
    internal static Result SendPending(string queue, Func<Upload, Answer> send)
    {
        if (!Directory.Exists(queue)) return new Result(0, 0, null);
        var files = Pending(queue).OrderBy(File.GetLastWriteTimeUtc).ToList();
        int sent = 0;
        string? error = null;
        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            byte[] content;
            try { content = File.ReadAllBytes(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; continue; }

            Answer answer;
            try { answer = send(new Upload(id, Path.GetFileName(file), content, Sha256(content))); }
            catch (Exception ex) { answer = new Answer(0, ex.Message); }

            if (answer.Status is 200 or 201)
            {
                TryDelete(file);
                sent++;
                continue;
            }
            if (answer.Status == 409)
            {
                // Même numéro, contenu différent : ne pas écraser le serveur, garder le fichier à part.
                error = $"{Path.GetFileName(file)} refusé : un autre fichier porte ce numéro sur le serveur";
                TryMove(file, RejectedFolder(queue));
                continue;
            }
            error = answer.Status switch
            {
                0 => "serveur injoignable : " + answer.Message,
                401 or 403 => "clé d'envoi refusée par le serveur (envoi.ini)",
                413 => $"{Path.GetFileName(file)} trop gros pour le serveur",
                _ => $"réponse {answer.Status} du serveur : {answer.Message}",
            };
            // Fichier trop gros ou refusé : on passe au suivant. Serveur absent ou clé refusée : inutile d'insister.
            if (answer.Status is 0 or 401 or 403 or >= 500) break;
        }
        var pending = Directory.Exists(queue) ? Pending(queue).Count() : 0;
        return new Result(sent, pending, error);
    }

    /// <summary>Fichiers de la file qui portent un numéro de rapport valide (les autres ne sont jamais envoyés).</summary>
    private static IEnumerable<string> Pending(string queue) => Directory.GetFiles(queue).Where(f =>
        Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && ReportInfo.IsReportId(Path.GetFileNameWithoutExtension(f)));

    internal static string Sha256(byte[] content)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(content).Select(b => b.ToString("x2")));
    }

    /// <summary>Dépôt d'un fichier : POST en HTTPS, clé dans l'en-tête Authorization, empreinte contrôlée par le serveur.</summary>
    private static Answer Post(Settings settings, Upload upload)
    {
        var request = (HttpWebRequest)WebRequest.Create(settings.Url);
        request.Method = "POST";
        request.Timeout = request.ReadWriteTimeout = 60_000;
        request.ContentType = upload.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "text/html; charset=utf-8";
        request.UserAgent = $"{AppInfo.Product} {AppInfo.Version}";
        request.Headers["Authorization"] = "Bearer " + settings.Key;
        request.Headers["X-Rapport-Id"] = upload.ReportId;
        request.Headers["X-Fichier"] = upload.FileName;
        request.Headers["X-Sha256"] = upload.Sha256;
        request.ContentLength = upload.Content.Length;
        // Le proxy de Windows (réseaux d'entreprise, mairies) est utilisé automatiquement.
        request.Proxy = WebRequest.DefaultWebProxy;
        if (request.Proxy is not null) request.Proxy.Credentials = CredentialCache.DefaultCredentials;
        try
        {
            using (var body = request.GetRequestStream()) body.Write(upload.Content, 0, upload.Content.Length);
            using var response = (HttpWebResponse)request.GetResponse();
            return new Answer((int)response.StatusCode, Read(response));
        }
        catch (WebException ex) when (ex.Response is HttpWebResponse response)
        {
            using (response) return new Answer((int)response.StatusCode, Read(response));
        }
        catch (WebException ex)
        {
            return new Answer(0, ex.Message);
        }
    }

    private static string Read(HttpWebResponse response)
    {
        try
        {
            using var reader = new StreamReader(response.GetResponseStream()!, Encoding.UTF8);
            var text = reader.ReadToEnd().Trim();
            return text.Length > 200 ? text.Substring(0, 200) : text;
        }
        catch (Exception) { return ""; }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryMove(string file, string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, Path.GetFileName(file));
            if (File.Exists(target)) File.Delete(target);
            File.Move(file, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
