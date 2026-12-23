using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace JvtechTests;

/// <summary>
/// Dans App.xaml, un style « BasedOn » doit venir après le style dont il hérite : sinon le logiciel plante à
/// l'ouverture (cas de PC Maintenance 1.0.162, ressource « StepStatus » introuvable).
/// </summary>
[TestClass]
public class XamlResourceOrderTests
{
    [DataTestMethod]
    [DataRow("src/PcMaintenance/App.xaml")]
    public void BasedOn_AfterItsBase(string relative)
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PcInspector.sln"))) dir = dir.Parent;
        Assert.IsNotNull(dir, "Racine du dépôt introuvable.");
        var text = File.ReadAllText(Path.Combine(dir!.FullName, relative));
        var keys = Regex.Matches(text, @"x:Key=""(\w+)""").Cast<Match>().Select(m => (m.Groups[1].Value, m.Index)).ToList();
        foreach (Match m in Regex.Matches(text, @"BasedOn=""\{StaticResource (\w+)\}"""))
        {
            var local = keys.Where(k => k.Value == m.Groups[1].Value).ToList();
            if (local.Count == 0) continue;  // style de la charte commune (Theme.xaml), chargée en premier
            Assert.IsTrue(local.Min(k => k.Index) < m.Index, $"{relative} : « {m.Groups[1].Value} » est utilisé avant d'être défini.");
        }
    }
}
