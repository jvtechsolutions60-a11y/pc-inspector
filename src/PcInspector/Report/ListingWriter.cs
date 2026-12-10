using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PcInspector.Collectors;

namespace PcInspector.Report;

/// <summary>Ce que le logiciel ne peut pas lire : saisi à la main dans la fenêtre du texte d'annonce.</summary>
public sealed class ListingExtras
{
    public string Case { get; set; } = "";
    public string PowerSupply { get; set; } = "";
    public string Cooler { get; set; } = "";
    public string Condition { get; set; } = "";
    public string Notes { get; set; } = "";
}

/// <summary>Composants du PC relevés une fois, pour composer le titre et le descriptif d'une annonce.</summary>
public sealed class ListingSpecs
{
    private const double Gb = 1024d * 1024 * 1024;

    public bool IsLaptop { get; private set; }
    public string Kind { get; private set; } = "PC";
    public string Model { get; private set; } = "";
    public bool IsCustomBuild { get; private set; }
    public string Cpu { get; private set; } = "";
    public string CpuDetail { get; private set; } = "";
    public int CpuCores { get; private set; }
    public int CpuThreads { get; private set; }
    public string Board { get; private set; } = "";
    public string Ram { get; private set; } = "";
    public string RamShort { get; private set; } = "";
    /// <summary>« 32 Go DDR4 (2 × 16 Go) », sans la fréquence : pour l'étiquette.</summary>
    public string RamLabel { get; private set; } = "";
    public List<string> Ramsticks { get; } = new();
    public List<string> Gpus { get; } = new();
    public string GpuShort { get; private set; } = "";
    public List<string> Disks { get; } = new();
    /// <summary>« SSD SATA 1 To (Crucial MX500) - bon » : pour l'étiquette.</summary>
    public List<string> LabelDisks { get; } = new();
    public string StorageShort { get; private set; } = "";
    public string Screen { get; private set; } = "";
    public string Battery { get; private set; } = "";
    public List<string> Connectivity { get; } = new();
    public string Windows { get; private set; } = "";

    public static ListingSpecs Collect()
    {
        var s = new ListingSpecs();
        Try(() => s.ReadSystem());
        Try(() => s.ReadCpu());
        Try(() => s.ReadRam());
        Try(() => s.ReadGpu());
        Try(() => s.ReadDisks());
        Try(() => s.ReadScreen());
        Try(() => s.ReadBattery());
        Try(() => s.ReadConnectivity());
        Try(() => s.ReadWindows());
        return s;
    }

    // Une lecture qui échoue laisse sa ligne vide au lieu de bloquer tout le texte.
    private static void Try(Action read)
    {
        try { read(); }
        catch (Exception ex) when (ex is System.Management.ManagementException or UnauthorizedAccessException or InvalidOperationException
                                       or InvalidCastException or System.Runtime.InteropServices.COMException) { }
    }

    private void ReadSystem()
    {
        var chassis = Wmi.QueryOptional("SELECT ChassisTypes FROM Win32_SystemEnclosure").FirstOrDefault()?["ChassisTypes"] as ushort[];
        var type = chassis?.FirstOrDefault() ?? 0;
        IsLaptop = type is 8 or 9 or 10 or 11 or 14 or 30 or 31 or 32;
        Kind = type switch
        {
            8 or 9 or 10 or 14 => "PC portable",
            30 or 31 or 32 => "PC portable 2 en 1",
            13 => "PC tout-en-un",
            35 or 36 => "Mini PC",
            3 or 4 or 5 or 6 or 7 or 15 or 16 => "PC fixe",
            _ => "PC",
        };
        Model = MachineIdentity.Model();
        IsCustomBuild = Model.StartsWith("PC monté");
        var board = Wmi.QueryOptional("SELECT Manufacturer, Product FROM Win32_BaseBoard").FirstOrDefault();
        Board = $"{MachineIdentity.Clean(board?.Str("Manufacturer"))} {MachineIdentity.Clean(board?.Str("Product"))}".Trim();
    }

    private void ReadCpu()
    {
        var cpu = Wmi.Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor").FirstOrDefault();
        Cpu = LabelWriter.Shorten(cpu?.Str("Name")) ?? "";
        var parts = new List<string>();
        if (cpu?.ULong("NumberOfCores") is > 0 and var cores) { parts.Add($"{cores} cœurs"); CpuCores = (int)cores.Value; }
        if (cpu?.ULong("NumberOfLogicalProcessors") is > 0 and var threads) { parts.Add($"{threads} threads"); CpuThreads = (int)threads.Value; }
        if (cpu?.ULong("MaxClockSpeed") is > 0 and var mhz && !Cpu.Contains("GHz")) parts.Add($"{mhz / 1000.0:0.0#} GHz");
        CpuDetail = string.Join(", ", parts);
    }

    private void ReadRam()
    {
        var modules = Wmi.Query("SELECT Capacity, SMBIOSMemoryType, Speed, ConfiguredClockSpeed, Manufacturer, PartNumber FROM Win32_PhysicalMemory");
        var total = modules.Aggregate(0UL, (sum, m) => sum + (m.ULong("Capacity") ?? 0));
        if (total == 0) return;
        var type = modules.Select(m => MemoryType(m.ULong("SMBIOSMemoryType"))).FirstOrDefault(t => t is not null);
        var speed = modules.Select(m => m.ULong("Speed") is > 0 ? m.ULong("Speed") : m.ULong("ConfiguredClockSpeed")).Max();
        var sizes = modules.Select(m => Math.Round((m.ULong("Capacity") ?? 0) / Gb)).ToList();
        var layout = sizes.Distinct().Count() == 1 ? $"{sizes.Count} × {sizes[0]} Go" : string.Join(" + ", sizes.Select(g => $"{g} Go"));
        RamShort = $"{Math.Round(total / Gb)} Go" + (type is null ? "" : " " + type);
        Ram = RamShort + (speed is > 0 ? $" {speed} MHz" : "") + $" ({layout})";
        RamLabel = RamShort + $" ({layout})";
        foreach (var group in modules.GroupBy(m => $"{Clean(m.Str("Manufacturer"))} {Clean(m.Str("PartNumber"))}".Trim()).Where(g => g.Key.Length > 0))
            Ramsticks.Add((group.Count() > 1 ? $"{group.Count()} × " : "") + group.Key);
    }

    private void ReadGpu()
    {
        foreach (var gpu in Wmi.Query("SELECT Name, AdapterRAM FROM Win32_VideoController"))
        {
            var name = gpu.Str("Name");
            if (string.IsNullOrWhiteSpace(name) || name!.Contains("Basic") || name.Contains("Remote") || name.Contains("Virtual")) continue;
            var memory = GpuCollector.VideoMemory(name) ?? gpu.ULong("AdapterRAM");
            var clean = name.Replace("(R)", "").Replace("(TM)", "").Trim();
            var dedicated = !(clean.StartsWith("Intel") && !clean.Contains("Arc")) && !clean.Contains("Radeon(TM) Graphics") && clean != "AMD Radeon Graphics";
            Gpus.Add(clean + (dedicated && memory is > 512UL * 1024 * 1024 ? $" {Math.Round(memory.Value / Gb)} Go" : ""));
        }
        GpuShort = Gpus.FirstOrDefault(g => !g.StartsWith("Intel") || g.Contains("Arc")) ?? "";
    }

    private void ReadDisks()
    {
        var reliability = Wmi.QueryOptional("SELECT DeviceId, Wear FROM MSFT_StorageReliabilityCounter", Wmi.StorageScope)
            .ToDictionary(r => r.Str("DeviceId") ?? "", r => r.ULong("Wear"));
        var sizes = new List<string>();
        foreach (var disk in Wmi.QueryOptional("SELECT DeviceId, FriendlyName, MediaType, BusType, Size, HealthStatus FROM MSFT_PhysicalDisk", Wmi.StorageScope))
        {
            var bus = disk.ULong("BusType");
            if (bus is 7 or 12 or 13 or 15) continue; // USB, carte SD, virtuel : pas vendus avec le PC
            var type = bus == 17 ? "SSD NVMe" : disk.ULong("MediaType") == 3 ? "HDD" : bus == 11 ? "SSD SATA" : "SSD";
            var size = Size(disk.ULong("Size") ?? 0);
            var health = disk.ULong("HealthStatus") switch { 0 => "bon état", 1 => "à surveiller", 2 => "défaillant", _ => null };
            var wear = reliability.TryGetValue(disk.Str("DeviceId") ?? "", out var w) && w is > 0 and <= 100 ? $"usure {w} %" : null;
            var state = string.Join(", ", new[] { health, wear }.Where(x => x is not null));
            Disks.Add($"{type} {size} ({disk.Str("FriendlyName")?.Trim()})" + (state.Length > 0 ? $", {state}" : ""));
            var shortHealth = disk.ULong("HealthStatus") switch { 0 => "bon", 1 => "à surveiller", 2 => "défaillant", _ => null };
            var name = DiskName(disk.Str("FriendlyName"));
            LabelDisks.Add($"{type} {size}" + (name.Length > 0 ? $" ({name})" : "") + (shortHealth is null ? "" : " - " + shortHealth));
            sizes.Add($"{(type == "HDD" ? "HDD" : "SSD")} {size}");
        }
        StorageShort = string.Join(" + ", sizes);
    }

    private void ReadScreen()
    {
        if (!IsLaptop && !Kind.Contains("tout-en-un")) return;
        var display = Wmi.QueryOptional("SELECT MaxHorizontalImageSize, MaxVerticalImageSize FROM WmiMonitorBasicDisplayParams", Wmi.WmiScope).FirstOrDefault();
        var w = display?.ULong("MaxHorizontalImageSize") ?? 0;
        var h = display?.ULong("MaxVerticalImageSize") ?? 0;
        var inches = w > 0 && h > 0 ? Math.Sqrt(w * w + h * h) / 2.54 : 0;
        var video = Wmi.Query("SELECT CurrentHorizontalResolution, CurrentVerticalResolution FROM Win32_VideoController")
            .Select(v => (W: v.ULong("CurrentHorizontalResolution") ?? 0, H: v.ULong("CurrentVerticalResolution") ?? 0))
            .OrderByDescending(r => r.W).FirstOrDefault();
        var parts = new List<string>();
        if (inches > 9) parts.Add($"{Math.Round(inches * 2) / 2:0.#} pouces");
        if (video.W > 0) parts.Add($"{video.W} × {video.H}" + (video.W == 1920 && video.H == 1080 ? " (Full HD)" : ""));
        Screen = string.Join(", ", parts);
    }

    private void ReadBattery()
    {
        if (!IsLaptop) return;
        var parts = new List<string>();
        if (BatteryCollector.WearPercent() is { } wear)
        {
            var health = Math.Min(100, Math.Max(0, Math.Round(100 - wear)));
            parts.Add($"{health} % de sa capacité d'origine" + (health >= 80 ? " (bon état)" : health >= 60 ? " (usure normale)" : " (à remplacer)"));
        }
        if (BatteryCollector.Cycles() is { } cycles) parts.Add($"{cycles} cycles de charge");
        Battery = string.Join(", ", parts);
    }

    private void ReadConnectivity()
    {
        var adapters = Wmi.Query("SELECT Name FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE").Select(a => a.Str("Name") ?? "").ToList();
        var wifi = adapters.FirstOrDefault(n => n.Contains("Wi-Fi") || n.Contains("Wireless") || n.Contains("802.11") || n.Contains("WLAN") || n.Contains("WiFi"));
        if (wifi is not null)
        {
            var standard = Regex.IsMatch(wifi, @"\bBE\d|Wi-?Fi 7") ? "Wi-Fi 7"
                : wifi.Contains("6E") ? "Wi-Fi 6E"
                : Regex.IsMatch(wifi, @"\bAX\d|Wi-?Fi 6|802\.11ax", RegexOptions.IgnoreCase) ? "Wi-Fi 6"
                : Regex.IsMatch(wifi, @"-AC\b|\bAC\s?\d|802\.11ac", RegexOptions.IgnoreCase) ? "Wi-Fi 5"
                : "Wi-Fi";
            Connectivity.Add($"{standard} ({wifi.Replace("(R)", "").Replace("(TM)", "").Trim()})");
        }
        if (Wmi.QueryOptional("SELECT Name FROM Win32_PnPEntity WHERE PNPClass = 'Bluetooth'").Count > 0) Connectivity.Add("Bluetooth");
        var ethernet = adapters.FirstOrDefault(n => n != wifi && !Regex.IsMatch(n, "Bluetooth|Virtual|VPN|TAP|Hyper-V|WAN Miniport|Wi-?Fi|Wireless", RegexOptions.IgnoreCase));
        if (ethernet is not null) Connectivity.Add("Ethernet" + (ethernet.Contains("2.5") ? " 2,5 Gb/s" : ""));
    }

    private void ReadWindows()
    {
        var caption = Wmi.Query("SELECT Caption FROM Win32_OperatingSystem").FirstOrDefault()?.Str("Caption")?.Replace("Microsoft ", "").Trim() ?? "";
        Windows = caption + (WindowsState.IsActivated() == true ? " activé" : "");
    }

    // ---------- Texte ----------

    /// <summary>Titre court pour l'annonce, par exemple « PC fixe i9-9900K · RTX 2060 · 16 Go · SSD 750 Go ».</summary>
    public string Title()
    {
        var model = IsCustomBuild || Model.Length == 0 ? Kind : $"{Kind} {Model}";
        var cpu = Cpu.Replace("Intel Core ", "").Replace("AMD ", "").Replace("Processor", "").Trim();
        var gpu = GpuShort.Replace("NVIDIA GeForce ", "").Replace("AMD Radeon ", "Radeon ").Trim();
        var ram = string.Join(" ", RamShort.Split(' ').Take(2)); // « 16 Go », sans le type
        var parts = new[] { model, cpu, gpu, ram, StorageShort };
        return string.Join(" · ", parts.Where(p => p.Length > 0));
    }

    /// <summary>Les lignes de la configuration, dans l'ordre de l'annonce ; les valeurs vides sont écartées.</summary>
    public List<(string Label, string Value)> Lines(ListingExtras extras)
    {
        var lines = new List<(string, string)>();
        void Line(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) lines.Add((label, value!.Trim()));
        }
        if (!IsCustomBuild) Line("Modèle", Model);
        Line("Processeur", Cpu + (CpuDetail.Length > 0 ? $" ({CpuDetail})" : ""));
        if (IsCustomBuild || !IsLaptop) Line("Carte mère", Board);
        Line("Mémoire", Ram + (Ramsticks.Count > 0 ? $", {string.Join(" + ", Ramsticks)}" : ""));
        Line(Gpus.Count > 1 ? "Cartes graphiques" : "Carte graphique", string.Join(" + ", Gpus));
        foreach (var disk in Disks) Line("Stockage", disk);
        Line("Écran", Screen);
        Line("Batterie", Battery);
        Line("Boîtier", extras.Case);
        Line("Alimentation", extras.PowerSupply);
        Line("Refroidissement", extras.Cooler);
        Line("Connectivité", string.Join(", ", Connectivity));
        Line("Système", Windows);
#if !PCMAINTENANCE
        Line("Performances testées", Benchmark.Last?.Summary);
#endif
        return lines;
    }

    /// <summary>Titre de l'étiquette sur deux lignes : « PC fixe i7-10700K » puis « RTX 5060 Ti 8 Go · 32 Go ».</summary>
    public (string Line1, string Line2) LabelTitle()
    {
        var model = IsCustomBuild || Model.Length == 0 ? Kind : $"{Kind} {Model}";
        var cpu = Cpu.Replace("Intel Core ", "").Replace("AMD ", "").Replace("Processor", "").Trim();
        var gpu = GpuShort.Replace("NVIDIA GeForce ", "").Replace("AMD Radeon ", "Radeon ").Trim();
        var ram = string.Join(" ", RamShort.Split(' ').Take(2));
        return (string.Join(" ", new[] { model, cpu }.Where(p => p.Length > 0)),
                string.Join(" · ", new[] { gpu, ram }.Where(p => p.Length > 0)));
    }

    /// <summary>
    /// Lignes de l'étiquette 105 × 149 mm, une ligne par valeur : processeur sans la fréquence, carte mère avec la marque courte,
    /// mémoire sans la fréquence, disques avec leur nom commercial et leur état.
    /// </summary>
    public List<(string Label, string Value)> LabelRows()
    {
        var rows = new List<(string, string)>();
        void Row(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add((label, value!.Trim()));
        }
        if (!IsCustomBuild) Row("Modèle", Model);
        Row("Processeur", Cpu + (CpuCores > 0 && CpuThreads > 0 ? $" ({CpuCores} c. / {CpuThreads} th.)" : ""));
        if (IsCustomBuild || !IsLaptop) Row("Carte mère", ShortBrand(Board));
        Row("Mémoire", RamLabel);
        Row("Graphique", string.Join(" + ", Gpus));
        foreach (var disk in LabelDisks) Row("Stockage", disk);
        Row("Écran", Screen);
        Row("Batterie", Battery);
        Row("Réseau", string.Join(", ", Connectivity.Select(c => Regex.Replace(c, @" \(.*\)$", ""))));
        Row("Système", Windows);
        return rows;
    }

    /// <summary>Raison sociale du fabricant remplacée par la marque : « ASUSTeK COMPUTER INC. ROG STRIX » → « ASUS ROG STRIX ».</summary>
    public static string ShortBrand(string? text)
    {
        var s = (text ?? "").Trim();
        var brands = new (string Pattern, string Brand)[]
        {
            (@"^ASUSTeK COMPUTER INC\.?", "ASUS"), (@"^ASUSTeK Computer Inc\.?", "ASUS"),
            (@"^Micro-Star International Co\.?,? ?Ltd\.?", "MSI"), (@"^Gigabyte Technology Co\.?,? ?Ltd\.?", "Gigabyte"),
            (@"^ASRock\b", "ASRock"), (@"^Hewlett-Packard\b", "HP"), (@"^Dell Inc\.?", "Dell"), (@"^LENOVO\b", "Lenovo"),
            (@"^Acer Inc\.?", "Acer"), (@"^Intel Corporation\b", "Intel"),
        };
        foreach (var (pattern, brand) in brands)
        {
            var m = Regex.Match(s, pattern, RegexOptions.IgnoreCase);
            if (m.Success) return Regex.Replace(brand + s.Substring(m.Length), @"\s+", " ").Trim();
        }
        return s;
    }

    /// <summary>Nom commercial d'un disque à partir de sa référence : « CT1000MX500SSD1 » → « Crucial MX500 ».</summary>
    public static string DiskName(string? friendlyName)
    {
        var n = Regex.Replace((friendlyName ?? "").Trim(), @"\s+", " ");
        if (n.Length == 0) return "";
        Match m;
        if ((m = Regex.Match(n, @"^CT\d+(MX500|BX500|MX300|BX300|P1|P2|P3|P5|T500|T700)", RegexOptions.IgnoreCase)).Success) return "Crucial " + m.Groups[1].Value.ToUpperInvariant();
        if ((m = Regex.Match(n, @"^Samsung (?:SSD )?(\d{3,4} (?:EVO Plus|EVO|PRO|QVO)|PM\d+\w*)", RegexOptions.IgnoreCase)).Success) return "Samsung " + m.Groups[1].Value;
        if (n.ToUpperInvariant().StartsWith("KINGSTON SA400")) return "Kingston A400";
        if (n.StartsWith("KINGSTON", StringComparison.OrdinalIgnoreCase)) return "Kingston";
        if (n.StartsWith("SanDisk", StringComparison.OrdinalIgnoreCase)) return "SanDisk";
        if (Regex.IsMatch(n, @"^WDC ?WDS", RegexOptions.IgnoreCase)) return "WD";
        if (Regex.IsMatch(n, @"^WDC ?WD\d", RegexOptions.IgnoreCase)) return "Western Digital";
        if (Regex.IsMatch(n, @"^ST\d+", RegexOptions.IgnoreCase)) return "Seagate";
        if (Regex.IsMatch(n, @"^(TOSHIBA|KBG|KXG|THNSN)", RegexOptions.IgnoreCase)) return "Toshiba / Kioxia";
        if (Regex.IsMatch(n, @"^(HFS|HFM|SK ?hynix)", RegexOptions.IgnoreCase)) return "SK hynix";
        // Taille souvent recopiée dans le nom (« 1TB ») : inutile, elle est déjà affichée.
        var cleaned = Regex.Replace(n, @"\b\d+(\.\d+)? ?(GB|TB|G|T)\b", "", RegexOptions.IgnoreCase).Replace(" SSD", "").Trim();
        return cleaned.Length > 28 ? cleaned.Substring(0, 28).Trim() : cleaned;
    }

    public string Description(ListingExtras extras, string? title = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title ?? Title());
        sb.AppendLine();
        if (extras.Condition.Trim().Length > 0) { sb.AppendLine("État : " + extras.Condition.Trim()); sb.AppendLine(); }
        sb.AppendLine("Configuration :");
        foreach (var (label, value) in Lines(extras)) sb.AppendLine($"- {label} : {value}");
        if (extras.Notes.Trim().Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine(extras.Notes.Trim());
        }
        sb.AppendLine();
        sb.AppendLine("Configuration relevée par PC Inspector, PC contrôlé et préparé par JVTECH Solutions.");
        return sb.ToString();
    }

    /// <summary>Fiche technique A4 à joindre à l'annonce ou à remettre à l'acheteur, avec le logo et les coordonnées.</summary>
    public string Html(ListingExtras extras, string title, ReportInfo info)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var html = new StringBuilder();
        html.AppendLine("<!DOCTYPE html><html lang=\"fr\"><head><meta charset=\"utf-8\"><title>Fiche technique</title><style>");
        html.AppendLine(@"@page{size:A4;margin:14mm}
body{font-family:'Segoe UI',Arial,sans-serif;color:#0f172a;margin:0;font-size:13px}
header{display:flex;align-items:center;justify-content:space-between;border-bottom:3px solid #2563eb;padding-bottom:10px;margin-bottom:16px}
header img{max-height:60px;max-width:200px}
.company{text-align:right;color:#475569;font-size:12px}
.company b{color:#0f172a;font-size:15px}
h1{font-size:22px;margin:0 0 6px}
.condition{display:inline-block;background:#dcfce7;color:#166534;border-radius:12px;padding:3px 12px;font-weight:600;margin-bottom:14px}
table{width:100%;border-collapse:collapse;margin-top:6px}
td{padding:8px 10px;border-bottom:1px solid #e2e8f0;vertical-align:top}
td.l{width:28%;color:#475569;font-weight:600}
tr:nth-child(even) td{background:#f8fafc}
.notes{margin-top:16px;padding:10px 14px;background:#eff6ff;border-left:4px solid #2563eb;white-space:pre-wrap}
footer{margin-top:22px;color:#64748b;font-size:11px;border-top:1px solid #e2e8f0;padding-top:8px}");
        html.AppendLine("</style></head><body>");
        var logo = ReportWriter.LogoDataUri(info.LogoPath);
        html.AppendLine("<header><div>" + (logo is null ? $"<b style=\"font-size:20px\">{E(info.Company)}</b>" : $"<img src=\"{logo}\" alt=\"\">") + "</div>");
        html.AppendLine($"<div class=\"company\"><b>{E(info.Company)}</b><br>{E(info.Contact).Replace("\n", "<br>")}</div></header>");
        html.AppendLine($"<h1>{E(title)}</h1>");
        if (extras.Condition.Trim().Length > 0) html.AppendLine($"<div class=\"condition\">{E(extras.Condition.Trim())}</div>");
        html.AppendLine("<table>");
        foreach (var (label, value) in Lines(extras)) html.AppendLine($"<tr><td class=\"l\">{E(label)}</td><td>{E(value)}</td></tr>");
        html.AppendLine("</table>");
        if (extras.Notes.Trim().Length > 0) html.AppendLine($"<div class=\"notes\">{E(extras.Notes.Trim())}</div>");
        html.AppendLine($"<footer>Configuration relevée par PC Inspector le {DateTime.Now:dd/MM/yyyy}. PC contrôlé et préparé par {E(info.Company.Length > 0 ? info.Company : "JVTECH Solutions")}.</footer>");
        html.AppendLine("</body></html>");
        return html.ToString();
    }

    private static string? Clean(string? value)
    {
        var text = MachineIdentity.Clean(value);
        return text is null || text.Trim('0').Length == 0 || text.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? null : text;
    }

    private static string Size(ulong bytes)
    {
        var gb = bytes / 1e9;
        return gb >= 1000 ? $"{gb / 1000:0.#} To" : $"{Math.Round(gb)} Go";
    }

    private static string? MemoryType(ulong? smbiosType) => smbiosType switch
    {
        24 => "DDR3", 26 => "DDR4", 29 => "LPDDR3", 30 => "LPDDR4", 34 => "DDR5", 35 => "LPDDR5", _ => null,
    };
}
