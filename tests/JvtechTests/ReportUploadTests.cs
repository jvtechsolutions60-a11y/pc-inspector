extern alias inspector;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using inspector::PcInspector.Report;

namespace JvtechTests;

/// <summary>
/// Numéro unique des rapports et envoi au serveur JVTECH : un rapport n'est retiré de la file d'attente que si le
/// serveur confirme l'avoir. Serveur simulé : rien ne part sur le réseau.
/// </summary>
[TestClass]
public class ReportUploadTests
{
    private string _queue = "";

    [TestInitialize]
    public void Setup() => _queue = Path.Combine(Path.GetTempPath(), "jvtech-envoi-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_queue)) Directory.Delete(_queue, recursive: true);
    }

    private static readonly ReportUpload.Settings Reglé = ReportUpload.Settings.Parse("adresse = https://rapports.exemple.fr/depot\ncle = essai");

    private string Rapport(string id, string contenu = "<html>rapport</html>", string ext = ".html")
    {
        Directory.CreateDirectory(_queue);
        var source = Path.Combine(_queue, "..", Guid.NewGuid().ToString("N") + ext);
        File.WriteAllText(source, contenu);
        ReportUpload.Queue(Reglé, _queue, id, new[] { source });
        File.Delete(source);
        return Path.Combine(_queue, id + ext);
    }

    [TestMethod]
    public void NumeroDeRapport_FormeAttendue()
    {
        var id = ReportInfo.NewReportId("PF2ABC12", new DateTime(2026, 11, 29, 17, 35, 0));
        StringAssert.StartsWith(id, "PF2ABC12-20261129-1735-");
        Assert.IsTrue(ReportInfo.IsReportId(id), id);
        var tirage = id.Substring(id.LastIndexOf('-') + 1);
        Assert.AreEqual(4, tirage.Length);
        Assert.IsTrue(tirage.All(c => ReportInfo.IdAlphabet.IndexOf(c) >= 0), "pas de 0, O, 1, I, L : " + tirage);
    }

    [TestMethod]
    public void NumeroDeRapport_DifferentAChaqueFois()
    {
        var date = new DateTime(2026, 11, 29, 17, 35, 0);
        var ids = Enumerable.Range(0, 200).Select(_ => ReportInfo.NewReportId("PF2ABC12", date)).ToList();
        // 31^4 ≈ 923 000 tirages possibles : 200 numéros identiques sur la même minute seraient anormaux.
        Assert.IsTrue(ids.Distinct().Count() >= 195);
    }

    [TestMethod]
    public void NumeroDeSerie_Nettoye()
    {
        Assert.AreEqual("MB12345", ReportInfo.IdSerial("mb-123/45 (carte mère)"));
        Assert.AreEqual(20, ReportInfo.IdSerial(new string('A', 40)).Length);
        // Sans numéro de série : le nom du PC (ou « PC »), jamais un numéro invalide.
        Assert.IsTrue(ReportInfo.IsReportId(ReportInfo.NewReportId("", DateTime.Now)));
        Assert.IsTrue(ReportInfo.IsReportId(ReportInfo.NewReportId("é è ç", DateTime.Now)));
    }

    [TestMethod]
    public void NumeroDeRapport_Refuse_SiMalForme()
    {
        Assert.IsFalse(ReportInfo.IsReportId(null));
        Assert.IsFalse(ReportInfo.IsReportId(""));
        Assert.IsFalse(ReportInfo.IsReportId("../../etc-20261129-1735-7Q4K"));
        Assert.IsFalse(ReportInfo.IsReportId("PF2ABC12-20261129-1735-7Q4O"));
        Assert.IsFalse(ReportInfo.IsReportId("PF2ABC12-2026112-1735-7Q4K"));
    }

    [TestMethod]
    public void Reglages_HttpsObligatoire()
    {
        Assert.IsTrue(Reglé.Enabled);
        var clair = ReportUpload.Settings.Parse("adresse = http://rapports.exemple.fr/depot\ncle = essai");
        Assert.IsFalse(clair.Enabled, "jamais d'envoi en clair");
        var ftp = ReportUpload.Settings.Parse("adresse = ftp://nas/depot\ncle = essai");
        Assert.IsFalse(ftp.Enabled);
        var sansCle = ReportUpload.Settings.Parse("adresse = https://rapports.exemple.fr/depot");
        Assert.IsFalse(sansCle.Enabled);
        Assert.IsFalse(ReportUpload.Settings.Parse("").Enabled, "sans envoi.ini : rien n'est envoyé");
    }

    [TestMethod]
    public void SansReglage_RienNestMisDeCote()
    {
        var source = Path.GetTempFileName();
        try
        {
            ReportUpload.Queue(ReportUpload.Settings.Parse(""), _queue, "PF2ABC12-20261129-1735-7Q4K", new[] { source });
            Assert.IsFalse(Directory.Exists(_queue));
        }
        finally { File.Delete(source); }
    }

    [TestMethod]
    public void Envoye_PuisRetireDeLaFile()
    {
        var fichier = Rapport("PF2ABC12-20261129-1735-7Q4K");
        var recus = new List<ReportUpload.Upload>();
        var result = ReportUpload.SendPending(_queue, u => { recus.Add(u); return new ReportUpload.Answer(201, "enregistré"); });

        Assert.AreEqual(1, result.Sent);
        Assert.AreEqual(0, result.Pending);
        Assert.IsFalse(File.Exists(fichier));
        Assert.AreEqual("PF2ABC12-20261129-1735-7Q4K", recus[0].ReportId);
        Assert.AreEqual("PF2ABC12-20261129-1735-7Q4K.html", recus[0].FileName);
        Assert.AreEqual(ReportUpload.Sha256(recus[0].Content), recus[0].Sha256);
    }

    [TestMethod]
    public void DejaRecu_CompteCommeEnvoye()
    {
        Rapport("PF2ABC12-20261129-1735-7Q4K");
        var result = ReportUpload.SendPending(_queue, _ => new ReportUpload.Answer(200, "déjà reçu"));
        Assert.AreEqual(1, result.Sent);
        Assert.AreEqual(0, result.Pending);
    }

    [TestMethod]
    public void ServeurInjoignable_ToutResteEnAttente()
    {
        var a = Rapport("PF2ABC12-20261129-1735-7Q4K");
        var b = Rapport("PF2ABC12-20261129-1740-8R5M", ext: ".pdf");
        var essais = 0;
        var result = ReportUpload.SendPending(_queue, _ => { essais++; return new ReportUpload.Answer(0, "délai dépassé"); });

        Assert.AreEqual(0, result.Sent);
        Assert.AreEqual(2, result.Pending);
        Assert.AreEqual(1, essais, "serveur absent : on n'insiste pas sur les autres fichiers");
        Assert.IsTrue(File.Exists(a) && File.Exists(b));
        StringAssert.Contains(result.Error, "injoignable");

        // Plus tard, le serveur répond : tout part.
        var ensuite = ReportUpload.SendPending(_queue, _ => new ReportUpload.Answer(201, ""));
        Assert.AreEqual(2, ensuite.Sent);
        Assert.AreEqual(0, ensuite.Pending);
    }

    [TestMethod]
    public void CleRefusee_ToutReste()
    {
        var a = Rapport("PF2ABC12-20261129-1735-7Q4K");
        var result = ReportUpload.SendPending(_queue, _ => new ReportUpload.Answer(401, ""));
        Assert.AreEqual(1, result.Pending);
        Assert.IsTrue(File.Exists(a));
        StringAssert.Contains(result.Error, "clé d'envoi refusée");
    }

    [TestMethod]
    public void MemeNumeroAutreContenu_MisDeCoteSansEcraser()
    {
        var a = Rapport("PF2ABC12-20261129-1735-7Q4K");
        var result = ReportUpload.SendPending(_queue, _ => new ReportUpload.Answer(409, "conflit"));
        Assert.AreEqual(0, result.Pending, "plus renvoyé à chaque lancement");
        Assert.IsFalse(File.Exists(a));
        Assert.IsTrue(File.Exists(Path.Combine(ReportUpload.RejectedFolder(_queue), Path.GetFileName(a))), "gardé à part, jamais effacé");
    }

    [TestMethod]
    public void FichierInconnu_JamaisEnvoye()
    {
        Directory.CreateDirectory(_queue);
        File.WriteAllText(Path.Combine(_queue, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(_queue, "pas-un-numero.html"), "x");
        var envois = 0;
        ReportUpload.SendPending(_queue, _ => { envois++; return new ReportUpload.Answer(201, ""); });
        Assert.AreEqual(0, envois);
    }
}
