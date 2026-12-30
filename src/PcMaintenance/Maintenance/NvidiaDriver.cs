using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Xml.Linq;
using PcInspector;
using PcInspector.Collectors;
using PcInspector.Report;

namespace PcMaintenance.Maintenance;

/// <summary>
/// Dernier pilote NVIDIA « Game Ready » (WHQL, DCH) : cherché sur le service de téléchargement de nvidia.com, comparé
/// au pilote installé, puis téléchargé, vérifié (signature NVIDIA) et installé en silencieux, sans redémarrer.
/// Les cartes AMD et Intel ne sont pas traitées : pas de service officiel fiable pour un programme.
/// </summary>
internal static class NvidiaDriver
{
    public sealed record Gpu(string Name, string? InstalledVersion);
    public sealed record Offer(string Version, string DownloadUrl);
    public sealed record Result(string Summary, bool Installed);

    private const string LookupUrl = "https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=3";
    private const string DriverUrl = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php"
        + "?func=DriverManualLookup&psid={0}&pfid={1}&osID={2}&languageCode=1033&beta=0&isWHQL=1&dltype=-1&dch=1&upCRD=0&qnf=0&sort1=0&numberOfResults=1";
    // Identifiants de système chez NVIDIA : Windows 11 puis Windows 10 64 bits (même pilote pour les deux).
    private static readonly int[] OsIds = { 135, 57 };

    /// <summary>Carte NVIDIA du PC (la première), ou null.</summary>
    public static Gpu? Read()
    {
        try
        {
            foreach (var card in Wmi.Query("SELECT Name, DriverVersion FROM Win32_VideoController"))
            {
                var name = card.Str("Name") ?? "";
                if (name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("GeForce", StringComparison.OrdinalIgnoreCase) < 0) continue;
                return new Gpu(name.Trim(), GpuDriver.NvidiaVersion(card.Str("DriverVersion")));
            }
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>État affiché avant la maintenance : version installée et dernière version, sans rien installer.</summary>
    public sealed record Status(Gpu Gpu, string? LatestDriver, string? AppInstalled, string? AppLatest)
    {
        public bool DriverOutdated => LatestDriver is not null && IsNewer(LatestDriver, Gpu.InstalledVersion);
        public bool AppOutdated => AppInstalled is not null && AppLatest is not null && IsNewerApp(AppLatest, AppInstalled);
    }

    /// <summary>Lit la carte, puis demande à nvidia.com les dernières versions (quelques Ko). Null sans carte NVIDIA.</summary>
    public static async Task<Status?> CheckAsync()
    {
        var gpu = await Task.Run(Read);
        if (gpu is null) return null;
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        string? driver = null, app = null;
        try { driver = (await FindLatestAsync(gpu.Name, new Progress<string>()))?.Version; }
        catch (Exception ex) when (ex is WebException or IOException) { }
        try { app = (await FindLatestAppAsync())?.Version; }
        catch (Exception ex) when (ex is WebException or IOException) { }
        return new Status(gpu, driver, await Task.Run(InstalledAppVersion), app);
    }

    public static async Task<Result> RunAsync(IProgress<string> log)
    {
        var driver = await RunDriverAsync(log);
        var app = await RunAppAsync(log);
        return new Result(driver.Summary + " " + app.Summary, driver.Installed || app.Installed);
    }

    private static async Task<Result> RunDriverAsync(IProgress<string> log)
    {
        var gpu = Read();
        if (gpu is null) return new Result("Pas de carte graphique NVIDIA : rien à faire.", false);
        log.Report($"Carte : {gpu.Name}, pilote installé {gpu.InstalledVersion ?? "inconnu"}");

        Offer? offer;
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            offer = await FindLatestAsync(gpu.Name, log);
        }
        catch (Exception ex) when (ex is WebException or IOException)
        {
            return new Result("Site NVIDIA injoignable : " + ex.Message + ". Mettre à jour avec l'application NVIDIA.", false);
        }
        if (offer is null) return new Result($"Carte « {gpu.Name} » introuvable chez NVIDIA : mettre à jour avec l'application NVIDIA.", false);
        log.Report($"Dernier pilote NVIDIA : {offer.Version}");

        if (!IsNewer(offer.Version, gpu.InstalledVersion))
            return new Result($"Pilote NVIDIA {gpu.InstalledVersion} déjà à jour.", false);

        var exe = Path.Combine(AppPaths.EnsureFolder(AppPaths.WorkFolder), $"nvidia-{offer.Version}.exe");
        try
        {
            // Pris sur le NAS de l'atelier s'il y est déjà (environ 700 Mo de moins à télécharger), sinon téléchargé.
            var (version, url) = (offer.Version, offer.DownloadUrl);
            await NasReserve.GetAsync(exe, part =>
            {
                log.Report($"Téléchargement du pilote {version} (environ 700 Mo)…");
                return DownloadAsync(url, part, log);
            }, SignedByNvidia, log);
        }
        catch (InvalidDataException)
        {
            return new Result("Le fichier reçu n'est pas signé par NVIDIA : pilote non installé.", false);
        }
        catch (Exception ex) when (ex is WebException or IOException or UnauthorizedAccessException)
        {
            TryDelete(exe + ".part");
            return new Result("Téléchargement du pilote NVIDIA impossible : " + ex.Message, false);
        }

        log.Report("Installation silencieuse du pilote NVIDIA (l'écran peut clignoter, 5 à 15 minutes)…");
        var code = await Task.Run<int?>(() =>
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(exe, "-s -noreboot -noeula") { UseShellExecute = false, CreateNoWindow = true })!;
                if (!process.WaitForExit((int)TimeSpan.FromMinutes(45).TotalMilliseconds)) return null;
                return process.ExitCode;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                log.Report("Lancement impossible : " + ex.Message);
                return -1;
            }
        });
        log.Report($"Installateur NVIDIA terminé, code {(code?.ToString() ?? "aucun (plus de 45 minutes)")}.");

        var after = Read()?.InstalledVersion;
        if (after is not null && !IsNewer(offer.Version, after))
        {
            TryDelete(exe);
            return new Result($"Pilote NVIDIA {gpu.InstalledVersion ?? "?"} → {after} installé (redémarrage conseillé).", true);
        }
        return new Result($"Pilote NVIDIA {offer.Version} : installation non confirmée (code {code?.ToString() ?? "?"}). Vérifier avec l'application NVIDIA.", false);
    }

    // ---------- NVIDIA App ----------

    // Pas dans winget (NVIDIA App refuse de s'installer sans carte NVIDIA, donc les tests de winget échouent) :
    // la dernière version est lue dans le lien de téléchargement de la page officielle.
    private const string AppPage = "https://www.nvidia.com/en-us/software/nvidia-app/";
    private static readonly System.Text.RegularExpressions.Regex AppLink = new(
        @"https://us\.download\.nvidia\.com/nvapp/client/(?<v>\d+(?:\.\d+){1,3})/NVIDIA_app_v\k<v>\.exe",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Version de NVIDIA App installée (programmes installés de Windows), ou null si absente.</summary>
    public static string? InstalledAppVersion()
    {
        const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
        {
            try
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
                using var key = root.OpenSubKey(Uninstall);
                if (key is null) continue;
                foreach (var name in key.GetSubKeyNames())
                {
                    using var app = key.OpenSubKey(name);
                    var display = app?.GetValue("DisplayName") as string;
                    if (display is null || !display.Trim().Equals("NVIDIA app", StringComparison.OrdinalIgnoreCase)) continue;
                    if (app!.GetValue("DisplayVersion") is string version && version.Length > 0) return version.Trim();
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    /// <summary>Dernière NVIDIA App annoncée sur la page officielle (version et adresse du .exe).</summary>
    internal static Offer? ParseAppPage(string html)
    {
        Offer? best = null;
        foreach (System.Text.RegularExpressions.Match m in AppLink.Matches(html ?? ""))
        {
            var offer = new Offer(m.Groups["v"].Value, m.Value);
            if (best is null || IsNewerApp(offer.Version, best.Version)) best = offer;
        }
        return best;
    }

    /// <summary>Comparaison de versions à points (11.0.8.299 &gt; 11.0.7.237).</summary>
    internal static bool IsNewerApp(string offered, string? installed) =>
        Version.TryParse(offered, out var o) && (!Version.TryParse(installed ?? "", out var i) || o > i);

    private static async Task<Offer?> FindLatestAppAsync()
    {
        using var client = new WebClient();
        client.Headers[HttpRequestHeader.UserAgent] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) PC Maintenance";
        client.Encoding = System.Text.Encoding.UTF8;
        return ParseAppPage(await client.DownloadStringTaskAsync(AppPage));
    }

    private static async Task<Result> RunAppAsync(IProgress<string> log)
    {
        var installed = InstalledAppVersion();
        // Absente : installée seulement s'il y a une carte NVIDIA (sinon l'installateur refuse).
        if (installed is null && Read() is null) return new Result("Pas de carte NVIDIA : NVIDIA App non installée.", false);
        Offer? offer;
        try { offer = await FindLatestAppAsync(); }
        catch (Exception ex) when (ex is WebException or IOException)
        {
            return new Result("NVIDIA App : page NVIDIA injoignable (" + ex.Message + ").", false);
        }
        if (offer is null) return new Result($"NVIDIA App {installed ?? "absente"} : dernière version introuvable sur nvidia.com.", false);
        log.Report($"NVIDIA App : {(installed is null ? "absente" : "installée " + installed)}, dernière {offer.Version}");
        if (installed is not null && !IsNewerApp(offer.Version, installed)) return new Result($"NVIDIA App {installed} déjà à jour.", false);

        var exe = Path.Combine(AppPaths.EnsureFolder(AppPaths.WorkFolder), $"nvidia-app-{offer.Version}.exe");
        try
        {
            var (version, url) = (offer.Version, offer.DownloadUrl);
            await NasReserve.GetAsync(exe, part =>
            {
                log.Report($"Téléchargement de NVIDIA App {version}…");
                return DownloadAsync(url, part, log);
            }, SignedByNvidia, log);
        }
        catch (InvalidDataException)
        {
            return new Result("NVIDIA App : fichier reçu non signé par NVIDIA, pas installée.", false);
        }
        catch (Exception ex) when (ex is WebException or IOException or UnauthorizedAccessException)
        {
            TryDelete(exe + ".part");
            return new Result("NVIDIA App : téléchargement impossible (" + ex.Message + ").", false);
        }

        log.Report(installed is null ? "Installation silencieuse de NVIDIA App (absente du PC)…" : "Installation silencieuse de NVIDIA App…");
        var code = await Task.Run<int?>(() =>
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(exe, "-s -noreboot -noeula") { UseShellExecute = false, CreateNoWindow = true })!;
                return process.WaitForExit((int)TimeSpan.FromMinutes(20).TotalMilliseconds) ? process.ExitCode : null;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { log.Report("Lancement impossible : " + ex.Message); return -1; }
        });
        TryDelete(exe);
        var after = InstalledAppVersion();
        return after is not null && !IsNewerApp(offer.Version, after)
            ? new Result(installed is null ? $"NVIDIA App {after} installée." : $"NVIDIA App {installed} → {after}.", true)
            : new Result($"NVIDIA App {offer.Version} : installation non confirmée (code {code?.ToString() ?? "?"}), à faire depuis l'application.", false);
    }

    private static async Task<Offer?> FindLatestAsync(string gpuName, IProgress<string> log)
    {
        using var client = new WebClient();
        client.Headers[HttpRequestHeader.UserAgent] = "PC Maintenance";
        client.Encoding = System.Text.Encoding.UTF8;
        var lookup = FindProduct(await client.DownloadStringTaskAsync(LookupUrl), gpuName);
        if (lookup is null) return null;
        foreach (var os in OsIds)
        {
            client.Headers[HttpRequestHeader.UserAgent] = "PC Maintenance";
            var json = await client.DownloadStringTaskAsync(string.Format(CultureInfo.InvariantCulture, DriverUrl, lookup.Value.SeriesId, lookup.Value.ProductId, os));
            if (ParseOffer(json) is { } offer) return offer;
        }
        return null;
    }

    private static async Task DownloadAsync(string url, string path, IProgress<string> log)
    {
        using var client = new WebClient();
        client.Headers[HttpRequestHeader.UserAgent] = "PC Maintenance";
        var lastStep = -1;
        client.DownloadProgressChanged += (_, e) =>
        {
            var step = e.ProgressPercentage / 20;
            if (step == lastStep) return;
            lastStep = step;
            log.Report($"    {e.ProgressPercentage} %");
        };
        await client.DownloadFileTaskAsync(url, path);
    }

    /// <summary>
    /// Carte cherchée dans la liste des produits NVIDIA (« lookupValueSearch », TypeID=3) : nom exact, sans le mot
    /// « NVIDIA » que Windows ajoute devant. Renvoie l'identifiant de série (ParentID) et de produit (Value).
    /// </summary>
    internal static (int SeriesId, int ProductId)? FindProduct(string xml, string gpuName)
    {
        var wanted = Normalize(gpuName);
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return null; }
        foreach (var item in doc.Descendants().Where(e => e.Name.LocalName == "LookupValue"))
        {
            var name = item.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value;
            var value = item.Elements().FirstOrDefault(e => e.Name.LocalName == "Value")?.Value;
            var parent = item.Attribute("ParentID")?.Value;
            if (name is null || Normalize(name) != wanted) continue;
            if (int.TryParse(value, out var product) && int.TryParse(parent, out var series)) return (series, product);
        }
        return null;
    }

    private static string Normalize(string name)
    {
        var n = string.Join(" ", name.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        if (n.StartsWith("NVIDIA ")) n = n.Substring(7);
        return n;
    }

    /// <summary>Version et adresse du pilote dans la réponse JSON du service NVIDIA (null si rien d'utilisable).</summary>
    internal static Offer? ParseOffer(string json)
    {
        var root = GoogleDrive.Parse(json);
        var info = root?.Descendants("downloadInfo").FirstOrDefault();
        if (info is null) return null;
        var version = info.Element("Version")?.Value?.Trim();
        var url = info.Element("DownloadURL")?.Value?.Trim();
        if (string.IsNullOrEmpty(version) || string.IsNullOrEmpty(url)) return null;
        url = Uri.UnescapeDataString(url!);
        if (!IsNvidiaDownload(url) || ParseVersion(version) is null) return null;
        return new Offer(version!, url);
    }

    /// <summary>Seulement un .exe en HTTPS sur un serveur nvidia.com.</summary>
    internal static bool IsNvidiaDownload(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("nvidia.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".nvidia.com", StringComparison.OrdinalIgnoreCase))
        && uri.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Vrai si la version proposée est plus récente que l'installée (ou si l'installée est inconnue).</summary>
    internal static bool IsNewer(string offered, string? installed)
    {
        var o = ParseVersion(offered);
        if (o is null) return false;
        var i = ParseVersion(installed);
        return i is null || o > i;
    }

    private static decimal? ParseVersion(string? v) =>
        decimal.TryParse(v?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static bool SignedByNvidia(string path) => Authenticode.IsSignedBy(path, "NVIDIA");

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
