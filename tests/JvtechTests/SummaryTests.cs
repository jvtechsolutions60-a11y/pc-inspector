extern alias maintenance;
using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using maintenance::PcMaintenance.Maintenance;

namespace JvtechTests;

/// <summary>Cadres du haut de PC Maintenance et étapes déjà faites (données simulées).</summary>
[TestClass]
public class SummaryTests
{
    [DataTestMethod]
    [DataRow("Windows(R), Professional edition:\r\n    L'ordinateur est définitivement activé.", "Windows Professional edition")]
    [DataRow("\r\nWindows(R), Core edition:\r\n", "Windows Core edition")]
    [DataRow("", "")]
    public void Edition(string slmgr, string expected) => Assert.AreEqual(expected, Activation.Edition(slmgr));

    [TestMethod]
    public void Battery_DesktopOrUnknown_IsNull()
    {
        Assert.IsNull(Battery.From(1, 128, 255));
        Assert.IsNull(Battery.From(255, 255, 255));
    }

    [TestMethod]
    public void Battery_Laptop()
    {
        var b = Battery.From(1, 1, 86)!;
        Assert.AreEqual(86, b.Percent);
        Assert.IsTrue(b.OnMains);
        Assert.IsNull(Battery.From(0, 8, 255)!.Percent);
        Assert.IsFalse(Battery.From(0, 8, 40)!.OnMains);
    }

    [DataTestMethod]
    [DataRow(18.4, "18 % d'usure", "Bonne", "OkBrush")]
    [DataRow(-3.0, "0 % d'usure", "Bonne", "OkBrush")]          // capacité réelle au-dessus de la capacité d'origine
    [DataRow(40.0, "40 % d'usure", "À remplacer bientôt", "WarningBrush")]
    [DataRow(61.0, "61 % d'usure", "À remplacer", "DangerBrush")]
    public void BatteryWear(double wear, string text, string verdict, string brush) =>
        Assert.AreEqual((text, verdict, brush), Battery.Judge(wear));

    [TestMethod]
    public void BatteryWear_Unknown() => Assert.AreEqual("?", Battery.Judge(null).Text);

    private static readonly DateTime Now = new(2026, 12, 22, 19, 0, 0);

    [TestMethod]
    public void DoneSteps_OnlyThisPc_AndRecent()
    {
        var lines = new[]
        {
            "DESKTOP-A|Clean|2026-12-22T16:40:00",
            "DESKTOP-B|Gpu|2026-12-22T16:40:00",        // autre PC
            "DESKTOP-A|Adw|2026-12-18T10:00:00",        // plus de 3 jours
            "ligne abîmée",
            "desktop-a|Gpu|2026-12-21T09:00:00",        // même PC, casse différente
        };
        var done = StepMemory.Parse(lines, "DESKTOP-A", Now);
        CollectionAssert.AreEquivalent(new[] { "Clean", "Gpu" }, done.Keys.ToArray());
        Assert.AreEqual(new DateTime(2026, 12, 22, 16, 40, 0), done["Clean"]);
    }

    [TestMethod]
    public void DoneSteps_Update_ReplacesAndForgetsOld()
    {
        var lines = new[] { "DESKTOP-A|Clean|2026-12-21T10:00:00", "DESKTOP-A|Adw|2026-12-10T10:00:00", "DESKTOP-B|Clean|2026-12-22T10:00:00" };
        var updated = StepMemory.Update(lines, "DESKTOP-A", "Clean", Now);
        CollectionAssert.AreEqual(new[] { "DESKTOP-B|Clean|2026-12-22T10:00:00", "DESKTOP-A|Clean|2026-12-22T19:00:00" }, updated);
    }
}
