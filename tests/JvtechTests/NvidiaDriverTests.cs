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
}
