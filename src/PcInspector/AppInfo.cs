using System;
using System.IO;
using System.Reflection;

namespace PcInspector;

/// <summary>Nom et version du logiciel lancé (v1.0.N, N = numéro de compilation GitHub Actions), partagés par les logiciels JVTECH.</summary>
public static class AppInfo
{
    internal static Assembly Entry => Assembly.GetEntryAssembly() ?? typeof(AppInfo).Assembly;

    public static string Version
    {
        get
        {
            var v = Entry.GetName().Version;
            return v is null ? "" : $"v{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    /// <summary>Le N de v1.0.N, pour comparer avec la dernière version publiée.</summary>
    public static int Build => Entry.GetName().Version?.Build ?? 0;

    public static string Product => Entry.GetCustomAttribute<AssemblyProductAttribute>()?.Product ?? "PC Inspector";
}

/// <summary>
/// Où les logiciels JVTECH rangent leurs fichiers. En mode clé USB (lancés depuis un lecteur amovible, ou avec un
/// fichier « portable.txt » à côté du .exe), tout reste sur la clé : rien n'est écrit sur le PC du client.
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// Chemin complet d'un outil de Windows (« netsh.exe » → C:\Windows\System32\netsh.exe). Lancés en administrateur,
    /// les logiciels ne doivent pas prendre un programme du même nom posé dans le dossier courant ou dans le PATH.
    /// Un nom avec un dossier, ou un outil absent de System32 (winget…), est rendu tel quel.
    /// </summary>
    public static string SystemTool(string exe)
    {
        if (exe.IndexOfAny(new[] { '\\', '/' }) >= 0) return exe;
        var name = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe : exe + ".exe";
        foreach (var candidate in new[]
                 {
                     Path.Combine(Environment.SystemDirectory, name),
                     Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", name),
                 })
            if (File.Exists(candidate)) return candidate;
        return exe;
    }

    public static string ExeFolder => Path.GetDirectoryName(AppInfo.Entry.Location) ?? Environment.CurrentDirectory;

    public static bool IsPortable { get; } = DetectPortable();

    private static bool DetectPortable()
    {
        try
        {
            if (File.Exists(Path.Combine(ExeFolder, "portable.txt"))) return true;
            var root = Path.GetPathRoot(ExeFolder);
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Removable;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Dossier « JVTECH » sur la clé, ou null hors mode clé USB.</summary>
    private static string? PortableRoot => IsPortable ? Path.Combine(ExeFolder, "JVTECH") : null;

    /// <summary>Réglages mémorisés (société, technicien, logo, prix…).</summary>
    public static string SettingsFolder => PortableRoot is { } usb
        ? Path.Combine(usb, "Paramètres")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PcInspector");

    /// <summary>Téléchargements et fichiers de travail (AdwCleaner, conversion PDF…).</summary>
    public static string WorkFolder => PortableRoot is { } usb ? Path.Combine(usb, "Temp") : Path.Combine(Path.GetTempPath(), "JVTECH");

    /// <summary>Racine du dossier client commun aux trois logiciels.</summary>
    public static string ReportsRoot => PortableRoot is { } usb
        ? Path.Combine(usb, "Rapports")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JVTECH", "Rapports");

    /// <summary>Rapports\Client\2026-10-20 : les rapports des trois logiciels d'une même intervention au même endroit.</summary>
    public static string ClientFolder(string client, DateTime date)
    {
        var name = string.IsNullOrWhiteSpace(client) ? "Sans nom" : client.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
        // Nom limité : avec le nom du fichier, le chemin doit rester sous 260 caractères, sinon Windows, Edge et
        // Acrobat n'ouvrent pas le fichier (« Impossible d'accéder à votre fichier », PC monté, 01/12/2026).
        name = ShortName(name, MaxFolderName);
        var folder = Path.Combine(ReportsRoot, name, date.ToString("yyyy-MM-dd"));
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ReportsRoot; }
        return folder;
    }

    internal const int MaxFolderName = 60;

    /// <summary>
    /// Raccourcit un nom trop long en gardant le début et la fin (numéro de série, date et heure sont à la fin) :
    /// « PC monté · carte mère ASUSTeK… 200771433000747 ».
    /// </summary>
    public static string ShortName(string name, int max)
    {
        name = name.Trim();
        if (name.Length <= max) return name;
        var tail = Math.Min(max / 3, 24);
        return name.Substring(0, max - tail - 1).TrimEnd() + "…" + name.Substring(name.Length - tail).TrimStart();
    }

    public static string EnsureFolder(string folder)
    {
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return folder;
    }
}
