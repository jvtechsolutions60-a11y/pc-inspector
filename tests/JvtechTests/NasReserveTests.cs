extern alias maintenance;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using maintenance::PcMaintenance.Maintenance;

namespace JvtechTests;

/// <summary>Réserve de téléchargements sur le NAS : réglage et chemin du partage (rien n'est lu sur le réseau).</summary>
[TestClass]
public class NasReserveTests
{
    [TestMethod]
    public void NoFile_DefaultFolder() => Assert.AreEqual(NasReserve.DefaultFolder, NasReserve.Parse(null));

    [TestMethod]
    public void EmptyValue_Disabled() => Assert.IsNull(NasReserve.Parse(new[] { "dossier=" }));

    [TestMethod]
    public void CustomFolder() =>
        Assert.AreEqual(@"\\nas\atelier\cache", NasReserve.Parse(new[] { "; réserve de l'atelier", @"dossier=""\\nas\atelier\cache""" }));

    [DataTestMethod]
    [DataRow(@"\\192.168.1.112\jvtech\Telechargements PC Maintenance", @"\\192.168.1.112\jvtech")]
    [DataRow(@"\\nas\partage", @"\\nas\partage")]
    [DataRow(@"D:\Reserve", @"D:\")]
    public void ShareRoot(string folder, string expected) => Assert.AreEqual(expected, NasReserve.ShareRoot(folder));
}
