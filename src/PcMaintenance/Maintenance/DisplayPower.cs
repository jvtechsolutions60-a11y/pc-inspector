using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace PcMaintenance.Maintenance;

/// <summary>
/// Onglet « Affichage et veille » : réglages de confort pour le compte Windows ouvert (celui du client).
/// Résolution la plus haute, mise à l'échelle à 100 %, petites icônes sur le Bureau, pas de mise en veille sur secteur.
/// Sur batterie, rien n'est changé.
/// </summary>
internal static class DisplayPower
{
    /// <summary>Taille des « Petites icônes » du Bureau (Moyennes = 48, Grandes = 96).</summary>
    public const int SmallIconSize = 32;

    private const string DesktopBagKey = @"Software\Microsoft\Windows\Shell\Bags\1\Desktop";

    /// <summary>
    /// Réglages powercfg : seulement « sur secteur » (ac). Un PC fixe est toujours sur secteur ; un portable sur
    /// batterie (dc) garde son réglage pour ne pas se vider. L'extinction de l'écran n'est pas touchée.
    /// </summary>
    public static readonly string[] NoSleepSettings = { "standby-timeout-ac 0", "hibernate-timeout-ac 0" };

    /// <summary>Mises à l'échelle proposées par Windows, dans l'ordre (la plus petite, 100 %, d'abord).</summary>
    private static readonly int[] Scales = { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };

    // ---------- Petites icônes ----------

    /// <summary>
    /// Petites icônes sur le Bureau : valeur IconSize du Bureau, puis redémarrage de l'Explorateur pour qu'il la relise
    /// (arrêté sans enregistrer, il ne réécrit pas l'ancienne taille). Les fenêtres de dossiers ouvertes se ferment.
    /// </summary>
    public static string SmallDesktopIcons()
    {
        using var key = Registry.CurrentUser.CreateSubKey(DesktopBagKey);
        if (key is null) return "Non fait : réglage du Bureau introuvable.";
        if (key.GetValue("IconSize") is int size && size == SmallIconSize) return "Déjà en petites icônes.";
        key.SetValue("IconSize", SmallIconSize, RegistryValueKind.DWord);
        return RestartExplorer()
            ? "Petites icônes sur le Bureau."
            : "Petites icônes enregistrées : visibles à la prochaine ouverture de session.";
    }

    /// <summary>Arrête l'Explorateur de la session ; Windows le relance tout seul, sinon on le relance.</summary>
    private static bool RestartExplorer()
    {
        var session = Process.GetCurrentProcess().SessionId;
        var explorers = Process.GetProcessesByName("explorer").Where(p => p.SessionId == session).ToList();
        if (explorers.Count == 0) return false;
        foreach (var p in explorers)
        {
            try { p.Kill(); p.WaitForExit(5000); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }
        for (var i = 0; i < 16; i++)
        {
            Thread.Sleep(500);
            if (Process.GetProcessesByName("explorer").Any(p => p.SessionId == session)) return true;
        }
        try
        {
            Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false });
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // ---------- Mise en veille ----------

    /// <summary>Plan d'alimentation actif : jamais de mise en veille ni de veille prolongée sur secteur.</summary>
    public static string NoSleepOnMains()
    {
        var failed = new List<string>();
        foreach (var setting in NoSleepSettings)
        {
            var result = PcInspector.ProcessRunner.Run("powercfg.exe", "/change " + setting, null, TimeSpan.FromSeconds(30));
            if (result.ExitCode != 0) failed.Add(setting);
        }
        return failed.Count == 0
            ? "Mise en veille désactivée sur secteur (PC fixe, ou portable branché). Sur batterie, rien n'est changé."
            : "Non fait en partie (" + string.Join(", ", failed) + ") : à régler dans Paramètres > Alimentation.";
    }

    // ---------- Mise à l'échelle ----------

    /// <summary>Pourcentage d'un réglage relatif de Windows (0 = recommandé) ; null si hors liste.</summary>
    public static int? PercentOf(int minRelative, int relative)
    {
        var i = relative - minRelative;
        return i >= 0 && i < Scales.Length ? Scales[i] : null;
    }

    /// <summary>
    /// Mise à l'échelle à 100 % sur chaque écran, tout de suite (comme dans Paramètres > Affichage). Windows compte
    /// la mise à l'échelle par rapport à la valeur recommandée : la plus petite proposée est toujours 100 %.
    /// </summary>
    public static List<string> ScaleTo100()
    {
        var lines = new List<string>();
        var sources = ActiveSources();
        if (sources is null) return new List<string> { "Mise à l'échelle non lue : à régler dans Paramètres > Affichage." };
        var n = 0;
        foreach (var (adapterLow, adapterHigh, id) in sources)
        {
            n++;
            var get = new DpiGet { Header = MakeHeader(-3, Marshal.SizeOf<DpiGet>(), adapterLow, adapterHigh, id) };
            if (DisplayConfigGetDeviceInfo(ref get) != 0) { lines.Add($"Écran {n} : mise à l'échelle non lue, à régler à la main."); continue; }
            if (get.Current == get.Min) { lines.Add($"Écran {n} : déjà à 100 %."); continue; }
            var before = PercentOf(get.Min, get.Current);
            var set = new DpiSet { Header = MakeHeader(-4, Marshal.SizeOf<DpiSet>(), adapterLow, adapterHigh, id), Relative = get.Min };
            lines.Add(DisplayConfigSetDeviceInfo(ref set) == 0
                ? $"Écran {n} : mise à l'échelle {(before is null ? "" : before + " % → ")}100 %."
                : $"Écran {n} : mise à l'échelle non changée, à régler à la main.");
        }
        if (lines.Count == 0) lines.Add("Aucun écran actif trouvé pour la mise à l'échelle.");
        return lines;
    }

    /// <summary>Écrans actifs (carte graphique + numéro de source), sans doublon pour les écrans en mode miroir.</summary>
    private static List<(uint, int, uint)>? ActiveSources()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var paths, out var modes) != 0) return null;
            var pathBuffer = new byte[paths * PathInfoSize];
            var modeBuffer = new byte[modes * ModeInfoSize];
            var code = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref paths, pathBuffer, ref modes, modeBuffer, IntPtr.Zero);
            if (code == ERROR_INSUFFICIENT_BUFFER) continue;
            if (code != 0) return null;
            var list = new List<(uint, int, uint)>();
            for (var i = 0; i < paths; i++)
            {
                // DISPLAYCONFIG_PATH_INFO commence par sourceInfo : LUID de la carte (8 octets) puis numéro de source.
                var o = i * PathInfoSize;
                var source = (BitConverter.ToUInt32(pathBuffer, o), BitConverter.ToInt32(pathBuffer, o + 4), BitConverter.ToUInt32(pathBuffer, o + 8));
                if (!list.Contains(source)) list.Add(source);
            }
            return list;
        }
        return null;
    }

    private static Header MakeHeader(int type, int size, uint adapterLow, int adapterHigh, uint id) =>
        new() { Type = type, Size = size, AdapterLow = adapterLow, AdapterHigh = adapterHigh, Id = id };

    // ---------- Windows ----------

    private const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;
    private const int PathInfoSize = 72;  // sizeof(DISPLAYCONFIG_PATH_INFO)
    private const int ModeInfoSize = 64;  // sizeof(DISPLAYCONFIG_MODE_INFO)

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public int Type, Size;
        public uint AdapterLow;
        public int AdapterHigh;
        public uint Id;
    }

    /// <summary>Type -3 (non documenté, utilisé par Paramètres) : mise à l'échelle mini, actuelle et maxi, relatives.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DpiGet
    {
        public Header Header;
        public int Min, Current, Max;
    }

    /// <summary>Type -4 : nouvelle mise à l'échelle, relative à la valeur recommandée.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DpiSet
    {
        public Header Header;
        public int Relative;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, byte[] pathArray, ref uint numModeInfoArrayElements, byte[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DpiGet requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(ref DpiSet setPacket);
}
