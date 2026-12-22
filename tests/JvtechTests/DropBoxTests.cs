extern alias inspector;
using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using inspector::PcInspector.Report;

namespace JvtechTests;

/// <summary>
/// Boîte de dépôt Google Apps Script intégrée aux logiciels, avec une fausse boîte : rien ne part sur Internet.
/// </summary>
[TestClass]
public class DropBoxTests
{
    private const string Url = "https://script.google.com/macros/s/abc/exec";
    private const string Key = "cle-de-depot-intégrée-1234567890";

    private static ReportUpload.Upload Rapport(string id = "PF2ABC12-20261129-1735-7Q4K")
    {
        var bytes = Encoding.UTF8.GetBytes("<html>rapport é</html>");
        return new ReportUpload.Upload(id, id + ".html", bytes, ReportUpload.Sha256(bytes));
    }

    [TestMethod]
    public void SansEnvoiIni_BoiteIntegree()
    {
        var s = ReportUpload.Settings.Resolve(null, Url, Key);
        Assert.IsTrue(s.Enabled);
        Assert.IsTrue(s.IsDropBox);
        Assert.AreEqual(Url, s.Url);
        Assert.AreEqual(Key, s.Key);
    }

    [TestMethod]
    public void CompileSansBoite_RienNEstEnvoye()
    {
        Assert.IsFalse(ReportUpload.Settings.Resolve(null, "", "").Enabled);
    }

    [TestMethod]
    public void EnvoiNon_CoupeLaBoiteIntegree()
    {
        var s = ReportUpload.Settings.Resolve("; client qui refuse\r\nenvoi = non\r\n", Url, Key);
        Assert.IsFalse(s.Enabled);
        var q = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jvtech-test-" + Guid.NewGuid().ToString("N"));
        ReportUpload.Queue(s, q, "PF2ABC12-20261129-1735-7Q4K", new[] { "x.html" });
        Assert.IsFalse(System.IO.Directory.Exists(q), "rien n'est mis en file");
    }

    [TestMethod]
    public void EnvoiIniGoogleDrive_GardeSonReglage()
    {
        var s = ReportUpload.Settings.Resolve("destination = google-drive\nclient_id = a\nclient_secret = b\njeton = c\ndossier = d", Url, Key);
        Assert.IsTrue(s.IsGoogleDrive);
        Assert.IsTrue(s.Enabled);
    }

    [TestMethod]
    public void EnvoiIniSansDestination_BoiteIntegree()
    {
        var s = ReportUpload.Settings.Resolve("; rien de réglé\r\n", Url, Key);
        Assert.IsTrue(s.IsDropBox);
        Assert.IsTrue(s.Enabled);
    }

    [TestMethod]
    public void Depot_EnvoieLeJsonEtLitLeVraiCode()
    {
        var calls = new List<(string Method, string Url, string Body)>();
        GoogleDrive.HttpResult Http(string method, string url, string? type, byte[]? body, string? bearer)
        {
            calls.Add((method, url, Encoding.UTF8.GetString(body!)));
            Assert.IsNull(bearer, "la clé part dans le corps, pas dans un en-tête");
            return new GoogleDrive.HttpResult(200, "{\"status\":201,\"message\":\"enregistré\"}");
        }

        var s = ReportUpload.Settings.Resolve(null, Url, Key);
        var upload = Rapport();
        var answer = ReportUpload.DropBox(s, upload, Http);

        Assert.AreEqual(201, answer.Status);
        Assert.AreEqual("enregistré", answer.Message);
        Assert.AreEqual(1, calls.Count);
        Assert.AreEqual(Url, calls[0].Url);
        var sent = GoogleDrive.Parse(calls[0].Body)!;
        Assert.AreEqual(Key, sent.Element("cle")!.Value);
        Assert.AreEqual(upload.ReportId, sent.Element("id")!.Value);
        Assert.AreEqual(upload.FileName, sent.Element("fichier")!.Value);
        Assert.AreEqual(upload.Sha256, sent.Element("sha256")!.Value);
        CollectionAssert.AreEqual(upload.Content, Convert.FromBase64String(sent.Element("contenu")!.Value));
    }

    [TestMethod]
    public void Depot_CodesDeLaBoite()
    {
        var s = ReportUpload.Settings.Resolve(null, Url, Key);
        ReportUpload.Answer With(int status, string body) =>
            ReportUpload.DropBox(s, Rapport(), (_, _, _, _, _) => new GoogleDrive.HttpResult(status, body));

        Assert.AreEqual(200, With(200, "{\"status\":200,\"message\":\"déjà reçu\"}").Status);
        Assert.AreEqual(409, With(200, "{\"status\":409,\"message\":\"autre\"}").Status);
        Assert.AreEqual(403, With(200, "{\"status\":403,\"message\":\"clé refusée\"}").Status);
        Assert.AreEqual(0, With(0, "délai dépassé").Status, "pas d'Internet : on réessaiera");
        // Page de connexion Google au lieu du JSON (boîte pas ouverte à « tout le monde ») : arrêt, tout reste en file.
        Assert.AreEqual(502, With(200, "<!DOCTYPE html><html>Connexion</html>").Status);
    }

    [TestMethod]
    public void FileDAttente_AvecLaBoite()
    {
        var s = ReportUpload.Settings.Resolve(null, Url, Key);
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jvtech-test-" + Guid.NewGuid().ToString("N"));
        var queue = System.IO.Path.Combine(dir, "a-envoyer");
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var html = System.IO.Path.Combine(dir, "rapport.html");
            System.IO.File.WriteAllText(html, "<html/>");
            ReportUpload.Queue(s, queue, "PF2ABC12-20261129-1735-7Q4K", new[] { html });
            var result = ReportUpload.SendPending(queue, u => ReportUpload.DropBox(s, u,
                (_, _, _, _, _) => new GoogleDrive.HttpResult(200, "{\"status\":201,\"message\":\"enregistré\"}")));
            Assert.AreEqual(1, result.Sent);
            Assert.AreEqual(0, result.Pending);
        }
        finally { System.IO.Directory.Delete(dir, true); }
    }
}
