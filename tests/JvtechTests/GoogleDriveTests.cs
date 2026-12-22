extern alias inspector;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using inspector::PcInspector.Report;

namespace JvtechTests;

/// <summary>
/// Envoi des rapports vers Google Drive, avec un faux Google : rien ne part sur Internet.
/// </summary>
[TestClass]
public class GoogleDriveTests
{
    /// <summary>Faux Google Drive : jeton, dossiers et fichiers en mémoire.</summary>
    private sealed class FakeGoogle
    {
        public bool TokenRevoked;
        public bool Offline;
        public int Uploads;
        public readonly List<(string Id, string Name, string Parent, string Md5)> Files = new();
        public readonly List<string> Calls = new();

        public GoogleDrive.HttpResult Send(string method, string url, string? contentType, byte[]? body, string? bearer)
        {
            Calls.Add(method + " " + url);
            if (Offline) return new GoogleDrive.HttpResult(0, "délai dépassé");
            if (url == GoogleDrive.TokenUrl)
                return TokenRevoked
                    ? new GoogleDrive.HttpResult(400, "{\"error\":\"invalid_grant\",\"error_description\":\"Token has been expired or revoked.\"}")
                    : new GoogleDrive.HttpResult(200, "{\"access_token\":\"acces-1\",\"expires_in\":3599}");
            if (bearer != "acces-1") return new GoogleDrive.HttpResult(401, "{\"error\":{\"message\":\"Invalid Credentials\"}}");

            if (method == "GET" && url.StartsWith(GoogleDrive.FilesUrl + "?q="))
            {
                var q = Uri.UnescapeDataString(url.Substring(url.IndexOf("q=") + 2).Split('&')[0]);
                var name = Between(q, "name = '", "'");
                var parent = Between(q, "and '", "' in parents");
                var found = Files.Where(f => f.Name == name && f.Parent == parent)
                    .Select(f => $"{{\"id\":\"{f.Id}\",\"md5Checksum\":\"{f.Md5}\"}}");
                return new GoogleDrive.HttpResult(200, "{\"files\":[" + string.Join(",", found) + "]}");
            }
            if (method == "POST" && url.StartsWith(GoogleDrive.FilesUrl))
            {
                var json = Encoding.UTF8.GetString(body!);
                var id = "dossier-" + Files.Count;
                Files.Add((id, Between(json, "\"name\":\"", "\""), Between(json, "\"parents\":[\"", "\""), ""));
                return new GoogleDrive.HttpResult(200, $"{{\"id\":\"{id}\"}}");
            }
            if (method == "POST" && url == GoogleDrive.UploadUrl)
            {
                Uploads++;
                var raw = body!;
                var text = Encoding.UTF8.GetString(raw);
                var name = Between(text, "\"name\":\"", "\"");
                var parent = Between(text, "\"parents\":[\"", "\"");
                // Le contenu est entre la 2e ligne vide et la fin de la dernière partie.
                var start = text.IndexOf("\r\n\r\n", text.IndexOf("Content-Type: text/html", StringComparison.Ordinal), StringComparison.Ordinal) + 4;
                var end = text.LastIndexOf("\r\n--", StringComparison.Ordinal);
                var content = Encoding.UTF8.GetBytes(text.Substring(start, end - start));
                Files.Add(("fichier-" + Files.Count, name, parent, GoogleDrive.Md5(content)));
                return new GoogleDrive.HttpResult(200, "{\"id\":\"fichier\"}");
            }
            return new GoogleDrive.HttpResult(404, "");
        }

        private static string Between(string s, string a, string b)
        {
            var i = s.IndexOf(a, StringComparison.Ordinal);
            if (i < 0) return "";
            i += a.Length;
            var j = s.IndexOf(b, i, StringComparison.Ordinal);
            return j < 0 ? "" : s.Substring(i, j - i);
        }
    }

    private static readonly ReportUpload.Settings Drive = ReportUpload.Settings.Parse(
        "destination = google-drive\nclient_id = id.apps.googleusercontent.com\nclient_secret = secret\njeton = 1//jeton\ndossier = racine");

    private static ReportUpload.Upload Rapport(string id = "PF2ABC12-20261129-1735-7Q4K", string contenu = "<html>rapport</html>")
    {
        var bytes = Encoding.UTF8.GetBytes(contenu);
        return new ReportUpload.Upload(id, id + ".html", bytes, ReportUpload.Sha256(bytes));
    }

    [TestMethod]
    public void Reglages_GoogleDrive()
    {
        Assert.IsTrue(Drive.Enabled);
        Assert.IsTrue(Drive.IsGoogleDrive);
        var pasConnectee = ReportUpload.Settings.Parse("destination = google-drive\nclient_id = id\nclient_secret = secret");
        Assert.IsFalse(pasConnectee.Enabled, "rien n'est mis en file tant que la clé n'est pas connectée");
        Assert.IsTrue(pasConnectee.NeedsGoogleConnection);
        Assert.IsFalse(Drive.NeedsGoogleConnection);
    }

    [TestMethod]
    public void Connexion_EcritJetonEtDossier_SansToucherAuReste()
    {
        var ini = "; commentaire\r\ndestination = google-drive\r\nclient_id = id\r\nclient_secret = secret\r\n";
        var after = ReportUpload.WithGoogleConnection(ini, "1//nouveau", "dossier-42");
        StringAssert.Contains(after, "; commentaire");
        StringAssert.Contains(after, "jeton = 1//nouveau");
        StringAssert.Contains(after, "dossier = dossier-42");
        var again = ReportUpload.WithGoogleConnection(after, "1//autre", "dossier-43");
        Assert.AreEqual(1, again.Split('\n').Count(l => l.StartsWith("jeton")), "le jeton est remplacé, pas ajouté");
        StringAssert.Contains(again, "jeton = 1//autre");
        Assert.IsTrue(ReportUpload.Settings.Parse(again).Enabled);
    }

    [TestMethod]
    public void Depot_RangeDansUnDossierParNumeroDeSerie()
    {
        var google = new FakeGoogle();
        var drive = new GoogleDrive(Drive, google.Send);

        Assert.AreEqual(201, drive.Upload(Rapport()).Status);
        Assert.AreEqual(201, drive.Upload(Rapport("PF2ABC12-20261130-0900-8R5M")).Status);

        var dossier = google.Files.Single(f => f.Name == "PF2ABC12");
        Assert.AreEqual("racine", dossier.Parent);
        Assert.AreEqual(2, google.Files.Count(f => f.Parent == dossier.Id), "les deux rapports dans le même dossier");
        Assert.AreEqual(1, google.Calls.Count(c => c.StartsWith("POST " + GoogleDrive.TokenUrl)), "un seul jeton d'accès par passage");
    }

    [TestMethod]
    public void DejaDepose_PasDeDoublon()
    {
        var google = new FakeGoogle();
        Assert.AreEqual(201, new GoogleDrive(Drive, google.Send).Upload(Rapport()).Status);
        // Nouveau passage (réponse perdue la première fois) : même contenu → déjà reçu, rien n'est redéposé.
        Assert.AreEqual(200, new GoogleDrive(Drive, google.Send).Upload(Rapport()).Status);
        Assert.AreEqual(1, google.Uploads);
        // Même numéro, autre contenu : refusé, jamais écrasé.
        Assert.AreEqual(409, new GoogleDrive(Drive, google.Send).Upload(Rapport(contenu: "autre")).Status);
        Assert.AreEqual(1, google.Uploads);
    }

    [TestMethod]
    public void AccesRetire_ToutResteEnAttente()
    {
        var google = new FakeGoogle { TokenRevoked = true };
        var answer = new GoogleDrive(Drive, google.Send).Upload(Rapport());
        Assert.AreEqual(401, answer.Status);
        StringAssert.Contains(answer.Message, "reconnecter la clé");
        Assert.AreEqual(0, google.Uploads);
    }

    [TestMethod]
    public void PasDInternet_ReponseZero()
    {
        var google = new FakeGoogle { Offline = true };
        Assert.AreEqual(0, new GoogleDrive(Drive, google.Send).Upload(Rapport()).Status);
    }

    [TestMethod]
    public void RetourDeGoogle_LectureDeLAdresse()
    {
        var q = GoogleDrive.QueryString("/?state=abc&code=4%2F0Ab-x_y&scope=https%3A%2F%2Fwww.googleapis.com%2Fauth%2Fdrive.file");
        Assert.AreEqual("abc", q["state"]);
        Assert.AreEqual("4/0Ab-x_y", q["code"]);
        Assert.AreEqual(0, GoogleDrive.QueryString("/favicon.ico").Count);
    }
}
