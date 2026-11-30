using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.Serialization.Json;
using System.Xml;
using System.Xml.Linq;

namespace PcInspector.Report;

/// <summary>
/// Dépôt des rapports dans le Google Drive de JVTECH (choix de Julien du 30/11/2026).
///
/// Sécurité : l'accès demandé à Google est « drive.file ». PC Inspector ne voit et ne modifie QUE les fichiers et
/// dossiers qu'il a lui-même créés (les rapports), jamais le reste du Drive. Le jeton est gardé dans envoi.ini sur la
/// clé : si la clé est perdue, retirer l'accès de l'application dans le compte Google (myaccount.google.com,
/// « Sécurité », « Applications tierces ») suffit à le rendre inutilisable.
///
/// Rangement dans le Drive :
///   Rapports JVTECH/                         créé à la connexion de la clé
///     PF2ABC12/PF2ABC12-20261129-1735-7Q4K.html   un dossier par numéro de série
/// Un fichier déjà présent n'est jamais remplacé : même contenu → « déjà reçu », autre contenu → refusé (409).
/// </summary>
public sealed class GoogleDrive
{
    internal const string Scope = "https://www.googleapis.com/auth/drive.file";
    internal const string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    internal const string TokenUrl = "https://oauth2.googleapis.com/token";
    internal const string FilesUrl = "https://www.googleapis.com/drive/v3/files";
    internal const string UploadUrl = "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&fields=id";
    internal const string FolderMime = "application/vnd.google-apps.folder";
    public const string RootFolderName = "Rapports JVTECH";

    /// <summary>Réponse HTTP brute : code (0 si pas de réponse) et texte.</summary>
    public sealed record HttpResult(int Status, string Body);

    /// <summary>Requête HTTPS : méthode, adresse, type et contenu (ou null), jeton d'accès (ou null).</summary>
    public delegate HttpResult Http(string method, string url, string? contentType, byte[]? body, string? bearer);

    private readonly ReportUpload.Settings _settings;
    private readonly Http _http;
    private string? _accessToken;
    private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);

    public GoogleDrive(ReportUpload.Settings settings, Http http)
    {
        _settings = settings;
        _http = http;
    }

    // ---------- Envoi d'un rapport ----------

    /// <summary>Dépose un fichier. Les codes rendus suivent ceux du serveur JVTECH (201, 200 déjà reçu, 409, 401…).</summary>
    public ReportUpload.Answer Upload(ReportUpload.Upload upload)
    {
        if (AccessToken() is { } refused) return refused;

        var serial = upload.ReportId.Substring(0, upload.ReportId.IndexOf('-'));
        if (!_folders.TryGetValue(serial, out var folder))
        {
            var found = Find(serial, _settings.FolderId, folder: true, out var lookup);
            if (lookup is not null) return lookup;
            if (found is null)
            {
                var created = CreateFolder(serial, _settings.FolderId, out var error);
                if (created is null) return error!;
                found = created;
            }
            _folders[serial] = folder = found;
        }

        // Déjà dans le Drive (envoi précédent dont la réponse s'est perdue) : on compare le contenu.
        var existing = FindFile(upload.FileName, folder, out var check);
        if (check is not null) return check;
        if (existing is { } md5)
            return string.Equals(md5, Md5(upload.Content), StringComparison.OrdinalIgnoreCase)
                ? new ReportUpload.Answer(200, "déjà reçu")
                : new ReportUpload.Answer(409, "un autre fichier porte déjà ce numéro dans le Drive");

        var boundary = "jvtech" + Guid.NewGuid().ToString("N");
        var mime = upload.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "text/html";
        var meta = $"{{\"name\":{Json(upload.FileName)},\"parents\":[{Json(folder)}],\"description\":{Json("Rapport " + upload.ReportId + " (SHA-256 " + upload.Sha256 + ")")}}}";
        using var body = new MemoryStream();
        void Text(string s) { var b = Encoding.UTF8.GetBytes(s); body.Write(b, 0, b.Length); }
        Text($"--{boundary}\r\nContent-Type: application/json; charset=UTF-8\r\n\r\n{meta}\r\n--{boundary}\r\nContent-Type: {mime}\r\n\r\n");
        body.Write(upload.Content, 0, upload.Content.Length);
        Text($"\r\n--{boundary}--\r\n");

        var r = _http("POST", UploadUrl, $"multipart/related; boundary={boundary}", body.ToArray(), _accessToken);
        return r.Status is >= 200 and < 300 ? new ReportUpload.Answer(201, "enregistré") : Failure(r);
    }

    /// <summary>Jeton d'accès (1 heure) à partir du jeton de la clé. Renvoie null si tout va bien, sinon la réponse d'échec.</summary>
    private ReportUpload.Answer? AccessToken()
    {
        if (_accessToken is not null) return null;
        var form = Form(("client_id", _settings.ClientId), ("client_secret", _settings.ClientSecret),
                        ("refresh_token", _settings.RefreshToken), ("grant_type", "refresh_token"));
        var r = _http("POST", TokenUrl, "application/x-www-form-urlencoded", form, null);
        if (r.Status == 200 && Field(r.Body, "access_token") is { } token)
        {
            _accessToken = token;
            return null;
        }
        // invalid_grant : accès retiré dans le compte Google, ou jeton expiré. Il faut reconnecter la clé.
        if (r.Status is 400 or 401 && (r.Body.Contains("invalid_grant") || r.Body.Contains("invalid_client")))
            return new ReportUpload.Answer(401, "accès Google Drive retiré ou expiré : reconnecter la clé (voir docs/envoi-rapports.md)");
        return Failure(r);
    }

    private string? Find(string name, string parent, bool folder, out ReportUpload.Answer? error)
    {
        var q = $"name = {Quote(name)} and {Quote(parent)} in parents and trashed = false" + (folder ? $" and mimeType = '{FolderMime}'" : "");
        var r = _http("GET", $"{FilesUrl}?q={Uri.EscapeDataString(q)}&fields=files(id)&spaces=drive", null, null, _accessToken);
        error = r.Status == 200 ? null : Failure(r);
        return error is null ? Files(r.Body).Select(f => Text(f.Element("id"))).FirstOrDefault(id => id is not null) : null;
    }

    /// <summary>Empreinte MD5 du fichier déjà présent dans le dossier, ou null s'il n'y est pas.</summary>
    private string? FindFile(string name, string parent, out ReportUpload.Answer? error)
    {
        var q = $"name = {Quote(name)} and {Quote(parent)} in parents and trashed = false";
        var r = _http("GET", $"{FilesUrl}?q={Uri.EscapeDataString(q)}&fields=files(id,md5Checksum)&spaces=drive", null, null, _accessToken);
        error = r.Status == 200 ? null : Failure(r);
        return error is null ? Files(r.Body).Select(f => Text(f.Element("md5Checksum")) ?? "").FirstOrDefault() : null;
    }

    private string? CreateFolder(string name, string? parent, out ReportUpload.Answer? error)
    {
        var json = $"{{\"name\":{Json(name)},\"mimeType\":\"{FolderMime}\"" + (parent is null ? "" : $",\"parents\":[{Json(parent)}]") + "}";
        var r = _http("POST", FilesUrl + "?fields=id", "application/json; charset=UTF-8", Encoding.UTF8.GetBytes(json), _accessToken);
        error = r.Status is >= 200 and < 300 && Field(r.Body, "id") is not null ? null : Failure(r);
        return error is null ? Field(r.Body, "id") : null;
    }

    private static ReportUpload.Answer Failure(HttpResult r)
    {
        // Drive : {"error":{"message":…}} ; jeton : {"error":"invalid_grant","error_description":…}.
        var message = Parse(r.Body)?.Element("error")?.Element("message")?.Value
                      ?? Field(r.Body, "error_description") ?? Field(r.Body, "error") ?? r.Body;
        if (message.Length > 200) message = message.Substring(0, 200);
        return new ReportUpload.Answer(r.Status, message);
    }

    // ---------- Connexion de la clé USB (une seule fois, à l'atelier) ----------

    /// <summary>
    /// Ouvre la page de connexion Google dans le navigateur. Julien choisit le compte JVTECH et accepte l'accès limité
    /// aux fichiers créés par PC Inspector. Le code revient sur une adresse locale (127.0.0.1) du PC, puis le jeton
    /// est demandé à Google et le dossier « Rapports JVTECH » est créé. Renvoie (jeton, dossier) ou lève une
    /// exception avec un message lisible.
    /// </summary>
    public static (string RefreshToken, string FolderId) Connect(ReportUpload.Settings settings, Http http, TimeSpan timeout)
    {
        var verifier = Base64Url(RandomBytes(32));
        string challenge;
        using (var sha = SHA256.Create()) challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomBytes(16));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            var url = AuthUrl + "?" + string.Join("&", new[]
            {
                ("client_id", settings.ClientId), ("redirect_uri", redirect), ("response_type", "code"), ("scope", Scope),
                ("code_challenge", challenge), ("code_challenge_method", "S256"), ("state", state),
                ("access_type", "offline"), ("prompt", "consent"),
            }.Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2)));
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            var code = WaitForCode(listener, state, timeout);
            var form = Form(("client_id", settings.ClientId), ("client_secret", settings.ClientSecret), ("code", code),
                            ("code_verifier", verifier), ("grant_type", "authorization_code"), ("redirect_uri", redirect));
            var r = http("POST", TokenUrl, "application/x-www-form-urlencoded", form, null);
            if (r.Status != 200 || Field(r.Body, "refresh_token") is not { } refresh || Field(r.Body, "access_token") is not { } access)
                throw new InvalidOperationException("Google a refusé la connexion : " + Failure(r).Message);

            var drive = new GoogleDrive(settings, http) { _accessToken = access };
            var folder = drive.CreateFolder(RootFolderName, null, out var error)
                         ?? throw new InvalidOperationException("Dossier « " + RootFolderName + " » non créé : " + error!.Message);
            return (refresh, folder);
        }
        finally { listener.Stop(); }
    }

    /// <summary>
    /// Attend le retour de Google sur 127.0.0.1 et renvoie le code d'autorisation. Le navigateur peut ouvrir des
    /// connexions vides ou demander d'autres adresses (favicon) : seule la réponse portant « code » ou « error » compte.
    /// </summary>
    private static string WaitForCode(TcpListener listener, string state, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            var accept = listener.AcceptTcpClientAsync();
            if (left <= TimeSpan.Zero || !accept.Wait(left)) throw new TimeoutException("Pas de réponse de Google : connexion abandonnée.");
            using var client = accept.Result;
            Dictionary<string, string> query;
            NetworkStream stream;
            try
            {
                stream = client.GetStream();
                stream.ReadTimeout = 10_000;
                var requestLine = new StreamReader(stream, Encoding.ASCII).ReadLine() ?? "";
                query = QueryString(requestLine.Split(' ').ElementAtOrDefault(1) ?? "");
            }
            catch (IOException) { continue; }
            if (!query.ContainsKey("code") && !query.ContainsKey("error"))
            {
                Reply(stream, 404, "");
                continue;
            }

            var ok = query.TryGetValue("state", out var s) && s == state && query.ContainsKey("code");
            Reply(stream, 200, ok
                ? "<h2>Clé USB connectée au Google Drive de JVTECH.</h2><p>Vous pouvez fermer cette page et revenir à PC Inspector.</p>"
                : "<h2>Connexion refusée ou annulée.</h2><p>Revenir à PC Inspector pour réessayer.</p>");
            if (query.TryGetValue("error", out var refusal)) throw new InvalidOperationException("Connexion Google refusée : " + refusal);
            if (!ok) throw new InvalidOperationException("Réponse de Google inattendue : connexion abandonnée.");
            return query["code"];
        }
    }

    private static void Reply(Stream stream, int status, string page)
    {
        try
        {
            var html = Encoding.UTF8.GetBytes($"<!DOCTYPE html><html lang=\"fr\"><head><meta charset=\"utf-8\"><title>JVTECH</title></head><body style=\"font-family:sans-serif\">{page}</body></html>");
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n");
            stream.Write(head, 0, head.Length);
            stream.Write(html, 0, html.Length);
        }
        catch (IOException) { }
    }

    internal static Dictionary<string, string> QueryString(string target)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var q = target.IndexOf('?');
        if (q < 0) return result;
        foreach (var pair in target.Substring(q + 1).Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            result[Uri.UnescapeDataString(pair.Substring(0, eq))] = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
        }
        return result;
    }

    // ---------- HTTPS réel ----------

    public static HttpResult WebHttp(string method, string url, string? contentType, byte[]? body, string? bearer)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Method = method;
        request.Timeout = request.ReadWriteTimeout = 60_000;
        request.UserAgent = $"{AppInfo.Product} {AppInfo.Version}";
        if (bearer is not null) request.Headers["Authorization"] = "Bearer " + bearer;
        request.Proxy = WebRequest.DefaultWebProxy;
        if (request.Proxy is not null) request.Proxy.Credentials = CredentialCache.DefaultCredentials;
        try
        {
            if (body is not null)
            {
                request.ContentType = contentType;
                request.ContentLength = body.Length;
                using var stream = request.GetRequestStream();
                stream.Write(body, 0, body.Length);
            }
            using var response = (HttpWebResponse)request.GetResponse();
            return new HttpResult((int)response.StatusCode, Read(response));
        }
        catch (WebException ex) when (ex.Response is HttpWebResponse response)
        {
            using (response) return new HttpResult((int)response.StatusCode, Read(response));
        }
        catch (WebException ex)
        {
            return new HttpResult(0, ex.Message);
        }
    }

    private static string Read(HttpWebResponse response)
    {
        try
        {
            using var reader = new StreamReader(response.GetResponseStream()!, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception) { return ""; }
    }

    // ---------- Petits outils ----------

    private static byte[] Form(params (string Key, string Value)[] fields) =>
        Encoding.ASCII.GetBytes(string.Join("&", fields.Select(f => f.Key + "=" + Uri.EscapeDataString(f.Value))));

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return bytes;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string Md5(byte[] content)
    {
        using var md5 = MD5.Create();
        return string.Concat(md5.ComputeHash(content).Select(b => b.ToString("x2")));
    }

    /// <summary>Texte entre apostrophes pour une recherche Drive (apostrophe et barre oblique inverse échappées).</summary>
    private static string Quote(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    /// <summary>Texte JSON entre guillemets (sans dépendance : .NET Framework n'a pas de sérialiseur JSON simple).</summary>
    internal static string Json(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                < ' ' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        return sb.Append('"').ToString();
    }

    /// <summary>
    /// Lit une réponse JSON avec le lecteur fourni par .NET (JSON vu comme du XML : un élément par clé, « item » pour
    /// chaque élément d'un tableau). Null si la réponse n'est pas du JSON.
    /// </summary>
    internal static XElement? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            return XElement.Load(reader);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Valeur texte d'une clé de premier niveau (null si absente ou si ce n'est pas un texte).</summary>
    private static string? Field(string json, string key) => Text(Parse(json)?.Element(key));

    private static string? Text(XElement? e) => e is not null && (string?)e.Attribute("type") == "string" ? e.Value : null;

    private static IEnumerable<XElement> Files(string json) =>
        Parse(json)?.Element("files")?.Elements("item") ?? Enumerable.Empty<XElement>();
}
