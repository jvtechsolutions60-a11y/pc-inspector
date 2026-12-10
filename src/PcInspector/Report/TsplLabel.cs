using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PcInspector.Report;

/// <summary>Réglages de l'imprimante d'étiquettes TSC, gardés dans Paramètres\etiquette.ini (sur la clé en mode USB).</summary>
public sealed class LabelPrinterSettings
{
    public string Ip { get; set; } = "192.168.1.94";
    public int Port { get; set; } = 9100;
    /// <summary>Espace entre deux étiquettes, en mm (0 = rouleau continu).</summary>
    public double GapMm { get; set; } = 3;
    /// <summary>Sens d'impression TSPL : 0 ou 1, pour retourner l'étiquette si elle sort à l'envers.</summary>
    public int Direction { get; set; } = 1;
    /// <summary>Adresse d'un QR code facultatif (vide par défaut : Julien n'en veut pas, 10/12).</summary>
    public string QrText { get; set; } = "";
    /// <summary>Renvoyer SIZE et GAP à chaque étiquette. Non par défaut : l'imprimante est déjà calibrée (GAPDETECT).</summary>
    public bool SendFormat { get; set; }
    /// <summary>Vitesse d'impression (pouces/s) : 3, conseillé sur la MH240 le 10/12 pour limiter les zones pâles.</summary>
    public int Speed { get; set; } = 3;
    /// <summary>Densité (chauffe) de 0 à 15 : 12 conseillé sur la MH240 le 10/12.</summary>
    public int Density { get; set; } = 12;
    /// <summary>Inverser le noir et le blanc de l'image, si une imprimante lit les bits à l'envers.</summary>
    public bool Invert { get; set; }

    public static string FilePath => Path.Combine(AppPaths.SettingsFolder, "etiquette.ini");

    public static LabelPrinterSettings Load()
    {
        try { return File.Exists(FilePath) ? Parse(File.ReadAllText(FilePath)) : new LabelPrinterSettings(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new LabelPrinterSettings(); }
    }

    public void Save()
    {
        try
        {
            AppPaths.EnsureFolder(AppPaths.SettingsFolder);
            File.WriteAllText(FilePath, ToText(), new UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static LabelPrinterSettings Parse(string text)
    {
        var s = new LabelPrinterSettings();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line.Substring(0, eq).Trim().ToLowerInvariant();
            var value = line.Substring(eq + 1).Trim();
            switch (key)
            {
                case "ip": if (value.Length > 0) s.Ip = value; break;
                case "port": if (int.TryParse(value, out var port) && port is > 0 and < 65536) s.Port = port; break;
                case "espace":
                    if (double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var gap) && gap is >= 0 and <= 20) s.GapMm = gap;
                    break;
                case "sens": if (value is "0" or "1") s.Direction = value == "1" ? 1 : 0; break;
                case "qr": if (!value.Contains("\"")) s.QrText = value; break;
                case "format": s.SendFormat = Yes(value); break;
                case "vitesse": if (int.TryParse(value, out var speed) && speed is >= 1 and <= 12) s.Speed = speed; break;
                case "densite": if (int.TryParse(value, out var density) && density is >= 0 and <= 15) s.Density = density; break;
                case "inverser": s.Invert = Yes(value); break;
            }
        }
        return s;
    }

    private static bool Yes(string value) => value.Equals("oui", StringComparison.OrdinalIgnoreCase) || value == "1";

    public string ToText() => string.Join("\r\n", new[]
    {
        "# Imprimante d'étiquettes TSC (TSPL, port RAW 9100)",
        "ip=" + Ip,
        "port=" + Port.ToString(CultureInfo.InvariantCulture),
        "# espace entre deux étiquettes en mm (0 = rouleau continu)",
        "espace=" + GapMm.ToString("0.##", CultureInfo.InvariantCulture),
        "# sens : 0 ou 1, à changer si l'étiquette sort à l'envers",
        "sens=" + Direction.ToString(CultureInfo.InvariantCulture),
        "# qr=adresse web pour ajouter un QR code en bas à droite (vide = pas de QR code)",
        "qr=" + QrText,
        "# format=oui renvoie la taille (104 x 149 mm) et l'espace à chaque étiquette ; inutile si l'imprimante est calibrée",
        "format=" + (SendFormat ? "oui" : "non"),
        "# vitesse (1 à 12) et densité (0 à 15) : plus lent ou plus chaud si l'impression est pâle",
        "vitesse=" + Speed.ToString(CultureInfo.InvariantCulture),
        "densite=" + Density.ToString(CultureInfo.InvariantCulture),
        "# inverser=oui si l'étiquette sort en négatif (fond noir)",
        "inverser=" + (Invert ? "oui" : "non"),
        "",
    });
}

/// <summary>
/// Fiche du PC sur une étiquette 105 × 149 mm, imprimée sur une TSC (MH240 et autres TSPL) en réseau.
/// L'étiquette est dessinée en image noir et blanc (accents et mise en page garantis, sans dépendre des polices
/// de l'imprimante), envoyée par la commande BITMAP ; le QR code est tracé par l'imprimante (QRCODE).
/// </summary>
public static class TsplLabel
{
    // Tête de 104 mm à 203 dpi (8 points par mm) ; étiquette de 149 mm de haut.
    public const int WidthDots = 832;
    public const int HeightDots = 1192;
    public const int QrX = 606, QrY = 905, QrCell = 6;
    // Zone utile validée sur papier le 10/12 : x de 36 à 826, pour ne rien couper si le rouleau bouge un peu.
    private const int FrameLeft = 36, FrameTop = 6, FrameWidth = 790, FrameHeight = 1180;

    /// <summary>Ce qui est imprimé : titre, lignes du tableau et date du contrôle.</summary>
    public sealed class Content
    {
        public string Title { get; set; } = "";
        /// <summary>Deuxième ligne du titre, un peu plus petite (« RTX 5060 Ti 8 Go · 32 Go »).</summary>
        public string Subtitle { get; set; } = "";
        public List<(string Label, string Value)> Rows { get; set; } = new();
        public DateTime Date { get; set; } = DateTime.Now;
    }

    /// <summary>Dessine l'étiquette, la convertit pour l'imprimante et l'envoie. À appeler depuis la fenêtre (dessin WPF).</summary>
    public static byte[] Build(Content content, LabelPrinterSettings settings)
    {
        var visual = Render(content, settings.QrText);
        var bitmap = new RenderTargetBitmap(WidthDots, HeightDots, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var stride = WidthDots * 4;
        var pixels = new byte[stride * HeightDots];
        bitmap.CopyPixels(pixels, stride, 0);
        var packed = Pack(pixels, stride, WidthDots, HeightDots);
        if (settings.Invert) for (var i = 0; i < packed.Length; i++) packed[i] = (byte)~packed[i];
        return Commands(packed, WidthDots / 8, HeightDots, settings);
    }

    /// <summary>Envoie les commandes à l'imprimante (port RAW), avec un délai court si elle ne répond pas.</summary>
    public static void Send(byte[] data, LabelPrinterSettings settings)
    {
        using var client = new TcpClient();
        var connect = client.BeginConnect(settings.Ip, settings.Port, null, null);
        if (!connect.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(4)))
            throw new IOException($"l'imprimante {settings.Ip} ne répond pas (allumée ? même réseau ?)");
        client.EndConnect(connect);
        client.SendTimeout = 15000;
        using var stream = client.GetStream();
        stream.Write(data, 0, data.Length);
        stream.Flush();
    }

    /// <summary>
    /// Image BGRA (prémultipliée, fond blanc) vers 1 bit par point, ligne par ligne, octet de poids fort à gauche.
    /// En TSPL, un bit à 1 laisse le point blanc et un bit à 0 l'imprime en noir.
    /// </summary>
    public static byte[] Pack(byte[] bgra, int stride, int width, int height)
    {
        var rowBytes = (width + 7) / 8;
        var packed = new byte[rowBytes * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = y * stride + x * 4;
                // Pixel transparent = blanc.
                var alpha = bgra[i + 3];
                var luminance = (bgra[i] * 0.114 + bgra[i + 1] * 0.587 + bgra[i + 2] * 0.299) + (255 - alpha);
                // Seuil haut : les bords gris des lettres deviennent noirs, les traits sortent plus épais sur la tête thermique.
                var white = luminance >= 200;
                if (white) packed[y * rowBytes + x / 8] |= (byte)(0x80 >> (x % 8));
            }
            // Bits de remplissage en bout de ligne : blancs.
            for (var x = width; x < rowBytes * 8; x++) packed[y * rowBytes + x / 8] |= (byte)(0x80 >> (x % 8));
        }
        return packed;
    }

    /// <summary>Programme TSPL complet : format, image, QR code, une étiquette.</summary>
    public static byte[] Commands(byte[] packed, int rowBytes, int height, LabelPrinterSettings settings)
    {
        var inv = CultureInfo.InvariantCulture;
        var head = new StringBuilder();
        if (settings.SendFormat)
            head.Append("SIZE 104 mm,149 mm\r\n").Append(string.Format(inv, "GAP {0:0.##} mm,0 mm\r\n", settings.GapMm));
        head.Append(string.Format(inv, "DIRECTION {0}\r\n", settings.Direction))
            .Append("REFERENCE 0,0\r\n")
            .Append(string.Format(inv, "SPEED {0}\r\nDENSITY {1}\r\n", settings.Speed, settings.Density))
            .Append("CLS\r\n")
            .Append(string.Format(inv, "BITMAP 0,0,{0},{1},0,", rowBytes, height));
        var qr = settings.QrText.Replace("\"", "");
        var tail = (qr.Length > 0 ? string.Format(inv, "\r\nQRCODE {0},{1},L,{2},A,0,\"{3}\"\r\n", QrX, QrY, QrCell, qr) : "\r\n")
                   + "PRINT 1,1\r\n";
        var ascii = Encoding.ASCII;
        return ascii.GetBytes(head.ToString()).Concat(packed).Concat(ascii.GetBytes(tail)).ToArray();
    }

    // ---------- Dessin ----------

    private static readonly FontFamily Font = new("Segoe UI");

    private static FrameworkElement Render(Content content, string qrText)
    {
        var canvas = new Canvas { Width = WidthDots, Height = HeightDots, Background = Brushes.White };
        TextOptions.SetTextRenderingMode(canvas, TextRenderingMode.Grayscale);

        // Cadre arrondi et bandeau noir.
        Place(canvas, new Border
        {
            Width = FrameWidth, Height = FrameHeight,
            BorderBrush = Brushes.Black, BorderThickness = new Thickness(5), CornerRadius = new CornerRadius(18),
        }, FrameLeft, FrameTop);
        var header = new Border
        {
            Width = FrameWidth, Height = 114, Background = Brushes.Black, CornerRadius = new CornerRadius(18, 18, 0, 0),
            Child = Stack(
                Text("JVDestock", 52, FontWeights.Bold, Brushes.White, TextAlignment.Center),
                Text("PC contrôlé et préparé par JVTECH Solutions", 25, FontWeights.SemiBold, Brushes.White, TextAlignment.Center)),
            Padding = new Thickness(0, 4, 0, 0),
        };
        Place(canvas, header, FrameLeft, FrameTop);

        const double left = 62, width = 738;
        // Titre sur deux lignes : chacune réduite si elle est trop longue, jamais coupée.
        Place(canvas, Fit(Text(content.Title.Trim(), 46, FontWeights.Bold, Brushes.Black, TextAlignment.Left), width, 62), left, 134);
        Place(canvas, Fit(Text(content.Subtitle.Trim(), 38, FontWeights.Bold, Brushes.Black, TextAlignment.Left), width, 52), left, 198);
        Place(canvas, Rule(width), left, 262);

        // Tableau des composants, réduit s'il ne tient pas.
        var grid = new Grid { Width = width };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(186) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string? previous = null;
        foreach (var (label, value) in content.Rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = grid.RowDefinitions.Count - 1;
            var name = Text(label == previous ? "" : label, 25, FontWeights.Bold, Brushes.Black, TextAlignment.Left);
            name.Margin = new Thickness(0, 0, 8, 12);
            var text = Text(value, 25, FontWeights.SemiBold, Brushes.Black, TextAlignment.Left);
            text.TextWrapping = TextWrapping.Wrap;
            text.Margin = new Thickness(0, 0, 0, 12);
            Grid.SetRow(name, row);
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            grid.Children.Add(name);
            grid.Children.Add(text);
            previous = label;
        }
        Place(canvas, Fit(grid, width, 600), left, 282);
        Place(canvas, Rule(width), left, 890);

        // Bas de l'étiquette : date, référence à écrire à la main, garantie ; le QR code facultatif est ajouté par l'imprimante à droite.
        var bottom = Stack(
            Text($"Contrôlé le {content.Date:dd/MM/yyyy}", 30, FontWeights.Bold, Brushes.Black, TextAlignment.Left),
            Text("Réf. stock : ____________", 25, FontWeights.SemiBold, Brushes.Black, TextAlignment.Left),
            Text("Garantie légale de conformité : 2 ans", 25, FontWeights.SemiBold, Brushes.Black, TextAlignment.Left));
        foreach (FrameworkElement child in bottom.Children) child.Margin = new Thickness(0, 0, 0, 10);
        Place(canvas, Fit(bottom, string.IsNullOrWhiteSpace(qrText) ? width : QrX - left - 16, 200), left, 912);

        var footer = Text("Une équipe à votre écoute · jvtechsolutions.fr", 27, FontWeights.Bold, Brushes.Black, TextAlignment.Center);
        footer.Width = width;
        Place(canvas, Fit(footer, width, 44), left, 1124);

        canvas.Measure(new Size(WidthDots, HeightDots));
        canvas.Arrange(new Rect(0, 0, WidthDots, HeightDots));
        canvas.UpdateLayout();
        return canvas;
    }

    private static void Place(Canvas canvas, UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        canvas.Children.Add(element);
    }

    // Garde la taille prévue, réduit seulement ce qui déborde.
    private static Viewbox Fit(FrameworkElement child, double maxWidth, double maxHeight) => new()
    {
        Child = child, MaxWidth = maxWidth, MaxHeight = maxHeight,
        Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left,
    };

    private static Border Rule(double width) => new() { Width = width, Height = 4, Background = Brushes.Black };

    private static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static TextBlock Text(string text, double size, FontWeight weight, Brush brush, TextAlignment alignment) => new()
    {
        Text = text, FontFamily = Font, FontSize = size, FontWeight = weight, Foreground = brush, TextAlignment = alignment,
    };
}
