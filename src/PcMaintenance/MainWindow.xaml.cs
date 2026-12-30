using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PcInspector;
using PcInspector.Report;
using PcMaintenance.Maintenance;

namespace PcMaintenance;

public partial class MainWindow : Window
{
    // « Aucun package installé ne correspond » : rien à mettre à jour.
    private const int WingetNothingToUpgrade = unchecked((int)0x8A150014);

    private bool _running;
    private volatile bool _stopRequested;
    private volatile bool _rebootRequired;
    private readonly MaintenanceReport _report = new();
    private readonly List<string> _installedUpdates = new();
    private IReadOnlyList<WingetUpdate> _wingetUpdates = Array.Empty<WingetUpdate>();
    private string _updateUrl = Updater.ReleasesPage;
    private List<PcInspector.WindowsUpdateFailures.Failure> _failedUpdates = new();
    // Réglages de l'onglet « Affichage et veille » : remis dans le rapport si la maintenance est lancée après.
    private readonly List<(string Step, string Result)> _displaySteps = new();

    private bool _manufacturerTool = true;
    private bool _nvidiaGpu = true;

    /// <summary>Hauteur gardée pour le journal, même sur un petit écran de portable.</summary>
    public const double JournalMinHeight = 180;

    public MainWindow()
    {
        InitializeComponent();
        // Écran de portable (768 ou 900 pixels de haut) : la fenêtre ne dépasse pas la zone utile de l'écran.
        var area = SystemParameters.WorkArea;
        if (Height > area.Height) Height = area.Height;
        if (Width > area.Width) Width = area.Width;
    }

    /// <summary>Le résumé et les étapes prennent au plus la place qui reste au-dessus du journal, puis défilent.</summary>
    private void MainGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        TopScroll.MaxHeight = Math.Max(120, MainGrid.ActualHeight - JournalMinHeight);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ComputerText.Text = Environment.MachineName;
        VersionText.Text = AppInfo.Version;  // même affichage que les autres logiciels
        Title = "PC Maintenance " + VersionText.Text;
        PortableText.Visibility = AppPaths.IsPortable ? Visibility.Visible : Visibility.Collapsed;
        LoadPack();
        ShowDoneSteps();
        var batteryTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        batteryTimer.Tick += (_, _) => ShowBattery();
        batteryTimer.Start();
        _ = ShowManufacturerAsync();
        _ = ShowGpuAsync();
        _ = AnalyzeAsync();
        _ = CheckUpdateAsync();
        // Lancé depuis la clé USB : rapport de PC Inspector tout de suite, état du PC à l'arrivée.
        if (AppPaths.IsPortable) _ = AutoReportAsync("lancement depuis la clé", null);
        else _ = SendReportsAsync();
    }

    /// <summary>Envoie au serveur JVTECH les rapports en attente (si envoi.ini est réglé) et l'écrit dans le journal.</summary>
    private async Task SendReportsAsync()
    {
        if (await ReportUpload.SendPendingAsync() is { } sent && (sent.Sent > 0 || sent.Error is not null))
            Log("Envoi des rapports : " + sent.Summary + (sent.Pending > 0 ? " (nouvel essai au prochain lancement)" : ""));
    }

    /// <summary>
    /// Rapport complet de PC Inspector (toutes ses parties), enregistré sans rien demander dans le dossier du client
    /// (sur la clé en mode clé USB), avec en tête les étapes de la maintenance si elle vient d'avoir lieu.
    /// Ne bloque jamais : une partie qui ne répond pas est notée « non lue », un dossier refusé est remplacé par un autre.
    /// </summary>
    private async Task AutoReportAsync(string moment, IReadOnlyList<PcInspector.Models.InfoSection>? maintenance)
    {
        Log($"Rapport PC Inspector ({moment}) : analyse du PC…");
        try
        {
            var info = ReportInfo.LoadDefaults();
            info.Date = DateTime.Now;
            info.Notes = $"Rapport PC Inspector fait automatiquement par PC Maintenance ({moment}).";
            string pcName;
            try { pcName = $"{PcInspector.Collectors.MachineIdentity.Model()} {PcInspector.Collectors.MachineIdentity.Serial()}".Trim(); }
            catch (Exception) { pcName = Environment.MachineName; }
            if (pcName.Length == 0) pcName = Environment.MachineName;

            var sections = await PcInspector.Report.InspectorReport.CollectAsync(PcInspector.Report.InspectorReport.Collectors());
            if (maintenance is not null) sections.InsertRange(0, maintenance);

            var folder = AppPaths.ClientFolder(string.IsNullOrWhiteSpace(info.Client) ? pcName : info.Client, info.Date);
            var what = maintenance is null ? "Rapport PC" : "Rapport PC apres maintenance";
            var baseName = string.Join("_", new[] { what, info.JobNumber, pcName, info.Date.ToString("yyyy-MM-dd HH-mm") }
                .Where(p => !string.IsNullOrWhiteSpace(p)));
            var saved = await Task.Run(() => PcInspector.Report.InspectorReport.Save(info, sections, baseName, folder, pdf: false));
            if (saved.Path is null)
                Log("Rapport PC Inspector NON enregistré : " + string.Join(" ; ", saved.Problems) + $" (détail : {PcInspector.Report.InspectorReport.LogPath})");
            else
            {
                Log($"Rapport PC Inspector {saved.ReportId} enregistré : " + saved.Path);
                if (saved.Problems.Count > 0) Log("    dossier prévu refusé, enregistré ailleurs : " + string.Join(" ; ", saved.Problems));
            }
            await SendReportsAsync();
        }
        catch (Exception ex)
        {
            PcInspector.Report.InspectorReport.Log("ÉCHEC inattendu du rapport automatique : " + ex);
            Log("Rapport PC Inspector impossible : " + ex.Message);
        }
    }

    private async Task CheckUpdateAsync()
    {
        if (await Updater.CheckAsync() is not { } update) return;
        _updateUrl = update.Url;
        UpdateText.Text = $"Nouvelle version {update.Tag} : télécharger";
    }

    private void UpdateLink_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(_updateUrl) { UseShellExecute = true });

    /// <summary>Remplit (ou rafraîchit) les cases du résumé ; le bouton reste grisé tant que tout n'est pas relu.</summary>
    private async Task AnalyzeAsync()
    {
        RefreshButton.IsEnabled = false;
        try
        {
            ShowWindowsVersion();
            ShowFreeSpace();
            ShowBattery();
            await Task.WhenAll(ShowActivationAsync(), RefreshWindowsUpdateAsync(), RefreshWingetAsync());
        }
        finally
        {
            RefreshButton.IsEnabled = !_running;
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        Log("Analyse relancée.");
        LoadPack();
        await AnalyzeAsync();
    }

    // ---------- Résumé rapide ----------

    private void ShowWindowsVersion()
    {
        var version = WindowsVersion.Read();
        SetCard(Win11Value, version.IsWindows11 ? "Oui" : "Non", version.IsWindows11 ? "OkBrush" : "WarningBrush");
        Win11Detail.Text = version.IsWindows11
            ? $"{version.DisplayVersion} (build {version.Build})"
            : "Compatibilité : voir PC Inspector";
        Win11Card.ToolTip = $"{version.Name} {version.DisplayVersion} (build {version.Build})".Replace("  ", " ");
    }

    private async Task ShowActivationAsync()
    {
        SetCard(ActivationValue, "…", null);
        ActivationDetail.Text = "Lecture en cours…";
        var activation = await Activation.ReadAsync();
        var (text, brush) = activation.State switch
        {
            ActivationState.Permanent => ("Permanente", "OkBrush"),
            ActivationState.Expires => ("Temporaire", "WarningBrush"),
            ActivationState.NotActivated => ("Non activé", "DangerBrush"),
            _ => ("?", "DangerBrush"),
        };
        SetCard(ActivationValue, text, brush);
        ActivationDetail.Text = Activation.Edition(activation.Text);
        ActivationCard.ToolTip = activation.Text;
    }

    /// <summary>
    /// Cadre « Batterie » : seulement sur un portable. Il montre l'usure (capacité perdue depuis l'achat), avec les
    /// mêmes seuils que PC Inspector : bonne sous 40 %, à remplacer bientôt de 40 à 60 %, à remplacer au-delà.
    /// La charge du moment est rappelée en petit. Relu toutes les minutes.
    /// </summary>
    private async void ShowBattery()
    {
        var battery = Battery.Read();
        BatteryCard.Visibility = battery is null ? Visibility.Collapsed : Visibility.Visible;
        if (battery is null) return;
        double? wear;
        try { wear = await Task.Run(() => PcInspector.Collectors.BatteryCollector.WearPercent()); }
        catch (Exception) { wear = null; }  // lecture WMI impossible : l'usure s'affiche « ? »
        var (text, verdict, brush) = Battery.Judge(wear);
        SetCard(BatteryValue, text, brush);
        var charge = battery.Percent is { } p ? $"charge {p} %" : "charge ?";
        BatteryDetail.Text = verdict + " · " + charge;
        BatteryCard.ToolTip = (wear is null ? "Usure non lue par Windows." : $"Usure : {Math.Max(0, wear.Value):0} % de capacité perdue depuis l'achat.")
            + "\n" + (battery.OnMains ? "Sur secteur" : "Sur batterie") + ", " + charge + ".";
    }

    private void ShowFreeSpace()
    {
        try
        {
            var drive = new System.IO.DriveInfo(System.IO.Path.GetPathRoot(Environment.SystemDirectory)!);
            var free = (ulong)drive.AvailableFreeSpace;
            var percent = 100.0 * free / drive.TotalSize;
            SetCard(SpaceValue, Cleanup.Size(free), percent < 10 ? "DangerBrush" : percent < 20 ? "WarningBrush" : "OkBrush");
            SpaceDetail.Text = $"sur {Cleanup.Size((ulong)drive.TotalSize)} ({percent:0} %)";
            SpaceCard.ToolTip = $"Disque {drive.Name.TrimEnd('\\')} : {Cleanup.Size(free)} libres sur {Cleanup.Size((ulong)drive.TotalSize)} ({percent:0} % libre)";
        }
        catch (Exception ex) when (ex is System.IO.IOException or ArgumentException or UnauthorizedAccessException)
        {
            SetCard(SpaceValue, "?", null);
            SpaceDetail.Text = ex.Message;
        }
    }

    private async Task RefreshWindowsUpdateAsync()
    {
        SetCard(WuValue, "…", null);
        WuDetail.Text = "Recherche en cours…";
        try
        {
            var updates = await Task.Run(() => WindowsUpdate.Create().Search(withDrivers: true));
            var reboot = WindowsUpdate.IsRebootPending();
            var drivers = updates.Count(u => u.IsDriver);
            SetCard(WuValue, updates.Count == 0 ? "À jour" : $"{updates.Count} en attente",
                updates.Count == 0 && !reboot ? "OkBrush" : "WarningBrush");
            var failed = await Task.Run(() => PcInspector.WindowsUpdateFailures.Read());
            if (!_running) _failedUpdates = failed ?? new List<PcInspector.WindowsUpdateFailures.Failure>();
            // Une ligne dans le cadre ; la liste complète (pilotes à part) au survol.
            WuDetail.Text = reboot ? "Redémarrage en attente"
                : failed is { Count: > 0 } ? $"⚠ {failed.Count} en échec répété"
                : drivers > 0 ? $"dont {drivers} pilote(s)"
                : updates.Count == 0 ? "Rien à installer" : "Liste au survol";
            var tip = new List<string>();
            if (reboot) tip.Add("Redémarrage en attente pour finir une installation.");
            if (drivers > 0) tip.Add($"Pilotes à installer ({drivers}) :");
            tip.AddRange(updates.Where(u => u.IsDriver).Select(u => "  • " + u.Title));
            if (updates.Count > drivers) tip.Add($"Mises à jour ({updates.Count - drivers}) :");
            tip.AddRange(updates.Where(u => !u.IsDriver).Select(u => "  • " + u.Title));
            if (failed is { Count: > 0 })
            {
                tip.Add($"En échec répété ({failed.Count}) :");
                tip.AddRange(failed.Select(f => $"  • {f.Title} ({f.Code}, {f.Meaning})"));
            }
            WuCard.ToolTip = tip.Count == 0 ? null : string.Join("\n", tip);
        }
        catch (Exception ex) when (WindowsUpdate.IsExpected(ex))
        {
            SetCard(WuValue, "?", "DangerBrush");
            WuDetail.Text = "Recherche impossible";
            WuCard.ToolTip = "Recherche impossible : " + WindowsUpdate.Describe(ex);
        }
    }

    private async Task RefreshWingetAsync()
    {
        SetCard(WingetValue, "…", null);
        WingetDetail.Text = "Recherche en cours…";
        var result = await Winget.ListAsync();
        if (result.Updates is not { } updates)
        {
            SetCard(WingetValue, "?", "DangerBrush");
            WingetDetail.Text = "Recherche impossible";
            WingetCard.ToolTip = result.Error;
            return;
        }
        _wingetUpdates = updates;
        SetCard(WingetValue, updates.Count == 0 ? "À jour" : $"{updates.Count} à mettre à jour", updates.Count == 0 ? "OkBrush" : "WarningBrush");
        WingetDetail.Text = updates.Count == 0 ? "Tout est à jour" : "Liste au survol";
        WingetCard.ToolTip = updates.Count == 0 ? null : string.Join("\n", updates.Select(u => $"• {u.Name} {u.Installed} → {u.Available}"));
    }

    private void SetCard(TextBlock value, string text, string? brush)
    {
        value.Text = text;
        value.Foreground = (Brush)FindResource(brush ?? "TextBrush");
    }

    // ---------- Maintenance ----------

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (new[] { RestoreCheck, AdwCheck, CleanCheck, RepairCheck, ManufacturerCheck, GpuCheck, WuCheck, WingetCheck, PackCheck }.All(c => c.IsChecked != true))
        {
            MessageBox.Show(this, "Cocher au moins une étape.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetRunning(true);
        _report.Begin();
        foreach (var (step, result) in _displaySteps) _report.Step(step, result);
        _report.Compare("Mises à jour Windows en attente", WuValue.Text, before: true);
        _report.Compare("Logiciels à mettre à jour (winget)", WingetValue.Text, before: true);
        _report.Detail("Mises à jour Windows en échec avant l'intervention", _failedUpdates.Select(f => $"{f.Title} : {f.Attempts} échec(s), dernier le {f.Last:dd/MM/yyyy}, {f.Code} : {f.Meaning}"));
        Log("===== Début de la maintenance =====");
        try
        {
            if (RestoreCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("Point de restauration", RunRestorePointAsync)) RememberDone("Restore");
            if (AdwCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("AdwCleaner", RunAdwCleanerAsync)) RememberDone("Adw");
            if (CleanCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("Nettoyage du PC", RunCleanupAsync)) RememberDone("Clean");
            if (RepairCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("Réparer Windows", RunRepairAsync)) RememberDone("Repair");
            if (ManufacturerCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("Pilotes du constructeur", RunManufacturerAsync)) RememberDone("Manufacturer");
            if (GpuCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("Pilote graphique NVIDIA et NVIDIA App", RunGpuDriverAsync)) RememberDone("Gpu");
            if (WuCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("Mises à jour Windows", RunWindowsUpdateAsync)) RememberDone("Wu");
            if (WingetCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("Mise à jour des logiciels", RunWingetAsync)) RememberDone("Winget");
            if (PackCheck.IsChecked == true && !_stopRequested && await SafeStepAsync("Installation des logiciels", RunPackAsync)) RememberDone("Pack");
            Log(_stopRequested ? "===== Maintenance arrêtée =====" : "===== Maintenance terminée =====");
        }
        finally
        {
            _report.Finish();
            SetRunning(false);
        }

        // État « après », puis rapport complet de PC Inspector enregistré tout seul (trace de l'intervention sur ce PC),
        // avant de proposer le redémarrage.
        try { await RecordAfterAsync(); }
        catch (Exception ex) { Log("Relecture de l'état après la maintenance impossible : " + ex.Message); }
        await AutoReportAsync("fin de maintenance", _report.ToSections());

        // Case « Redémarrer à la fin » : redémarrage automatique en 20 s, sans attendre personne devant le PC.
        if (RebootCheck.IsChecked == true && !_stopRequested)
        {
            RestartSoon();
            return;
        }
        AskRestart(_stopRequested, _rebootRequired || WindowsUpdate.IsRebootPending());
    }

    /// <summary>Message de fin : maintenance terminée (ou arrêtée), et proposition de redémarrer le PC.</summary>
    private void AskRestart(bool stopped, bool rebootNeeded)
    {
        var text = FinishMessage(stopped, rebootNeeded);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        var answer = MessageBox.Show(this, text, Title, MessageBoxButton.YesNo,
            rebootNeeded ? MessageBoxImage.Warning : MessageBoxImage.Information, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) { Log("Redémarrage remis à plus tard."); return; }
        Log("Redémarrage du PC dans 5 secondes.");
        Process.Start(new ProcessStartInfo(PcInspector.AppPaths.SystemTool("shutdown.exe"), "/r /t 5") { UseShellExecute = false, CreateNoWindow = true });
    }

    internal static string FinishMessage(bool stopped, bool rebootNeeded)
    {
        var head = stopped ? "Maintenance arrêtée." : "Maintenance terminée.";
        var why = rebootNeeded
            ? "Un redémarrage est nécessaire pour finir les mises à jour."
            : "Un redémarrage est conseillé pour finir proprement.";
        return head + "\n\n" + why
            + "\n\nRedémarrer le PC maintenant ?\n(Oui : redémarrage dans 5 secondes. Non : plus tard.)";
    }

    /// <summary>Redémarrage automatique dans 20 secondes, annulable (shutdown /a) tant qu'il n'a pas commencé.</summary>
    private void RestartSoon()
    {
        var shutdown = PcInspector.AppPaths.SystemTool("shutdown.exe");
        Log("Redémarrage du PC dans 20 secondes.");
        try
        {
            Process.Start(new ProcessStartInfo(shutdown, "/r /t 20 /c \"Maintenance JVTECH terminée : redémarrage pour finir les mises à jour.\"") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log("Redémarrage impossible : " + ex.Message + ". Redémarrer le PC à la main.");
            return;
        }
        var answer = MessageBox.Show(this, "Maintenance terminée. Le PC redémarre dans 20 secondes.\n\nCliquer sur Annuler pour ne pas redémarrer.",
            Title, MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.OK);
        if (answer != MessageBoxResult.Cancel) return;
        var cancel = PcInspector.ProcessRunner.Run(shutdown, "/a", null, TimeSpan.FromSeconds(10));
        Log(cancel.ExitCode == 0 ? "Redémarrage annulé." : "Annulation trop tardive : le redémarrage était déjà lancé.");
    }

    /// <summary>Relit l'état du PC et le note comme « Après » dans le rapport.</summary>
    private async Task RecordAfterAsync()
    {
        await AnalyzeAsync();
        _report.Compare("Mises à jour Windows en attente", WuValue.Text, before: false);
        _report.Compare("Logiciels à mettre à jour (winget)", WingetValue.Text, before: false);
    }

    /// <summary>Une étape qui plante est notée dans le journal et le rapport, puis la maintenance passe à la suivante.</summary>
    private async Task<bool> SafeStepAsync(string title, Func<Task> step)
    {
        try { await step(); return true; }
        catch (Exception ex)
        {
            var file = CrashGuard.Write(ex, fatal: false);
            Log($"{title} : erreur imprévue ({ex.Message}), étape suivante.");
            if (file is not null) Log("    Détail enregistré dans " + file);
            _report.Step(title, "Non fait : erreur imprévue (" + ex.Message + ")");
            return false;
        }
    }

    // ---------- Étapes déjà faites sur ce PC ----------

    /// <summary>Étapes dont il suffit qu'elles aient été faites une fois (les mises à jour, elles, se recomptent à chaque analyse).</summary>
    private (CheckBox Check, TextBlock Status)? StepControls(string key) => key switch
    {
        "Restore" => (RestoreCheck, RestoreStatus),
        "Adw" => (AdwCheck, AdwStatus),
        "Clean" => (CleanCheck, CleanStatus),
        "Repair" => (RepairCheck, RepairStatus),
        "Manufacturer" => (ManufacturerCheck, ManufacturerStatus),
        "Gpu" => (GpuCheck, GpuStatus),
        "Pack" => (PackCheck, PackStatus),
        _ => null,
    };

    private void RememberDone(string key)
    {
        if (StepControls(key) is null) return;
        StepMemory.Save(Environment.MachineName, key);
        if (StepControls(key) is { } c) { c.Check.Foreground = (Brush)FindResource("OkBrush"); c.Check.Tag = "done"; }
    }

    /// <summary>Au lancement : étapes faites ces 3 derniers jours en vert et décochées (on peut les recocher).</summary>
    private void ShowDoneSteps()
    {
        foreach (var key in StepMemory.Read(Environment.MachineName).Keys) ShowIfDone(key);
    }

    private void ShowIfDone(string key)
    {
        if (StepControls(key) is not { } c || !StepMemory.Read(Environment.MachineName).TryGetValue(key, out var when)) return;
        c.Check.IsChecked = false;
        var ok = (Brush)FindResource("OkBrush");
        c.Check.Foreground = ok;
        c.Check.Tag = "done";  // case verte (style StepTile)
        c.Status.Foreground = ok;
        c.Status.Text = $"✓ Déjà fait le {when:dd/MM à HH:mm}. Recocher pour refaire.";
    }

    private async Task RunCleanupAsync()
    {
        CleanStatus.Text = "En cours (voir le journal)…";
        Log("--- Nettoyage du PC ---");
        // Le Progress doit être créé ici, sur le fil de la fenêtre : créé dans Task.Run, il appelait Log depuis un
        // autre fil et Windows fermait le logiciel.
        var log = new Progress<string>(Log);
        var result = await Task.Run(() => Cleanup.Run(log));
        CleanStatus.Text = $"Terminé : {Cleanup.Size(result.Freed)} libérés.";
        Log($"Nettoyage : {Cleanup.Size(result.Freed)} libérés.");
        _report.Step("Nettoyage du PC", $"{Cleanup.Size(result.Freed)} libérés");
        _report.Detail("Nettoyage", result.Done);
        _report.Detail("Raccourcis cassés mis de côté", result.MovedShortcuts);
        _report.Detail("Programmes lancés au démarrage (à désactiver s'ils sont inutiles)", result.Startup);
        ShowFreeSpace();
    }

    private async Task RunWindowsUpdateAsync()
    {
        Log("--- Mises à jour Windows ---");
        var status = new Progress<string>(text => WuStatus.Text = text);
        var log = new Progress<string>(Log);
        var outcome = await Task.Run(() => InstallWindowsUpdates(status, log));
        WuStatus.Text = outcome;
        Log("Windows Update : " + outcome);
        _report.Step("Mises à jour Windows", outcome);
        _report.Detail("Mises à jour Windows installées", _installedUpdates);
    }

    /// <summary>Recherche puis installe chaque mise à jour, en s'arrêtant entre deux si on le demande.</summary>
    private string InstallWindowsUpdates(IProgress<string> status, IProgress<string> log)
    {
        try
        {
            lock (_installedUpdates) _installedUpdates.Clear();
            status.Report("Recherche des mises à jour…");
            var agent = WindowsUpdate.Create();
            var updates = agent.Search(withDrivers: true);
            log.Report(updates.Count == 0 ? "Aucune mise à jour à installer." : $"{updates.Count} mise(s) à jour trouvée(s).");
            if (updates.Count == 0) return "Windows est à jour.";

            int installed = 0, failed = 0;
            for (var i = 0; i < updates.Count; i++)
            {
                if (_stopRequested) break;
                var update = updates[i];
                status.Report($"Installation {i + 1}/{updates.Count} : {update.Title}");
                log.Report($"({i + 1}/{updates.Count}) {update.Title}");
                try
                {
                    if (agent.Install(update, out var reboot))
                    {
                        installed++;
                        lock (_installedUpdates) _installedUpdates.Add(update.Title);
                        log.Report(reboot ? "    installée, redémarrage nécessaire" : "    installée");
                        if (reboot) _rebootRequired = true;
                    }
                    else
                    {
                        failed++;
                        log.Report("    échec de l'installation");
                    }
                }
                catch (Exception ex) when (WindowsUpdate.IsExpected(ex))
                {
                    failed++;
                    log.Report("    échec : " + WindowsUpdate.Describe(ex));
                }
            }

            var summary = $"{installed} installée(s)" + (failed > 0 ? $", {failed} en échec" : "");
            if (installed + failed < updates.Count) summary += $", {updates.Count - installed - failed} non traitée(s) (arrêt demandé)";
            return summary + (_rebootRequired ? " ; redémarrage nécessaire." : ".");
        }
        catch (Exception ex) when (WindowsUpdate.IsExpected(ex))
        {
            log.Report("Erreur : " + WindowsUpdate.Describe(ex));
            return "Impossible d'utiliser Windows Update : " + WindowsUpdate.Describe(ex) + ". Essayer « Ouvrir Windows Update ».";
        }
    }

    private async Task RunWingetAsync()
    {
        Log("--- Logiciels : winget upgrade --all ---");
        WingetStatus.Text = "Mise à jour des logiciels en cours (voir le journal)…";
        var code = await Winget.UpgradeAllAsync(new Progress<string>(Log));
        WingetStatus.Text = code switch
        {
            null => "winget n'est pas installé sur ce PC.",
            0 => "Terminé.",
            WingetNothingToUpgrade => "Rien à mettre à jour.",
            var other => $"Terminé avec des erreurs (code 0x{other:X8}) : voir le journal.",
        };
        Log("winget : " + WingetStatus.Text);
        _report.Step("Mise à jour des logiciels (winget)", WingetStatus.Text);
        if (code is 0) _report.Detail("Logiciels mis à jour", _wingetUpdates.Select(u => $"{u.Name} {u.Installed} → {u.Available}"));
    }

    private void SetRunning(bool running)
    {
        _running = running;
        if (running)
        {
            _stopRequested = false;
            _rebootRequired = false;
        }
        StartButton.IsEnabled = !running;
        DisplayButton.IsEnabled = !running;
        ReportButton.IsEnabled = !running;
        RestoreCheck.IsEnabled = !running;
        AdwCheck.IsEnabled = !running;
        PackCheck.IsEnabled = !running;
        RebootCheck.IsEnabled = !running;
        PackList.IsEnabled = !running;
        StopButton.IsEnabled = running;
        StopButton.Content = "Arrêter après l'étape";
        CleanCheck.IsEnabled = !running;
        RepairCheck.IsEnabled = !running;
        ManufacturerCheck.IsEnabled = !running && _manufacturerTool;
        GpuCheck.IsEnabled = !running && _nvidiaGpu;
        RefreshButton.IsEnabled = !running;
        WuCheck.IsEnabled = !running;
        WingetCheck.IsEnabled = !running;
    }

    // ---------- Onglet « Affichage et veille » ----------

    private async void DisplayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        var checks = new[] { IconsCheck, ResolutionCheck, ScaleCheck, SleepCheck };
        if (checks.All(c => c.IsChecked != true))
        {
            MessageBox.Show(this, "Cocher au moins un réglage.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool icons = IconsCheck.IsChecked == true, resolution = ResolutionCheck.IsChecked == true,
            scale = ScaleCheck.IsChecked == true, sleep = SleepCheck.IsChecked == true;

        SetRunning(true);
        foreach (var c in checks) c.IsEnabled = false;
        if (_report.IsEmpty) _report.Begin();
        Log("--- Affichage et veille ---");
        try
        {
            // La résolution d'abord : la mise à l'échelle recommandée par Windows dépend de la résolution.
            if (resolution) await SafeStepAsync("Résolution de l'écran", async () =>
            {
                var lines = await Task.Run(() => PcMaintenance.Preparation.Display.MaxResolutions().ToList());
                ShowDisplayStep(ResolutionStatus, "Résolution de l'écran", lines);
            });
            if (scale) await SafeStepAsync("Mise à l'échelle", async () =>
                ShowDisplayStep(ScaleStatus, "Mise à l'échelle", await Task.Run(() => DisplayPower.ScaleTo100())));
            if (sleep) await SafeStepAsync("Mise en veille", async () =>
                ShowDisplayStep(SleepStatus, "Mise en veille", new List<string> { await Task.Run(() => DisplayPower.NoSleepOnMains()) }));
            // Les icônes en dernier : l'Explorateur redémarre.
            if (icons) await SafeStepAsync("Icônes du Bureau", async () =>
                ShowDisplayStep(IconsStatus, "Icônes du Bureau", new List<string> { await Task.Run(() => DisplayPower.SmallDesktopIcons()) }));
            Log("Affichage et veille : terminé.");
        }
        finally
        {
            _report.Finish();
            foreach (var c in checks) c.IsEnabled = true;
            SetRunning(false);
        }
    }

    private void ShowDisplayStep(TextBlock status, string step, List<string> lines)
    {
        if (lines.Count == 0) lines.Add("Aucun écran trouvé.");
        var text = string.Join(" ", lines);
        status.Text = text;
        foreach (var line in lines) Log(step + " : " + line);
        _displaySteps.RemoveAll(s => s.Step == step);
        _displaySteps.Add((step, text));
        _report.Step(step, text);
    }

    // ---------- Nouvelles étapes ----------

    private async Task RunRestorePointAsync()
    {
        Log("--- Point de restauration ---");
        RestoreStatus.Text = "Création en cours…";
        var log = new Progress<string>(Log);
        var result = await Task.Run(() => RestorePoint.Create(log));
        RestoreStatus.Text = result;
        Log("Point de restauration : " + result);
        _report.Step("Point de restauration", result);
    }

    private async Task RunRepairAsync()
    {
        Log("--- Réparer Windows (DISM + SFC) ---");
        RepairStatus.Text = "En cours, 20 à 45 minutes (voir le journal)…";
        var log = new Progress<string>(Log);
        var result = await Task.Run(() => Repair.Run(log));
        RepairStatus.Text = result.Summary;
        if (result.RebootRequired) _rebootRequired = true;
        _report.Step("Réparer Windows (DISM + SFC)", result.Summary);
        _report.Detail("Réparation de Windows", result.Details);
    }

    private async Task RunManufacturerAsync()
    {
        Log("--- Pilotes du constructeur ---");
        ManufacturerStatus.Text = "En cours, parfois 30 minutes ou plus (voir le journal)…";
        // Pas de BIOS pendant une maintenance chez le client : trop risqué sans surveillance (coupure, batterie).
        var result = await PcMaintenance.Preparation.Manufacturer.RunAsync(bios: false, new Progress<string>(Log));
        ManufacturerStatus.Text = result.Summary;
        if (result.RebootRequired) _rebootRequired = true;
        Log("Pilotes du constructeur : " + result.Summary);
        _report.Step("Pilotes du constructeur", result.Summary);
    }

    /// <summary>
    /// Affiche l'outil prévu pour la marque. L'étape reste décochée par défaut (décision du 24/11/2026) : elle peut
    /// durer longtemps. Sur une autre marque, elle est grisée : les pilotes passent par Windows Update.
    /// </summary>
    private async Task ShowManufacturerAsync()
    {
        var name = await Task.Run(PcMaintenance.Preparation.Manufacturer.Read);
        var tool = PcMaintenance.Preparation.Manufacturer.ToolFor(name);
        _manufacturerTool = tool is not null;
        if (tool is null)
        {
            ManufacturerCheck.IsChecked = false;
            ManufacturerCheck.IsEnabled = false;
            ManufacturerStatus.Text = $"Pas d'outil prévu pour « {(name.Length == 0 ? "constructeur inconnu" : name)} » : les pilotes passent par Windows Update (étape 7).";
            return;
        }
        ManufacturerStatus.Text = $"{name} : {tool}, installé avec winget si besoin. Pilotes et firmwares, sans le BIOS. Souvent 15 à 45 minutes.";
        ShowIfDone("Manufacturer");
    }

    private async Task RunGpuDriverAsync()
    {
        Log("--- Pilote graphique NVIDIA et NVIDIA App ---");
        GpuStatus.Text = "En cours, 10 à 30 minutes selon la connexion (voir le journal)…";
        var result = await NvidiaDriver.RunAsync(new Progress<string>(Log));
        GpuStatus.Text = result.Summary;
        if (result.Installed) _rebootRequired = true;
        Log("Pilote graphique : " + result.Summary);
        _report.Step("Pilote graphique NVIDIA et NVIDIA App", result.Summary);
    }

    /// <summary>
    /// Avant de cocher : version installée et dernière version du pilote NVIDIA et de NVIDIA App (lues sur nvidia.com).
    /// L'étape reste décochée par défaut ; elle est grisée sans carte NVIDIA.
    /// </summary>
    private async Task ShowGpuAsync()
    {
        GpuStatus.Text = "Recherche de la carte graphique et du dernier pilote NVIDIA…";
        NvidiaDriver.Status? status;
        try { status = await NvidiaDriver.CheckAsync(); }
        catch (Exception ex) { GpuStatus.Text = "Vérification impossible : " + ex.Message; return; }
        _nvidiaGpu = status is not null;
        if (status is null)
        {
            GpuCheck.IsChecked = false;
            GpuCheck.IsEnabled = false;
            GpuStatus.Text = "Pas de carte NVIDIA. Carte AMD : logiciel AMD Software ; carte Intel : Windows Update (étape 7).";
            return;
        }
        GpuStatus.Text = GpuSummary(status);
        GpuStatus.Foreground = (Brush)FindResource(status.DriverOutdated || status.AppOutdated || status.AppInstalled is null ? "WarningBrush"
            : status.LatestDriver is null ? "MutedTextBrush" : "OkBrush");
        if (!status.DriverOutdated && !status.AppOutdated && status.AppInstalled is not null) ShowIfDone("Gpu");
    }

    internal static string GpuSummary(NvidiaDriver.Status s)
    {
        var installed = s.Gpu.InstalledVersion ?? "inconnu";
        var driver = s.LatestDriver is null
            ? $"Pilote {installed} (dernière version introuvable sur nvidia.com)"
            : s.DriverOutdated ? $"Pilote {installed} : le {s.LatestDriver} est disponible, à cocher"
            : $"Pilote {installed} : à jour";
        var app = s.AppInstalled is null ? "NVIDIA App absente : installée si l'étape est cochée"
            : s.AppLatest is null ? $"NVIDIA App {s.AppInstalled}"
            : s.AppOutdated ? $"NVIDIA App {s.AppInstalled} : la {s.AppLatest} est disponible"
            : $"NVIDIA App {s.AppInstalled} : à jour";
        return $"{s.Gpu.Name}. {driver}. {app}.";
    }

    private async Task RunAdwCleanerAsync()
    {
        Log("--- AdwCleaner ---");
        AdwStatus.Text = "En cours (voir le journal)…";
        var result = await AdwCleaner.RunAsync(new Progress<string>(Log));
        AdwStatus.Text = result.Summary;
        Log("AdwCleaner : " + result.Summary + (result.LogPath is null ? "" : " Journal : " + result.LogPath));
        _report.Step("Suppression des adwares (AdwCleaner)", result.Summary);
    }

    private void LoadPack()
    {
        PackList.Children.Clear();
        foreach (var item in SoftwarePack.Load())
            PackList.Children.Add(new CheckBox { Content = item.Name, Tag = item, IsChecked = item.Checked, Margin = new Thickness(0, 2, 14, 2) });
    }

    private void EditPack_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = SoftwarePack.EnsureFile();
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{file}\"") { UseShellExecute = true });
            Log($"Liste du pack ouverte : {file}. Relancer l'analyse après l'avoir enregistrée pour la recharger.");
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log("Impossible d'ouvrir la liste du pack : " + ex.Message);
        }
    }

    // « Déjà installé » : winget n'a rien à faire.
    private const int WingetAlreadyInstalled = unchecked((int)0x8A15002B);

    private async Task RunPackAsync()
    {
        var items = PackList.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (PackItem)c.Tag).ToList();
        Log("--- Pack logiciels nouveau PC ---");
        if (items.Count == 0)
        {
            PackStatus.Text = "Aucun logiciel coché.";
            return;
        }

        var done = new List<string>();
        int installed = 0, already = 0, failed = 0;
        foreach (var item in items)
        {
            if (_stopRequested) break;
            PackStatus.Text = $"Installation de {item.Name}…";
            Log($"{item.Name} : winget install -e --id {item.Id}");
            var code = await Winget.InstallAsync(item.Id, new Progress<string>(Log));
            if (code is null) { PackStatus.Text = "winget n'est pas installé sur ce PC."; Log(PackStatus.Text); break; }
            if (code == 0) { installed++; done.Add(item.Name + " : installé"); }
            else if (code == WingetAlreadyInstalled) { already++; done.Add(item.Name + " : déjà installé"); }
            else { failed++; done.Add($"{item.Name} : échec (code 0x{code:X8})"); }
        }
        var summary = $"{installed} installé(s)" + (already > 0 ? $", {already} déjà présent(s)" : "") + (failed > 0 ? $", {failed} en échec" : "") + ".";
        if (done.Count > 0) PackStatus.Text = summary;
        Log("Pack logiciels : " + PackStatus.Text);
        _report.Step("Pack logiciels nouveau PC", PackStatus.Text);
        _report.Detail("Logiciels du pack", done);
    }

    private void ReportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_report.IsEmpty)
        {
            MessageBox.Show(this, "Lancer d'abord la maintenance : le rapport décrit les étapes réalisées.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new ExportWindow { Owner = this, FilePrefix = "Maintenance" };
        if (dialog.ShowDialog() != true || dialog.Info is null || dialog.FilePath is null) return;
        try
        {
            ReportWriter.Write(dialog.FilePath, dialog.Info, _report.ToSections());
            Process.Start(new ProcessStartInfo(dialog.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Impossible d'enregistrer le rapport : " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _stopRequested = true;
        StopButton.IsEnabled = false;
        StopButton.Content = "Arrêt demandé…";
        Log("Arrêt demandé : la maintenance s'arrête à la fin de l'étape en cours.");
    }

    private void Win11Upgrade_Click(object sender, RoutedEventArgs e)
    {
        const string title = "Passer à Windows 11";
        if (_running) return;
        var version = WindowsVersion.Read();
        if (version.IsWindows11 && MessageBox.Show(this,
                $"Ce PC est déjà sous {version.Name} {version.DisplayVersion}. Lancer quand même l'installation depuis une ISO (passage à une version plus récente, ou réparation en gardant les fichiers) ?",
                title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        var blockers = Windows11Upgrade.Blockers();
        if (blockers.Count > 0)
        {
            Log("Passage à Windows 11 impossible : " + string.Join(" ", blockers));
            MessageBox.Show(this, string.Join("\n\n", blockers), title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "ISO de Windows 11 (téléchargée sur le site de Microsoft)",
            Filter = "Image ISO (*.iso)|*.iso",
            InitialDirectory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        };
        if (dialog.ShowDialog(this) != true) return;

        var warnings = Windows11Upgrade.Warnings();
        var message = "Windows 11 va être installé par-dessus Windows, en gardant les fichiers, les logiciels et les réglages.\n\n"
            + "• Ce PC n'est pas officiellement compatible : Microsoft ne garantit pas les mises à jour, et chaque nouvelle version annuelle "
            + "devra peut-être être installée de la même façon.\n"
            + "• Un filigrane « Configuration requise non remplie » peut apparaître.\n"
            + "• Le PC redémarre plusieurs fois (30 à 90 minutes). Brancher le chargeur.\n"
            + "• Une sauvegarde des données du client est conseillée avant de lancer.\n"
            + string.Concat(warnings.Select(w => "• " + w + "\n"))
            + "\nLancer la mise à niveau ?";
        if (MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        var iso = dialog.FileName;
        var log = new Progress<string>(Log);
        Win11Button.IsEnabled = false;
        Task.Run(() => Windows11Upgrade.Start(iso, log)).ContinueWith(t =>
        {
            Win11Button.IsEnabled = true;
            var error = t.Exception?.GetBaseException().Message ?? t.Result;
            if (error is null)
            {
                _report.Step("Passage à Windows 11", "Mise à niveau lancée depuis l'ISO (PC non compatible), fichiers et logiciels gardés.");
                return;
            }
            Log("Passage à Windows 11 : " + error);
            MessageBox.Show(this, error, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Listing_Click(object sender, RoutedEventArgs e) => new ListingWindow { Owner = this }.Show();

    /// <summary>Impression directe sur l'étiqueteuse choisie dans la fenêtre d'impression de Windows (comme PC Inspector).</summary>
    private void Label_Click(object sender, RoutedEventArgs e)
    {
        var info = ReportInfo.LoadDefaults();
        info.Date = DateTime.Now;
        try { LabelPrinter.Print(this, info); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Printing.PrintSystemException or System.IO.IOException)
        {
            MessageBox.Show(this, "Impression impossible : " + ex.Message, "Étiquette PC", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenWindowsUpdate_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("ms-settings:windowsupdate") { UseShellExecute = true });

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (LogBox.Text.Length > 0) Clipboard.SetText(LogBox.Text);
    }

    private void Log(string text)
    {
        // Appelé d'un autre fil : on repasse par celui de la fenêtre au lieu de planter.
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => Log(text))); return; }
        CrashGuard.Trace(text);
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_running) return;
        var answer = MessageBox.Show(this, "La maintenance est en cours. Fermer quand même ?\n\nUne installation déjà commencée continue en arrière-plan.",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) e.Cancel = true;
    }
}
