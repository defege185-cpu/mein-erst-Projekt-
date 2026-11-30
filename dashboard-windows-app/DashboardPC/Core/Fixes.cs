using System.Diagnostics;
using System.Management;
using System.ServiceProcess;
using Microsoft.Win32;

namespace DashboardPC.Core;

public enum UiKind { None, Open, Tab, Restart }

public sealed record FixOutcome(string Id, string Title, bool Ok, string Message, bool Reboot);

public sealed class FixDef
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string[] Actions { get; init; } = [];
    public int Minutes { get; init; } = 1;
    public bool Reboot { get; init; }
    public bool Irreversible { get; init; }
    public bool Tool { get; init; }
    public UiKind Ui { get; init; }
    public string Target { get; init; } = "";
    /// <summary>Script de réparation (arrière-plan). Renvoie (réussi, message).</summary>
    public Func<OpContext, string[], (bool Ok, string Msg)>? Run { get; init; }
}

/// <summary>Réparations : uniquement des outils et API officiels de Windows (aucun PowerShell).</summary>
public static class Fixes
{
    public static readonly Dictionary<string, FixDef> All = new();
    private static void Add(FixDef f) => All[f.Id] = f;

    public static string SystemDrive => Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');   // « C: »
    private static string Win => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static FixOutcome Invoke(OpContext ctx, string id, string[] data)
    {
        var f = All[id];
        ctx.Set(f.Title);
        AppLog.Write(L.T("Réparation : ") + f.Title);
        (bool Ok, string Msg) r;
        try { r = f.Run!(ctx, data); }
        catch (Exception ex) { r = (false, ex.Message); }
        AppLog.Write($"  => {(r.Ok ? "OK" : L.T("ÉCHEC"))} : {r.Msg}");
        return new FixOutcome(id, f.Title, r.Ok, r.Msg, f.Reboot && r.Ok);
    }

    // ------------------------------------------------------------------ outils communs
    public static void StopService(string name, OpContext? ctx = null)
    {
        try
        {
            using var s = new ServiceController(name);
            if (s.Status != ServiceControllerStatus.Stopped) { s.Stop(); s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)); }
        }
        catch (Exception ex) { ctx?.Out($"  {name} : {ex.Message}"); }
    }
    public static void StartService(string name)
    {
        using var s = new ServiceController(name);
        if (s.Status != ServiceControllerStatus.Running) { s.Start(); s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)); }
    }
    public static bool ServiceRunning(string name)
    {
        try { using var s = new ServiceController(name); return s.Status == ServiceControllerStatus.Running; } catch { return false; }
    }

    public static long FolderSize(string path, int minAgeDays)
    {
        if (!Directory.Exists(path)) return 0;
        var cut = DateTime.Now.AddDays(-minAgeDays);
        long sum = 0;
        foreach (var f in SafeFiles(path)) { try { var fi = new FileInfo(f); if (fi.LastWriteTime < cut) sum += fi.Length; } catch { } }
        return sum;
    }

    public static IEnumerable<string> SafeFiles(string root)
    {
        var stack = new Stack<string>(); stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files = [], dirs = [];
            try { files = Directory.GetFiles(d); } catch { }
            try
            {
                dirs = Directory.GetDirectories(d)
                    .Where(x => { try { return !new DirectoryInfo(x).Attributes.HasFlag(FileAttributes.ReparsePoint); } catch { return false; } }).ToArray();
            }
            catch { }
            foreach (var f in files) yield return f;
            foreach (var x in dirs) stack.Push(x);
        }
    }

    public static long RemoveOldFiles(string path, int minAgeDays)
    {
        if (!Directory.Exists(path)) return 0;
        var cut = DateTime.Now.AddDays(-minAgeDays);
        long freed = 0;
        foreach (var f in SafeFiles(path).ToList())
        {
            try
            {
                var fi = new FileInfo(f);
                if (fi.LastWriteTime >= cut) continue;
                var len = fi.Length;
                fi.Attributes = FileAttributes.Normal;
                fi.Delete(); freed += len;
            }
            catch { }
        }
        // dossiers devenus vides, les plus profonds d'abord
        try
        {
            foreach (var d in Directory.GetDirectories(path, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length))
            {
                try { if (!Directory.EnumerateFileSystemEntries(d).Any() && Directory.GetLastWriteTime(d) < cut) Directory.Delete(d); } catch { }
            }
        }
        catch { }
        return freed;
    }

    public sealed record JunkLocation(string Name, string Path, int Age);
    public static JunkLocation[] JunkLocations()
    {
        var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return
        [
            new(L.T("Fichiers temporaires de votre compte"), System.IO.Path.GetTempPath(), 2),
            new(L.T("Fichiers temporaires de Windows"), System.IO.Path.Combine(Win, "Temp"), 2),
            new(L.T("Cache de téléchargement de Windows Update"), System.IO.Path.Combine(Win, @"SoftwareDistribution\Download"), 0),
            new(L.T("Rapports d'erreurs Windows"), System.IO.Path.Combine(pd, @"Microsoft\Windows\WER\ReportArchive"), 0),
            new(L.T("Rapports d'erreurs en attente"), System.IO.Path.Combine(pd, @"Microsoft\Windows\WER\ReportQueue"), 0),
        ];
    }

    public static string? MpCmdRun()
    {
        var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows Defender\Platform");
        try
        {
            var latest = Directory.GetDirectories(platform).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(d => Path.Combine(d, "MpCmdRun.exe")).FirstOrDefault(File.Exists);
            if (latest != null) return latest;
        }
        catch { }
        var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Windows Defender\MpCmdRun.exe");
        return File.Exists(p) ? p : null;
    }

    public static ManagementBaseObject? DefenderStatus()
    {
        try { return Wmi.First(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpComputerStatus"); } catch { return null; }
    }

    // ------------------------------------------------------------------ catalogue
    static Fixes()
    {
        Add(new FixDef
        {
            Id = "dismsfc", Title = L.T("Réparer les fichiers de Windows (DISM + SFC)"), Minutes = 40, Tool = true,
            Actions =
            [
                L.T("DISM /Online /Cleanup-Image /RestoreHealth : répare l'image de Windows avec les fichiers officiels de Windows Update (10 à 30 minutes)"),
                L.T("sfc /scannow : vérifie et répare les fichiers système protégés (10 à 20 minutes)"),
            ],
            Run = (ctx, _) =>
            {
                ctx.Set(L.T("DISM : réparation de l'image Windows (10 à 30 minutes)..."));
                var a = Proc.Run(ctx, Proc.Sys("dism.exe"), "/Online /Cleanup-Image /RestoreHealth /NoRestart");
                ctx.Set(L.T("SFC : vérification des fichiers système (10 à 20 minutes)..."));
                var b = Proc.Run(ctx, Proc.Sys("sfc.exe"), "/scannow", System.Text.Encoding.Unicode);
                var msg = L.F("DISM : {0} ; SFC : {1}", (a.Code == 0 ? L.T("réussi") : L.T("code ") + a.Code), (b.Last != "" ? b.Last : L.T("code ") + b.Code));
                return (a.Code == 0, msg + L.T(@" (détails : C:\Windows\Logs\CBS\CBS.log)"));
            }
        });

        Add(new FixDef
        {
            Id = "cleanup", Title = L.T("Nettoyer les fichiers inutiles"), Minutes = 3, Tool = true, Irreversible = true,
            Actions =
            [
                L.T("Supprimer les fichiers temporaires de plus de 2 jours (votre compte et Windows)"),
                L.T("Vider la corbeille de tous les disques"),
                L.T("Vider le cache de téléchargement de Windows Update (les mises à jour installées ne sont pas touchées)"),
                L.T("Supprimer les anciens rapports d'erreurs de Windows"),
            ],
            Run = (ctx, _) =>
            {
                long freed = 0;
                foreach (var loc in JunkLocations())
                {
                    ctx.Set(L.T("Nettoyage : ") + loc.Name);
                    long f;
                    if (loc.Path.Contains("SoftwareDistribution", StringComparison.OrdinalIgnoreCase))
                    {
                        var was = ServiceRunning("wuauserv");
                        StopService("wuauserv", ctx);
                        f = RemoveOldFiles(loc.Path, 0);
                        if (was) { try { StartService("wuauserv"); } catch { } }
                    }
                    else f = RemoveOldFiles(loc.Path, loc.Age);
                    ctx.Out(L.F("  {0} : {1} libérés", loc.Name, Fmt.Size(f)));
                    freed += f;
                }
                ctx.Set(L.T("Nettoyage : corbeille"));
                var rb = Native.RecycleBinSize();
                if (rb > 0 && Native.EmptyRecycleBin()) { freed += rb; ctx.Out(L.F("  Corbeille : {0} libérés", Fmt.Size(rb))); }
                return (true, L.F("{0} libérés.", Fmt.Size(freed)));
            }
        });

        Add(new FixDef { Id = "restart", Title = L.T("Redémarrer l'ordinateur"), Ui = UiKind.Restart });
        Add(new FixDef { Id = "backup", Title = L.T("Ouvrir la sauvegarde Windows"), Ui = UiKind.Open, Target = "ms-settings:backup" });
        Add(new FixDef { Id = "opensecurity", Title = L.T("Ouvrir Sécurité Windows"), Ui = UiKind.Open, Target = "windowsdefender:" });
        Add(new FixDef { Id = "gotoupdates", Title = L.T("Voir les mises à jour"), Ui = UiKind.Tab, Target = "2" });
        Add(new FixDef { Id = "netsettings", Title = L.T("Ouvrir les paramètres réseau"), Ui = UiKind.Open, Target = "ms-settings:network-status" });
        Add(new FixDef { Id = "devmgmt", Title = L.T("Ouvrir le Gestionnaire de périphériques"), Ui = UiKind.Open, Target = "devmgmt.msc" });
        Add(new FixDef { Id = "memtest", Title = L.T("Tester la mémoire (Diagnostic de la mémoire Windows)"), Ui = UiKind.Open, Target = "mdsched.exe" });
        Add(new FixDef { Id = "startupapps", Title = L.T("Gérer les applications au démarrage"), Ui = UiKind.Open, Target = "ms-settings:startupapps" });
        Add(new FixDef { Id = "taskmgr", Title = L.T("Ouvrir le Gestionnaire des tâches"), Ui = UiKind.Open, Target = "taskmgr.exe" });
        Add(new FixDef { Id = "storage", Title = L.T("Ouvrir les paramètres de stockage"), Ui = UiKind.Open, Target = "ms-settings:storagesense" });

        Add(new FixDef
        {
            Id = "chkdsk", Title = L.T("Réparer le système de fichiers (chkdsk)"), Minutes = 1, Reboot = true,
            Actions = [L.T("Marquer le(s) disque(s) concerné(s) pour une vérification complète chkdsk au prochain redémarrage (fsutil dirty set)")],
            Run = (ctx, data) =>
            {
                var letters = data.Length > 0 ? data : [SystemDrive.Substring(0, 1)];
                var msgs = new List<string>(); var ok = true;
                foreach (var l in letters)
                {
                    var r = Proc.Run(ctx, Proc.Sys("fsutil.exe"), $"dirty set {l}:");
                    if (r.Code == 0) msgs.Add(L.F("{0}: vérifié au prochain redémarrage", l)); else { ok = false; msgs.Add(L.F("{0}: échec (code {1})", l, r.Code)); }
                }
                return (ok, string.Join(" ; ", msgs));
            }
        });

        Add(new FixDef
        {
            Id = "services", Title = L.T("Redémarrer les services Windows arrêtés"), Minutes = 1,
            Actions =
            [
                L.T("Démarrer les services essentiels arrêtés listés dans le problème"),
                L.T("Si un service est « Désactivé », remettre son démarrage d'origine (Automatique, ou Manuel pour Windows Update et BITS)"),
            ],
            Run = (ctx, data) =>
            {
                string[] manual = ["wuauserv", "BITS", "W32Time"];
                var msgs = new List<string>(); var ok = true;
                foreach (var n in data)
                {
                    ctx.Set(L.T("Service : ") + n);
                    try
                    {
                        using var s = new ServiceController(n);
                        if (s.StartType == ServiceStartMode.Disabled)
                        {
                            var mode = manual.Contains(n) ? "demand" : "auto";
                            Proc.Run(ctx, Proc.Sys("sc.exe"), $"config {n} start= {mode}");
                        }
                        if (!manual.Contains(n)) StartService(n);
                        msgs.Add(n + " OK");
                    }
                    catch (Exception ex) { ok = false; msgs.Add($"{n} : {ex.Message}"); }
                }
                return (ok, string.Join(" ; ", msgs));
            }
        });

        Add(new FixDef
        {
            Id = "firewall", Title = L.T("Réactiver le pare-feu Windows"), Minutes = 1,
            Actions = [L.T("netsh advfirewall set allprofiles state on : active le pare-feu Windows Defender pour les réseaux privés, publics et de domaine")],
            Run = (ctx, _) =>
            {
                var r = Proc.Run(ctx, Proc.Sys("netsh.exe"), "advfirewall set allprofiles state on");
                return (r.Code == 0, r.Code == 0 ? L.T("Pare-feu activé sur tous les profils.") : L.T("Échec : ") + r.Last);
            }
        });

        Add(new FixDef
        {
            Id = "defrtp", Title = L.T("Réactiver la protection en temps réel de Microsoft Defender"), Minutes = 1,
            Actions = [L.T("Remettre « Protection en temps réel » à Activé (API officielle de Defender) ; si Windows refuse, Sécurité Windows s'ouvre pour l'activer vous-même")],
            Run = (ctx, _) =>
            {
                try
                {
                    using var cls = new ManagementClass(@"root\Microsoft\Windows\Defender", "MSFT_MpPreference", null);
                    var inp = cls.GetMethodParameters("Set");
                    inp["DisableRealtimeMonitoring"] = false;
                    cls.InvokeMethod("Set", inp, null);
                }
                catch (Exception ex) { ctx.Out("  " + ex.Message); }
                Thread.Sleep(2000);
                if (DefenderStatus()?.Bool("RealTimeProtectionEnabled") == true) return (true, L.T("Protection en temps réel activée."));
                Proc.Open("windowsdefender://threat/");
                return (false, L.T("Windows a refusé (protection contre les falsifications ou autre antivirus). Activez « Protection en temps réel » dans la fenêtre Sécurité Windows qui vient de s'ouvrir."));
            }
        });

        Add(new FixDef
        {
            Id = "defsig", Title = L.T("Mettre à jour les définitions de Microsoft Defender"), Minutes = 2, Tool = true,
            Actions = [L.T("MpCmdRun.exe -SignatureUpdate : télécharge les dernières définitions de virus depuis Microsoft")],
            Run = (ctx, _) =>
            {
                var mp = MpCmdRun() ?? throw new InvalidOperationException(L.T("Microsoft Defender n'est pas installé."));
                ctx.Set(L.T("Mise à jour des définitions de virus..."));
                var r = Proc.Run(ctx, mp, "-SignatureUpdate");
                return (r.Code == 0, r.Code == 0 ? L.F("Définitions à jour ({0}).", DefenderStatus()?.Str("AntivirusSignatureVersion")) : L.F("Échec (code {0}).", r.Code));
            }
        });

        Add(new FixDef
        {
            Id = "defscan", Title = L.T("Analyse rapide antivirus (Microsoft Defender)"), Minutes = 10, Tool = true,
            Actions = [L.T("MpCmdRun.exe -Scan -ScanType 1 : analyse rapide des emplacements sensibles (5 à 15 minutes). Une menace trouvée est traitée par Defender comme d'habitude.")],
            Run = (ctx, _) =>
            {
                var mp = MpCmdRun() ?? throw new InvalidOperationException(L.T("Microsoft Defender n'est pas installé."));
                ctx.Set(L.T("Analyse rapide Microsoft Defender (5 à 15 minutes)..."));
                var r = Proc.Run(ctx, mp, "-Scan -ScanType 1");
                return r.Code switch
                {
                    0 => (true, L.T("Aucune menace détectée.")),
                    2 => (false, L.T("Menace(s) détectée(s) : ouvrez Sécurité Windows > Historique de protection.")),
                    _ => (false, L.F("Analyse terminée avec le code {0}.", r.Code)),
                };
            }
        });

        Add(new FixDef
        {
            Id = "flushdns", Title = L.T("Vider le cache DNS"), Minutes = 1, Tool = true,
            Actions = [L.T("ipconfig /flushdns : efface les adresses Internet mémorisées (sans risque)")],
            Run = (ctx, _) => { var r = Proc.Run(ctx, Proc.Sys("ipconfig.exe"), "/flushdns"); return (r.Code == 0, L.T("Cache DNS vidé.")); }
        });

        Add(new FixDef
        {
            Id = "netreset", Title = L.T("Réinitialiser la configuration réseau"), Minutes = 1, Reboot = true, Tool = true,
            Actions =
            [
                L.T("ipconfig /flushdns : vide le cache DNS"),
                L.T("netsh winsock reset : répare la pile réseau (Winsock)"),
                L.T("netsh int ip reset : remet les réglages TCP/IP par défaut (une adresse IP fixe éventuelle devra être ressaisie)"),
            ],
            Run = (ctx, _) =>
            {
                Proc.Run(ctx, Proc.Sys("ipconfig.exe"), "/flushdns");
                var a = Proc.Run(ctx, Proc.Sys("netsh.exe"), "winsock reset");
                var b = Proc.Run(ctx, Proc.Sys("netsh.exe"), "int ip reset");
                return (a.Code == 0 && b.Code == 0, L.T("Réseau réinitialisé : redémarrez le PC pour terminer."));
            }
        });

        Add(new FixDef
        {
            Id = "timesync", Title = L.T("Synchroniser l'horloge"), Minutes = 1, Tool = true,
            Actions = [L.T("Démarrer le service Temps Windows (W32Time)"), L.T("w32tm /resync /force ; en cas d'échec, utiliser le serveur officiel time.windows.com")],
            Run = (ctx, _) =>
            {
                using (var s = new ServiceController("W32Time"))
                    if (s.StartType == ServiceStartMode.Disabled) Proc.Run(ctx, Proc.Sys("sc.exe"), "config W32Time start= demand");
                StartService("W32Time"); Thread.Sleep(2000);
                var r = Proc.Run(ctx, Proc.Sys("w32tm.exe"), "/resync /force");
                if (r.Code != 0)
                {
                    Proc.Run(ctx, Proc.Sys("w32tm.exe"), "/config /manualpeerlist:time.windows.com,0x9 /syncfromflags:manual /update");
                    Thread.Sleep(2000);
                    r = Proc.Run(ctx, Proc.Sys("w32tm.exe"), "/resync /force");
                }
                return (r.Code == 0, r.Code == 0 ? L.T("Horloge synchronisée.") : L.F("Synchronisation impossible (code {0}).", r.Code));
            }
        });

        Add(new FixDef
        {
            Id = "devices", Title = L.T("Relancer les périphériques en erreur"), Minutes = 1,
            Actions =
            [
                L.T("pnputil /scan-devices : recherche les changements de matériel et réinstalle les pilotes déjà présents dans Windows"),
                L.T("pnputil /restart-device : redémarre chaque périphérique en erreur (l'écran ou le son peuvent se couper une seconde)"),
            ],
            Run = (ctx, data) =>
            {
                ctx.Set(L.T("Recherche des changements de matériel..."));
                Proc.Run(ctx, Proc.Sys("pnputil.exe"), "/scan-devices");
                if (Environment.OSVersion.Version.Build >= 19041)
                    foreach (var id in data) { ctx.Set(L.T("Redémarrage du périphérique : ") + id); Proc.Run(ctx, Proc.Sys("pnputil.exe"), $"/restart-device \"{id}\""); }
                Thread.Sleep(2000);
                var still = Wmi.Query(@"root\cimv2", "SELECT PNPDeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity")
                    .Count(o => data.Contains(o.Str("PNPDeviceID")) && o.Num("ConfigManagerErrorCode") is not (0 or 22));
                return still > 0
                    ? (false, L.F("{0} périphérique(s) toujours en erreur : cherchez un pilote dans l'onglet Mises à jour (Windows Update) ou sur le site du fabricant.", still))
                    : (true, L.T("Périphériques relancés."));
            }
        });

        Add(new FixDef
        {
            Id = "restorepoint", Title = L.T("Créer un point de restauration"), Minutes = 1, Tool = true,
            Actions = [L.T("Activer la protection du système sur le disque Windows si besoin, puis créer un point de restauration")],
            Run = (ctx, data) =>
            {
                ctx.Set(L.T("Création du point de restauration Windows..."));
                const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
                using var k = Registry.LocalMachine.OpenSubKey(key, true);
                var old = k?.GetValue("SystemRestorePointCreationFrequency");
                try
                {
                    // Windows limite à un point par 24 h : la limite est levée le temps de la création.
                    k?.SetValue("SystemRestorePointCreationFrequency", 0, RegistryValueKind.DWord);
                    using var sr = new ManagementClass(@"root\default", "SystemRestore", null);
                    if (!data.Contains("auto")) sr.InvokeMethod("Enable", [SystemDrive + "\\"]);
                    var code = Convert.ToInt32(sr.InvokeMethod("CreateRestorePoint", [L.T("Dashboard PC - avant réparation"), 12, 100]));
                    return code == 0 ? (true, L.T("Point de restauration créé.")) : (false, L.F("Point de restauration impossible (code {0} : protection du système désactivée ?).", code));
                }
                finally
                {
                    if (old != null) k?.SetValue("SystemRestorePointCreationFrequency", old, RegistryValueKind.DWord);
                    else k?.DeleteValue("SystemRestorePointCreationFrequency", false);
                }
            }
        });

        Add(new FixDef
        {
            Id = "spooler", Title = L.T("Débloquer la file d'impression"), Minutes = 1, Tool = true,
            Actions =
            [
                L.T("Arrêter le service Spouleur d'impression"),
                L.T(@"Supprimer les documents bloqués dans C:\Windows\System32\spool\PRINTERS (ils devront être réimprimés)"),
                L.T("Redémarrer le service Spouleur d'impression"),
            ],
            Run = (ctx, _) =>
            {
                StopService("Spooler", ctx);
                var n = 0;
                foreach (var f in Directory.GetFiles(Path.Combine(Environment.SystemDirectory, @"spool\PRINTERS"))) { try { File.Delete(f); n++; } catch { } }
                StartService("Spooler");
                return (true, L.F("{0} fichier(s) d'impression supprimé(s), spouleur redémarré.", n));
            }
        });

        Add(new FixDef
        {
            Id = "wureset", Title = L.T("Réparer Windows Update"), Minutes = 2, Tool = true,
            Actions =
            [
                L.T("Arrêter les services Windows Update, BITS et Services de chiffrement"),
                L.T("Renommer les dossiers SoftwareDistribution et catroot2 en « .old-date » (rien n'est supprimé ; l'historique affiché des mises à jour repart de zéro)"),
                L.T("Redémarrer ces services ; Windows recrée des dossiers propres"),
            ],
            Run = (ctx, _) =>
            {
                string[] svcs = ["wuauserv", "BITS", "CryptSvc"];
                foreach (var s in svcs) { ctx.Set(L.T("Arrêt : ") + s); StopService(s, ctx); }
                Thread.Sleep(2000);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                var msgs = new List<string>();
                foreach (var p in new[] { Path.Combine(Win, "SoftwareDistribution"), Path.Combine(Environment.SystemDirectory, "catroot2") })
                {
                    if (!Directory.Exists(p)) continue;
                    try { Directory.Move(p, p + ".old-" + stamp); msgs.Add(Path.GetFileName(p) + L.T(" renommé")); }
                    catch (Exception ex) { msgs.Add(Path.GetFileName(p) + " : " + ex.Message); }
                }
                foreach (var s in svcs) { ctx.Set(L.T("Démarrage : ") + s); try { StartService(s); } catch { } }
                return (true, string.Join(" ; ", msgs));
            }
        });

        Add(new FixDef
        {
            Id = "explorer", Title = L.T("Redémarrer l'Explorateur Windows"), Minutes = 1, Tool = true,
            Actions = [L.T("Fermer puis relancer explorer.exe (barre des tâches et bureau) : utile si la barre des tâches ou le menu Démarrer ne répondent plus. Les fenêtres de l'Explorateur ouvertes seront fermées.")],
            Run = (_, _) =>
            {
                foreach (var p in Process.GetProcessesByName("explorer")) { try { p.Kill(); } catch { } }
                Thread.Sleep(3000);
                if (Process.GetProcessesByName("explorer").Length == 0) Process.Start(Path.Combine(Win, "explorer.exe"));
                return (true, L.T("Explorateur relancé."));
            }
        });

        Add(new FixDef
        {
            Id = "storereset", Title = L.T("Réinitialiser le cache du Microsoft Store"), Minutes = 1, Tool = true,
            Actions = [L.T("wsreset.exe : vide le cache du Microsoft Store (vos applications et achats ne sont pas touchés). Le Store s'ouvre ensuite.")],
            Run = (ctx, _) => { var r = Proc.Run(ctx, Proc.Sys("wsreset.exe"), "", timeoutMs: 300000); return (r.Code == 0, L.T("Cache du Microsoft Store vidé.")); }
        });

        Add(new FixDef
        {
            Id = "hosts", Title = L.T("Remettre le fichier hosts d'origine"), Minutes = 1,
            Actions = [L.T(@"Sauvegarder C:\Windows\System32\drivers\etc\hosts sous le nom « hosts.sauvegarde-date »"), L.T("Remettre le contenu d'origine de Windows (aucune redirection de site)")],
            Run = (_, _) =>
            {
                var h = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
                var bak = h + ".sauvegarde-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(h, bak, true);
                File.WriteAllText(h, string.Join("\r\n",
                    "# Copyright (c) 1993-2009 Microsoft Corp.", "#",
                    "# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.", "#",
                    "# localhost name resolution is handled within DNS itself.",
                    "#\t127.0.0.1       localhost", "#\t::1             localhost") + "\r\n", System.Text.Encoding.ASCII);
                return (true, L.F("Fichier hosts remis d'origine (sauvegarde : {0}).", bak));
            }
        });

        Add(new FixDef
        {
            Id = "uac", Title = L.T("Réactiver le Contrôle de compte d'utilisateur (UAC)"), Minutes = 1, Reboot = true,
            Actions = [L.T(@"Remettre EnableLUA = 1 dans HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System (réglage par défaut de Windows, redémarrage nécessaire)")],
            Run = (_, _) =>
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", true)!;
                k.SetValue("EnableLUA", 1, RegistryValueKind.DWord);
                return (true, L.T("UAC réactivé : redémarrez le PC."));
            }
        });
    }
}
