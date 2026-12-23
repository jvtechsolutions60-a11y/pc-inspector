using System.Runtime.InteropServices;

namespace PcMaintenance.Maintenance;

/// <summary>Charge de la batterie d'un portable (rien sur un PC fixe).</summary>
internal static class Battery
{
    internal sealed record State(int? Percent, bool OnMains);

    /// <summary>null : pas de batterie (PC fixe) ou état illisible.</summary>
    public static State? Read() =>
        GetSystemPowerStatus(out var s) ? From(s.ACLineStatus, s.BatteryFlag, s.BatteryLifePercent) : null;

    /// <summary>BatteryFlag 128 = pas de batterie, 255 = inconnu ; pourcentage 255 = inconnu ; ACLineStatus 1 = secteur.</summary>
    internal static State? From(byte acLine, byte flag, byte percent) =>
        flag == 128 || flag == 255 ? null : new State(percent <= 100 ? percent : null, acLine == 1);

    /// <summary>Texte du cadre, avis et couleur selon l'usure (seuils de PC Inspector : 40 % et 60 %).</summary>
    internal static (string Text, string Verdict, string? Brush) Judge(double? wear)
    {
        if (wear is not { } w) return ("?", "usure non lue", null);
        var shown = $"{System.Math.Max(0, w):0} % d'usure";
        return w >= 60 ? (shown, "À remplacer", "DangerBrush")
            : w >= 40 ? (shown, "À remplacer bientôt", "WarningBrush")
            : (shown, "Bonne", "OkBrush");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
