using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using PcInspector.Models;

namespace PcInspector.Collectors;

/// <summary>Ce que les compteurs SMART d'un disque disent de sa santé.</summary>
public sealed class DiskHealthResult
{
    /// <summary>Lignes pour l'onglet Stockage ; les valeurs jugées commencent par ✔, ! ou ✘.</summary>
    public List<(string Label, string Value)> Lines { get; } = new();

    /// <summary>Problèmes pour le bilan, formulés après le nom du disque (« a 12 secteurs réalloués… »).</summary>
    public List<(Severity Severity, string Message)> Problems { get; } = new();

    internal void Line(string label, string value, Severity? status = null) =>
        Lines.Add((label, status is { } s ? $"{Mark(s)} {value}" : value));

    internal void Problem(Severity severity, string message) => Problems.Add((severity, message));

    /// <summary>
    /// Raison pour laquelle l'état de santé n'a pas pu être lu (délai dépassé, pilote incompatible), sinon null.
    /// Ce n'est pas une panne : rien n'est ajouté aux problèmes ni retiré de la note.
    /// </summary>
    public string? Unavailable { get; private set; }

    internal void Unchecked(string label, string reason)
    {
        Unavailable = reason;
        Lines.Add((label, "? Contrôle impossible : " + reason));
    }

    /// <summary>
    /// Résumé lisible par le client, comme Hard Disk Sentinel : condition en %, durée de vie restante estimée et
    /// conclusion. Ajouté à la fin des lignes. La condition (part de vie restante) vient du fabricant du SSD ; les
    /// disques durs n'en ont pas. L'estimation suppose que le disque continue d'être utilisé au même rythme.
    /// </summary>
    internal void Finish(int? condition, ulong? powerOnHours)
    {
        Severity? conditionSeverity = null;
        if (condition is { } c)
        {
            c = Math.Max(0, Math.Min(100, c));
            conditionSeverity = c <= 0 ? Severity.Critical : c <= 20 ? Severity.Warning : Severity.Ok;
            Line("Condition", $"{c} % ({ConditionWord(c)})", conditionSeverity);
            if (RemainingLife(c, powerOnHours) is { } remaining) Line("Durée restante estimée", remaining);
        }
        if (Unavailable is not null) return;

        var worst = Problems.Select(p => p.Severity).Concat(conditionSeverity is { } cs ? new[] { cs } : Array.Empty<Severity>())
            .DefaultIfEmpty(Severity.Ok).Min(); // Critical < Warning < Ok
        Line("Conclusion", worst switch
        {
            Severity.Critical => "Sauvegarder les données tout de suite et remplacer le disque.",
            Severity.Warning => "Sauvegarder les données et surveiller le disque (voir les points en orange).",
            _ => "Disque en bon état. Aucune action n'est nécessaire.",
        }, worst);
    }

    private static string ConditionWord(int c) => c switch
    {
        >= 90 => "excellente",
        >= 70 => "bonne",
        >= 40 => "correcte",
        > 20 => "faible",
        _ => "à remplacer",
    };

    /// <summary>
    /// Durée restante au rythme actuel : temps de fonctionnement × vie restante ÷ vie consommée. Null si l'usure est
    /// trop faible pour une estimation sérieuse (moins de 1 %) ou si le temps de fonctionnement est inconnu.
    /// </summary>
    internal static string? RemainingLife(int condition, ulong? powerOnHours)
    {
        var used = 100 - condition;
        if (powerOnHours is not { } hours || hours < 24) return null;
        if (used <= 0) return "usure encore trop faible pour une estimation (plus de 10 ans au rythme actuel)";
        if (condition <= 0) return "durée de vie prévue dépassée";
        var remaining = hours * (double)condition / used;
        var years = remaining / (24 * 365.0);
        var text = years >= 10 ? "plus de 10 ans" : years >= 1 ? $"environ {Math.Round(years, years < 3 ? 1 : 0):0.#} ans" : $"environ {Math.Max(1, Math.Round(remaining / 24 / 30))} mois";
        return text + " de fonctionnement au rythme actuel";
    }

    private static string Mark(Severity s) => s switch
    {
        Severity.Critical => "✘",
        Severity.Warning => "!",
        _ => "✔",
    };
}

/// <summary>
/// Lit les compteurs SMART qui annoncent une panne, à la manière de Scrutiny :
/// chaque compteur est jugé avec des seuils tirés des statistiques de pannes de Backblaze,
/// plutôt qu'avec le seul état « sain » donné par le fabricant. Lecture seule, rien n'est écrit sur le disque.
/// </summary>
internal static class DiskHealth
{
    private static readonly object CacheLock = new();
    private static (DateTime When, Dictionary<string, DiskHealthResult> Results)? _cache;

    /// <summary>
    /// Résultats indexés par numéro de disque (Win32_DiskDrive.Index = MSFT_PhysicalDisk.DeviceId).
    /// Gardés une minute : le bilan et l'onglet Stockage ne réinterrogent pas deux fois un disque lent.
    /// </summary>
    public static Dictionary<string, DiskHealthResult> ReadAll()
    {
        lock (CacheLock)
        {
            if (_cache is { } cached && DateTime.Now - cached.When < TimeSpan.FromMinutes(1)) return cached.Results;
            var results = ReadAllNow();
            _cache = (DateTime.Now, results);
            return results;
        }
    }

    private static Dictionary<string, DiskHealthResult> ReadAllNow()
    {
        var results = new Dictionary<string, DiskHealthResult>();
        try { ReadAta(results); }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException) { }

        foreach (var disk in Wmi.QueryOptional("SELECT DeviceId, BusType FROM MSFT_PhysicalDisk", Wmi.StorageScope))
        {
            if (disk.ULong("BusType") != 17 || disk.Str("DeviceId") is not { } id || results.ContainsKey(id)) continue;
            results[id] = ReadNvme(id);
        }
        return results;
    }

    /// <summary>
    /// Un délai dépassé ou un journal illisible n'est pas une panne prouvée : contrôleur RAID ou Intel RST, pilote du
    /// constructeur, boîtier USB, ou disque occupé. Le résultat dit « contrôle impossible », sans pénalité dans la note.
    /// Seuls les indicateurs lus dans le journal du SSD (alerte critique, réserve, erreurs média…) comptent comme problèmes.
    /// </summary>
    internal static DiskHealthResult ReadNvme(string id)
    {
        try
        {
            if (ReadNvmeLog(id) is { } log) return JudgeNvme(log);
            var unread = new DiskHealthResult();
            unread.Unchecked("Journal de santé NVMe", "Windows ne transmet pas le journal de ce SSD (pilote du constructeur, contrôleur RAID ou boîtier USB). Vérifier avec l'outil du fabricant.");
            return unread;
        }
        catch (TimeoutException)
        {
            var slow = new DiskHealthResult();
            slow.Unchecked("Journal de santé NVMe", $"pas de réponse en {NvmeTimeoutMs / 1000} secondes. Ce n'est pas à lui seul un signe de panne : relancer l'analyse, puis vérifier avec l'outil du fabricant si cela se répète.");
            return slow;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            var denied = new DiskHealthResult();
            denied.Unchecked("Journal de santé NVMe", "accès refusé (lancer PC Inspector en administrateur).");
            return denied;
        }
    }

    // ---------- Disques SATA / ATA : attributs SMART via WMI ----------

    private const byte Reallocated = 5, SpinRetry = 10, PowerOnHours = 9, ReportedUncorrectable = 187,
                        Temperature = 194, Pending = 197, Uncorrectable = 198, CrcErrors = 199;

    internal sealed record SmartAttribute(byte Id, byte Current, ulong Raw);

    private static void ReadAta(Dictionary<string, DiskHealthResult> results)
    {
        var data = Wmi.QueryOptional("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData", Wmi.WmiScope);
        if (data.Count == 0) return;

        var predict = Wmi.QueryOptional("SELECT InstanceName, PredictFailure FROM MSStorageDriver_FailurePredictStatus", Wmi.WmiScope)
            .Where(p => p.Str("InstanceName") is not null)
            .GroupBy(p => p.Str("InstanceName")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Bool("PredictFailure"), StringComparer.OrdinalIgnoreCase);
        var thresholds = Wmi.QueryOptional("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictThresholds", Wmi.WmiScope)
            .Where(p => p.Str("InstanceName") is not null)
            .GroupBy(p => p.Str("InstanceName")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => ParseThresholds(g.First()["VendorSpecific"] as byte[]), StringComparer.OrdinalIgnoreCase);

        // L'InstanceName WMI vaut le PNPDeviceID du disque suivi de "_0".
        var drives = Wmi.QueryOptional("SELECT Index, PNPDeviceID, Model FROM Win32_DiskDrive")
            .Where(d => d.Str("PNPDeviceID") is not null && d.Str("Index") is not null)
            .ToList();

        foreach (var entry in data)
        {
            if (entry.Str("InstanceName") is not { } instance || entry["VendorSpecific"] is not byte[] raw) continue;
            var cut = instance.LastIndexOf('_');
            var pnp = cut > 0 ? instance.Substring(0, cut) : instance;
            var drive = drives.FirstOrDefault(d => string.Equals(d.Str("PNPDeviceID"), pnp, StringComparison.OrdinalIgnoreCase));
            if (drive?.Str("Index") is not { } index) continue;

            predict.TryGetValue(instance, out var failing);
            thresholds.TryGetValue(instance, out var limits);
            results[index] = JudgeAta(ParseAttributes(raw), limits ?? new Dictionary<byte, byte>(), failing == true, drive.Str("Model"));
        }
    }

    /// <summary>Table SMART ATA : 2 octets d'en-tête puis 30 entrées de 12 octets (id, drapeaux, valeur, pire, 6 octets bruts).</summary>
    internal static Dictionary<byte, SmartAttribute> ParseAttributes(byte[] raw)
    {
        var attributes = new Dictionary<byte, SmartAttribute>();
        for (int o = 2; o + 12 <= raw.Length && o < 2 + 30 * 12; o += 12)
        {
            var id = raw[o];
            if (id == 0 || attributes.ContainsKey(id)) continue;
            ulong value = 0;
            for (int i = 5; i >= 0; i--) value = (value << 8) | raw[o + 5 + i];
            attributes[id] = new SmartAttribute(id, raw[o + 3], value);
        }
        return attributes;
    }

    internal static Dictionary<byte, byte> ParseThresholds(byte[]? raw)
    {
        var limits = new Dictionary<byte, byte>();
        if (raw is null) return limits;
        for (int o = 2; o + 12 <= raw.Length && o < 2 + 30 * 12; o += 12)
            if (raw[o] != 0) limits[raw[o]] = raw[o + 1];
        return limits;
    }

    internal static DiskHealthResult JudgeAta(Dictionary<byte, SmartAttribute> attrs, Dictionary<byte, byte> limits, bool predictFailure, string? model = null)
    {
        var r = new DiskHealthResult();

        if (predictFailure)
        {
            r.Line("Alerte SMART", "Le disque annonce une panne prochaine", Severity.Critical);
            r.Problem(Severity.Critical, "annonce lui-même une panne prochaine (SMART) : sauvegarder immédiatement et le remplacer.");
        }
        else r.Line("Alerte SMART", "Aucune", Severity.Ok);

        // Seuils inspirés de Scrutiny / Backblaze : dès le premier secteur défectueux, le risque de panne grimpe nettement.
        if (attrs.TryGetValue(Reallocated, out var a5))
        {
            var s = a5.Raw >= 50 ? Severity.Critical : a5.Raw > 0 ? Severity.Warning : Severity.Ok;
            r.Line("Secteurs réalloués", a5.Raw.ToString(), s);
            if (s != Severity.Ok)
                r.Problem(s, $"a {a5.Raw} secteur(s) réalloué(s) : sauvegarder et prévoir son remplacement.");
        }

        ulong unreadable = 0;
        if (attrs.TryGetValue(Pending, out var a197))
        {
            r.Line("Secteurs en attente", a197.Raw.ToString(), a197.Raw > 0 ? Severity.Critical : Severity.Ok);
            unreadable = Math.Max(unreadable, a197.Raw);
        }
        if (attrs.TryGetValue(Uncorrectable, out var a198))
        {
            r.Line("Secteurs irrécupérables", a198.Raw.ToString(), a198.Raw > 0 ? Severity.Critical : Severity.Ok);
            unreadable = Math.Max(unreadable, a198.Raw);
        }
        if (unreadable > 0)
            r.Problem(Severity.Critical, $"a {unreadable} secteur(s) illisible(s) : sauvegarder immédiatement et le remplacer.");

        if (attrs.TryGetValue(ReportedUncorrectable, out var a187))
        {
            var s = a187.Raw >= 10 ? Severity.Critical : a187.Raw > 0 ? Severity.Warning : Severity.Ok;
            r.Line("Erreurs non corrigées", a187.Raw.ToString(), s);
            if (s != Severity.Ok)
                r.Problem(s, $"a signalé {a187.Raw} erreur(s) de lecture non corrigée(s) : sauvegarder et surveiller.");
        }

        if (attrs.TryGetValue(SpinRetry, out var a10))
        {
            r.Line("Relances du moteur", a10.Raw.ToString(), a10.Raw > 0 ? Severity.Warning : Severity.Ok);
            if (a10.Raw > 0)
                r.Problem(Severity.Warning, $"a eu {a10.Raw} difficulté(s) à démarrer son moteur : sauvegarder et surveiller.");
        }

        // Les erreurs CRC viennent presque toujours du câble ou du connecteur, pas du disque.
        if (attrs.TryGetValue(CrcErrors, out var a199))
        {
            var s = a199.Raw >= 10 ? Severity.Warning : (Severity?)null;
            r.Line("Erreurs de transmission (CRC)", a199.Raw >= 10 ? $"{a199.Raw} : vérifier le câble SATA" : a199.Raw.ToString(), s);
            if (s is not null)
                r.Problem(Severity.Warning, $"a {a199.Raw} erreurs de transmission : vérifier ou changer le câble SATA.");
        }

        var below = attrs.Values
            .Where(a => limits.TryGetValue(a.Id, out var t) && t > 0 && t < 0xFE && a.Current <= t)
            .Select(a => a.Id.ToString())
            .ToList();
        if (below.Count > 0)
        {
            r.Line("Sous le seuil du fabricant", "Attribut(s) " + string.Join(", ", below), Severity.Critical);
            r.Problem(Severity.Critical, "a un indicateur SMART sous le seuil du fabricant : sauvegarder et le remplacer.");
        }

        ulong? hours = attrs.TryGetValue(PowerOnHours, out var a9) ? a9.Raw & 0xFFFFFFFF : null;
        if (hours is { } h) r.Line("Heures de fonctionnement", $"{h} h");
        if (attrs.TryGetValue(Temperature, out var a194) && (a194.Raw & 0xFF) is > 0 and < 120 and var t194)
            r.Line("Température", $"{t194} °C");
        if (BytesWritten(attrs, model) is { } written) r.Line("Données écrites", Wmi.FormatBytes(written));

        r.Finish(SsdCondition(attrs), hours);
        return r;
    }

    /// <summary>
    /// Vie restante d'un SSD SATA en % : valeur normalisée de l'attribut d'usure du fabricant (231 SSD Life Left,
    /// 202 Crucial/Micron, 177 Samsung, 233 Intel). Null pour un disque dur ou un SSD qui ne la donne pas.
    /// </summary>
    internal static int? SsdCondition(Dictionary<byte, SmartAttribute> attrs)
    {
        foreach (var id in new byte[] { 231, 202, 177, 233 })
            if (attrs.TryGetValue(id, out var a) && a.Current is > 0 and <= 100) return a.Current;
        return null;
    }

    /// <summary>
    /// Données écrites d'un disque SATA (attribut 241). Chaque fabricant a son unité : seuls ceux dont l'unité est
    /// connue sont affichés (secteurs de 512 octets : Samsung, Crucial/Micron, Seagate, Toshiba ; 32 Mo : Intel ;
    /// 1 Go : SanDisk et SSD WD). Pour les autres, rien n'est affiché plutôt qu'un chiffre faux.
    /// </summary>
    internal static ulong? BytesWritten(Dictionary<byte, SmartAttribute> attrs, string? model)
    {
        if (!attrs.TryGetValue(241, out var a241) || a241.Raw == 0 || string.IsNullOrWhiteSpace(model)) return null;
        var m = model!.Trim().ToUpperInvariant();
        ulong unit =
            m.StartsWith("SAMSUNG") || m.StartsWith("CT") || m.StartsWith("CRUCIAL") || m.StartsWith("MICRON")
            || m.StartsWith("ST") || m.StartsWith("TOSHIBA") ? 512UL :
            m.StartsWith("INTEL") ? 32UL * 1024 * 1024 :
            m.StartsWith("SANDISK") || m.StartsWith("WDC WDS") || m.StartsWith("WD BLUE SA") || m.StartsWith("WD GREEN") ? 1UL << 30 :
            0;
        if (unit == 0) return null;
        var raw = a241.Raw & 0xFFFFFFFFFFFF;
        return raw > ulong.MaxValue / unit ? null : raw * unit;
    }

    // ---------- SSD NVMe : journal de santé (log page 02h) ----------

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceProtocolSpecificProperty = 50, ProtocolTypeNvme = 3, NvmeDataTypeLogPage = 2;
    private const int NvmeHealthLog = 2, LogSize = 512, SpecificDataSize = 40, HeaderSize = 8;

    /// <summary>Délai maximal de réponse d'un SSD NVMe ; au-delà, on passe au disque suivant.</summary>
    internal const int NvmeTimeoutMs = 3000;

    private const uint FileFlagOverlapped = 0x40000000;
    private const int ErrorIoPending = 997;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize,
                                               IntPtr output, int outputSize, IntPtr returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle device, IntPtr overlapped, out int transferred, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle device, IntPtr overlapped);

    /// <summary>
    /// Mémoire d'une requête qu'un disque bloqué n'a jamais rendue : Windows peut encore y écrire, elle n'est donc
    /// jamais libérée (quelques centaines d'octets, seulement pour un disque mourant).
    /// </summary>
    private static readonly List<object> Abandoned = new();

    /// <summary>
    /// Demande au SSD son journal de santé. Simple requête de lecture : rien n'est modifié. La requête est asynchrone
    /// (FILE_FLAG_OVERLAPPED) : si le disque ne répond pas dans <see cref="NvmeTimeoutMs"/>, elle est annulée et
    /// <see cref="TimeoutException"/> est levée, sans bloquer l'analyse des autres disques.
    /// </summary>
    private static byte[]? ReadNvmeLog(string diskNumber)
    {
        const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, ShareReadWrite = 3, OpenExisting = 3;
        var path = @"\\.\PhysicalDrive" + diskNumber;

        // Certains pilotes exigent un accès lecture-écriture pour répondre à la requête, même si elle ne fait que lire.
        foreach (var access in new[] { GenericRead, GenericRead | GenericWrite })
        {
            using var handle = CreateFile(path, access, ShareReadWrite, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
            if (handle.IsInvalid) continue;

            // STORAGE_PROPERTY_QUERY suivi de STORAGE_PROTOCOL_SPECIFIC_DATA puis de la place pour le journal.
            var request = new byte[HeaderSize + SpecificDataSize + LogSize];
            void Put(int offset, int value) => BitConverter.GetBytes(value).CopyTo(request, offset);
            Put(0, StorageDeviceProtocolSpecificProperty);
            Put(4, 0);                       // PropertyStandardQuery
            Put(8, ProtocolTypeNvme);
            Put(12, NvmeDataTypeLogPage);
            Put(16, NvmeHealthLog);
            Put(20, 0);
            Put(24, SpecificDataSize);       // ProtocolDataOffset
            Put(28, LogSize);                // ProtocolDataLength

            var buffer = Send(handle, request);
            if (buffer is null) continue;

            // Réponse : STORAGE_PROTOCOL_DATA_DESCRIPTOR (Version, Size, puis les mêmes données de protocole).
            var offset = HeaderSize + BitConverter.ToInt32(buffer, HeaderSize + 16);
            var length = BitConverter.ToInt32(buffer, HeaderSize + 20);
            if (length < LogSize || offset < HeaderSize || offset + LogSize > buffer.Length) continue;

            var log = new byte[LogSize];
            Array.Copy(buffer, offset, log, 0, LogSize);
            return log;
        }
        return null;
    }

    /// <summary>
    /// IOCTL asynchrone avec délai maximal. La mémoire est hors du ramasse-miettes (le pilote y écrit pendant
    /// l'attente) ; si le disque ne rend même pas la main après l'annulation, elle est abandonnée plutôt que libérée.
    /// </summary>
    private static byte[]? Send(SafeFileHandle handle, byte[] request)
    {
        var size = request.Length;
        var buffer = Marshal.AllocHGlobal(size);
        var overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        var done = new ManualResetEvent(false);
        var release = true;
        try
        {
            Marshal.Copy(request, 0, buffer, size);
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() }, overlapped, false);

            if (!DeviceIoControl(handle, IoctlStorageQueryProperty, buffer, size, buffer, size, IntPtr.Zero, overlapped))
            {
                if (Marshal.GetLastWin32Error() != ErrorIoPending) return null;
                if (!done.WaitOne(NvmeTimeoutMs))
                {
                    CancelIoEx(handle, overlapped);
                    // La requête annulée doit se terminer avant de libérer sa mémoire ; un pilote bloqué peut ne jamais le faire.
                    if (!done.WaitOne(1000))
                    {
                        release = false;
                        lock (Abandoned) Abandoned.Add(done);
                    }
                    throw new TimeoutException($"PhysicalDrive : pas de réponse en {NvmeTimeoutMs} ms");
                }
            }
            if (!GetOverlappedResult(handle, overlapped, out _, false)) return null;

            var result = new byte[size];
            Marshal.Copy(buffer, result, 0, size);
            return result;
        }
        finally
        {
            if (release)
            {
                Marshal.FreeHGlobal(buffer);
                Marshal.FreeHGlobal(overlapped);
                done.Dispose();
            }
        }
    }

    internal static DiskHealthResult JudgeNvme(byte[] log)
    {
        var r = new DiskHealthResult();
        ulong U64(int offset) => BitConverter.ToUInt64(log, offset);   // les compteurs font 16 octets, les 8 premiers suffisent

        var warning = log[0];
        if (warning != 0)
        {
            var reasons = new List<string>();
            if ((warning & 0x01) != 0) reasons.Add("réserve épuisée");
            if ((warning & 0x02) != 0) reasons.Add("température");
            if ((warning & 0x04) != 0) reasons.Add("fiabilité dégradée");
            if ((warning & 0x08) != 0) reasons.Add("passé en lecture seule");
            if ((warning & 0x10) != 0) reasons.Add("sauvegarde de secours en échec");
            var text = reasons.Count > 0 ? string.Join(", ", reasons) : $"code {warning}";
            r.Line("Alerte critique", text, Severity.Critical);
            r.Problem(Severity.Critical, $"lève une alerte critique ({text}) : sauvegarder immédiatement et le remplacer.");
        }
        else r.Line("Alerte critique", "Aucune", Severity.Ok);

        int spare = log[3], spareThreshold = log[4], used = log[5];
        if (spare <= 100)
        {
            var s = spare < spareThreshold ? Severity.Critical : spare < 50 ? Severity.Warning : Severity.Ok;
            r.Line("Réserve disponible", $"{spare} % (seuil {spareThreshold} %)", s);
            if (s == Severity.Critical)
                r.Problem(s, $"n'a plus que {spare} % de réserve, sous le seuil du fabricant : sauvegarder et le remplacer.");
            else if (s == Severity.Warning)
                r.Problem(s, $"a entamé sa réserve ({spare} % restants) : prévoir son remplacement.");
        }

        r.Line("Vie consommée", $"{used} %", used >= 100 ? Severity.Critical : used >= 80 ? Severity.Warning : Severity.Ok);

        // Scrutiny considère une seule erreur média comme un échec du SSD.
        var mediaErrors = U64(160);
        r.Line("Erreurs de données (média)", mediaErrors.ToString(), mediaErrors > 0 ? Severity.Critical : Severity.Ok);
        if (mediaErrors > 0)
            r.Problem(Severity.Critical, $"a enregistré {mediaErrors} erreur(s) de données : sauvegarder et prévoir son remplacement.");

        r.Line("Arrêts brutaux", U64(144).ToString());
        r.Line("Données écrites", Wmi.FormatBytes(U64(48) * 512_000));
        r.Line("Heures de fonctionnement", $"{U64(128)} h");
        if (BitConverter.ToUInt16(log, 1) is > 273 and var kelvin && kelvin - 273 < 120)
            r.Line("Température", $"{kelvin - 273} °C");
        // « Vie consommée » peut dépasser 100 % (255 au plus) : la condition s'arrête à 0 %.
        r.Finish(100 - Math.Min((int)used, 100), U64(128));
        return r;
    }
}
