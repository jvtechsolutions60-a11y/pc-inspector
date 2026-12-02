extern alias maintenance;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using maintenance::PcMaintenance.Maintenance;

namespace JvtechTests;

/// <summary>Pilote NVIDIA : lecture des réponses de nvidia.com (exemples recopiés, rien ne part sur Internet).</summary>
[TestClass]
public class NvidiaDriverTests
{
    private const string Lookup = @"<?xml version=""1.0"" encoding=""utf-8""?>
<LookupValueSearch><LookupValues>
  <LookupValue ParentID=""120"" RequiresProduct=""True""><Name>GeForce RTX 4070</Name><Value>1022</Value></LookupValue>
  <LookupValue ParentID=""129"" RequiresProduct=""True""><Name>GeForce RTX 4070 Laptop GPU</Name><Value>1023</Value></LookupValue>
</LookupValues></LookupValueSearch>";

    [TestMethod]
    public void Produit_TrouveSansLeMotNvidia()
    {
        Assert.AreEqual((120, 1022), NvidiaDriver.FindProduct(Lookup, "NVIDIA GeForce RTX 4070"));
        Assert.AreEqual((129, 1023), NvidiaDriver.FindProduct(Lookup, "NVIDIA GeForce RTX 4070  Laptop GPU"));
        Assert.IsNull(NvidiaDriver.FindProduct(Lookup, "NVIDIA GeForce RTX 4080"));
        Assert.IsNull(NvidiaDriver.FindProduct("pas du xml", "GeForce RTX 4070"));
    }

    [TestMethod]
    public void Offre_LueDansLeJson()
    {
        const string json = "{\"Success\":\"1\",\"IDS\":[{\"downloadInfo\":{\"Success\":\"1\",\"Version\":\"621.47\",\"Name\":\"GeForce%20Game%20Ready\","
            + "\"DownloadURL\":\"https://us.download.nvidia.com/Windows/621.47/621.47-desktop-win10-win11-64bit-international-dch-whql.exe\"}}]}";
        var offer = NvidiaDriver.ParseOffer(json)!;
        Assert.AreEqual("621.47", offer.Version);
        StringAssert.StartsWith(offer.DownloadUrl, "https://us.download.nvidia.com/");
        Assert.IsNull(NvidiaDriver.ParseOffer("{\"Success\":\"0\"}"));
        Assert.IsNull(NvidiaDriver.ParseOffer("<html>erreur</html>"));
    }

    [TestMethod]
    public void Adresse_SeulementNvidiaEnHttps()
    {
        Assert.IsTrue(NvidiaDriver.IsNvidiaDownload("https://us.download.nvidia.com/Windows/621.47/x.exe"));
        Assert.IsFalse(NvidiaDriver.IsNvidiaDownload("http://us.download.nvidia.com/Windows/621.47/x.exe"));
        Assert.IsFalse(NvidiaDriver.IsNvidiaDownload("https://nvidia.com.exemple.fr/x.exe"));
        Assert.IsFalse(NvidiaDriver.IsNvidiaDownload("https://us.download.nvidia.com/x.zip"));
    }

    [DataTestMethod]
    [DataRow("621.47", "566.36", true)]
    [DataRow("621.47", "621.47", false)]
    [DataRow("566.36", "621.47", false)]
    [DataRow("621.47", null, true)]
    [DataRow("pas une version", "566.36", false)]
    public void Comparaison(string offered, string? installed, bool newer)
    {
        Assert.AreEqual(newer, NvidiaDriver.IsNewer(offered, installed));
    }

    [TestMethod]
    public void NvidiaApp_DerniereVersionLueSurLaPage()
    {
        const string html = "<a href=\"https://us.download.nvidia.com/nvapp/client/11.0.7.237/NVIDIA_app_v11.0.7.237.exe\">ancienne</a>"
            + "<a href=\"https://us.download.nvidia.com/nvapp/client/11.0.8.299/NVIDIA_app_v11.0.8.299.exe\">Télécharger</a>";
        var offer = NvidiaDriver.ParseAppPage(html)!;
        Assert.AreEqual("11.0.8.299", offer.Version);
        Assert.AreEqual("https://us.download.nvidia.com/nvapp/client/11.0.8.299/NVIDIA_app_v11.0.8.299.exe", offer.DownloadUrl);
        Assert.IsNull(NvidiaDriver.ParseAppPage("<html>rien</html>"));
        Assert.IsNull(NvidiaDriver.ParseAppPage("https://exemple.fr/nvapp/client/11.0.8.299/NVIDIA_app_v11.0.8.299.exe"));
    }

    [DataTestMethod]
    [DataRow("11.0.8.299", "11.0.7.237", true)]
    [DataRow("11.0.8.299", "11.0.8.299", false)]
    [DataRow("11.0.7.237", "11.0.10.1", false)]
    [DataRow("11.0.8.299", null, true)]
    public void NvidiaApp_Comparaison(string offered, string? installed, bool newer)
    {
        Assert.AreEqual(newer, NvidiaDriver.IsNewerApp(offered, installed));
    }

    [TestMethod]
    public void Etat_AJourOuPas()
    {
        var gpu = new NvidiaDriver.Gpu("NVIDIA GeForce RTX 4070", "566.36");
        Assert.IsTrue(new NvidiaDriver.Status(gpu, "621.47", "11.0.7.237", "11.0.8.299").DriverOutdated);
        Assert.IsTrue(new NvidiaDriver.Status(gpu, "621.47", "11.0.7.237", "11.0.8.299").AppOutdated);
        Assert.IsFalse(new NvidiaDriver.Status(gpu, "566.36", "11.0.8.299", "11.0.8.299").DriverOutdated);
        Assert.IsFalse(new NvidiaDriver.Status(gpu, "566.36", "11.0.8.299", "11.0.8.299").AppOutdated);
        Assert.IsFalse(new NvidiaDriver.Status(gpu, null, null, "11.0.8.299").AppOutdated, "NVIDIA App absente : rien à proposer");
    }
}
