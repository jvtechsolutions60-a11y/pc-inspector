extern alias inspector;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using inspector::PcInspector.Report;

namespace JvtechTests;

/// <summary>Étiquette 105 × 149 mm pour la TSC MH240 : réglages, conversion en noir et blanc, commandes TSPL (rien n'est imprimé).</summary>
[TestClass]
public class TsplLabelTests
{
    [TestMethod]
    public void Reglages_ParDefaut()
    {
        var s = LabelPrinterSettings.Parse("");
        Assert.AreEqual("192.168.1.94", s.Ip);
        Assert.AreEqual(9100, s.Port);
        Assert.AreEqual(3, s.GapMm);
        Assert.AreEqual(1, s.Direction);
        Assert.AreEqual("", s.QrText, "pas de QR code par défaut");
    }

    [TestMethod]
    public void Reglages_LusEtReecrits()
    {
        var s = LabelPrinterSettings.Parse("# commentaire\r\nip = 192.168.1.50\r\nport=abc\r\nespace=2,5\r\nsens=0\r\nqr=https://exemple.fr\r\n");
        Assert.AreEqual("192.168.1.50", s.Ip);
        Assert.AreEqual(9100, s.Port, "port illisible : valeur par défaut");
        Assert.AreEqual(2.5, s.GapMm);
        Assert.AreEqual(0, s.Direction);
        Assert.AreEqual("https://exemple.fr", s.QrText);

        var again = LabelPrinterSettings.Parse(s.ToText());
        Assert.AreEqual(s.Ip, again.Ip);
        Assert.AreEqual(s.GapMm, again.GapMm);
        Assert.AreEqual(s.Direction, again.Direction);
        Assert.AreEqual(s.QrText, again.QrText);
    }

    [TestMethod]
    public void Commandes_SansTailleNiEspaceParDefaut()
    {
        var text = Encoding.ASCII.GetString(TsplLabel.Commands(new byte[104], 104, 1, new LabelPrinterSettings()));
        StringAssert.StartsWith(text, "DIRECTION 1\r\nREFERENCE 0,0\r\nSPEED 3\r\nDENSITY 12\r\nCLS\r\nBITMAP 0,0,104,1,0,");
        Assert.IsFalse(text.Contains("SIZE") || text.Contains("GAP") || text.Contains("QRCODE"));
        StringAssert.EndsWith(text, "\r\nPRINT 1,1\r\n");
    }

    [TestMethod]
    public void Reglages_FormatEtInversion()
    {
        var s = LabelPrinterSettings.Parse("format=oui\ninverser=OUI");
        Assert.IsTrue(s.SendFormat);
        Assert.IsTrue(s.Invert);
        Assert.IsFalse(LabelPrinterSettings.Parse("").SendFormat);
        var t = LabelPrinterSettings.Parse("vitesse=2\ndensite=99");
        Assert.AreEqual(2, t.Speed);
        Assert.AreEqual(12, t.Density, "densité hors limites : valeur par défaut");
    }

    [TestMethod]
    public void Reglages_GuillemetRefuseDansLeQr()
    {
        Assert.AreEqual("", LabelPrinterSettings.Parse("qr=a\"b").QrText);
    }

    [TestMethod]
    public void Image_NoirImprimeBlancLaisse()
    {
        // 10 points de large : noir, blanc, puis 8 points noirs ; 2 octets par ligne, fin de ligne blanche.
        const int width = 10;
        var stride = width * 4;
        var bgra = new byte[stride];
        for (var x = 0; x < width; x++)
        {
            var v = x == 1 ? (byte)255 : (byte)0;
            bgra[x * 4] = v; bgra[x * 4 + 1] = v; bgra[x * 4 + 2] = v; bgra[x * 4 + 3] = 255;
        }
        var packed = TsplLabel.Pack(bgra, stride, width, 1);
        Assert.AreEqual(2, packed.Length);
        Assert.AreEqual(0b0100_0000, packed[0]);
        Assert.AreEqual(0b0011_1111, packed[1]);
    }

    [TestMethod]
    public void Image_TransparentDevientBlanc()
    {
        var packed = TsplLabel.Pack(new byte[8 * 4], 8 * 4, 8, 1);
        Assert.AreEqual(0xFF, packed[0]);
    }

    [TestMethod]
    public void Commandes_FormatImageQrEtImpression()
    {
        var settings = new LabelPrinterSettings { GapMm = 2.5, SendFormat = true, QrText = "https://jvtechsolutions.fr" };
        var image = Enumerable.Repeat((byte)0xFF, TsplLabel.WidthDots / 8 * TsplLabel.HeightDots).ToArray();
        var data = TsplLabel.Commands(image, TsplLabel.WidthDots / 8, TsplLabel.HeightDots, settings);
        var text = Encoding.ASCII.GetString(data);
        StringAssert.StartsWith(text, "SIZE 104 mm,149 mm\r\nGAP 2.5 mm,0 mm\r\nDIRECTION 1\r\n");
        var bitmap = "BITMAP 0,0,104,1192,0,";
        var start = text.IndexOf(bitmap) + bitmap.Length;
        Assert.IsTrue(start > bitmap.Length);
        var after = text.Substring(start + image.Length);
        StringAssert.StartsWith(after, "\r\nQRCODE 606,905,L,6,A,0,\"https://jvtechsolutions.fr\"\r\n");
        StringAssert.EndsWith(text, "PRINT 1,1\r\n");
    }

    [DataTestMethod]
    [DataRow("CT1000MX500SSD1", "Crucial MX500")]
    [DataRow("Samsung SSD 860 QVO 1TB", "Samsung 860 QVO")]
    [DataRow("Samsung SSD 970 EVO Plus 1TB", "Samsung 970 EVO Plus")]
    [DataRow("Force MP510", "Force MP510")]
    [DataRow("SanDisk SDSSDA240G", "SanDisk")]
    [DataRow("KINGSTON SA400S37240G", "Kingston A400")]
    [DataRow("ST1000DM010-2EP102", "Seagate")]
    [DataRow("WD Blue SN570 1TB", "WD Blue SN570")]
    public void Disque_NomCommercial(string reference, string expected)
    {
        Assert.AreEqual(expected, ListingSpecs.DiskName(reference));
    }

    [DataTestMethod]
    [DataRow("ASUSTeK COMPUTER INC. ROG STRIX Z490-E GAMING", "ASUS ROG STRIX Z490-E GAMING")]
    [DataRow("Micro-Star International Co., Ltd. B450 TOMAHAWK", "MSI B450 TOMAHAWK")]
    [DataRow("Gigabyte Technology Co., Ltd. B550M DS3H", "Gigabyte B550M DS3H")]
    [DataRow("ASRock B450M Pro4", "ASRock B450M Pro4")]
    public void CarteMere_MarqueCourte(string board, string expected)
    {
        Assert.AreEqual(expected, ListingSpecs.ShortBrand(board));
    }
}
