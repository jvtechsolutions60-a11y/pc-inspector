extern alias maintenance;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using maintenance::PcMaintenance.Preparation;

namespace JvtechTests;

/// <summary>Choix de l'outil du constructeur d'après le fabricant lu dans Windows.</summary>
[TestClass]
public class ManufacturerTests
{
    [DataTestMethod]
    [DataRow("Dell Inc.", "Dell Command | Update")]
    [DataRow("LENOVO", "Lenovo System Update")]
    [DataRow("HP", "HP Image Assistant")]
    [DataRow("Hewlett-Packard", "HP Image Assistant")]
    [DataRow("HP Inc.", "HP Image Assistant")]
    [DataRow("Micro-Star International Co., Ltd.", null)]
    [DataRow("ASUSTeK COMPUTER INC.", null)]
    [DataRow("HPE", null)]
    [DataRow("", null)]
    public void OutilSelonLaMarque(string manufacturer, string? tool)
    {
        Assert.AreEqual(tool, Manufacturer.ToolFor(manufacturer));
    }
}
