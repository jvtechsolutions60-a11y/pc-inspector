extern alias maintenance;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using maintenance::PcMaintenance.Maintenance;

namespace JvtechTests;

/// <summary>Onglet « Affichage et veille » : règles fixes, sans rien modifier sur le PC qui lance les tests.</summary>
[TestClass]
public class DisplayPowerTests
{
    [TestMethod]
    public void Sleep_OnlyOnMains_BatteryUntouched()
    {
        Assert.IsTrue(DisplayPower.NoSleepSettings.All(s => s.Contains("-ac ") && s.EndsWith(" 0")));
        Assert.IsFalse(DisplayPower.NoSleepSettings.Any(s => s.Contains("-dc")));
        Assert.IsFalse(DisplayPower.NoSleepSettings.Any(s => s.StartsWith("monitor")));  // l'écran s'éteint toujours
    }

    [TestMethod]
    public void SmallIcons_Is32() => Assert.AreEqual(32, DisplayPower.SmallIconSize);

    [DataTestMethod]
    [DataRow(-2, -2, 100)]  // recommandé 150 % : la plus petite valeur est 100 %
    [DataRow(-2, 0, 150)]
    [DataRow(0, 0, 100)]    // recommandé 100 %
    [DataRow(-1, 3, 200)]
    public void PercentOf(int min, int relative, int expected) => Assert.AreEqual(expected, DisplayPower.PercentOf(min, relative));

    [TestMethod]
    public void PercentOf_OutOfList_IsNull()
    {
        Assert.IsNull(DisplayPower.PercentOf(0, -1));
        Assert.IsNull(DisplayPower.PercentOf(0, 12));
    }
}
