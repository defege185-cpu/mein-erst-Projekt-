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
        AppLog.Write("Réparation : " + f.Title);
        (bool Ok, string Msg) r;
        try { r = f.Run!(ctx, data); }
        catch (Exception ex) { r = (false, ex.Message); }
        AppLog.Write($"  => {(r.Ok ? "OK" : "ÉCHEC")} : {r.Msg}");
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
            new("Fichiers temporaires de votre compte", System.IO.Path.GetTempPath(), 2),
            new("Fichiers temporaires de Windows", System.IO.Path.Combine(Win, "Temp"), 2),
            new("Cache de téléchargement de Windows Update", System.IO.Path.Combine(Win, @"SoftwareDistribution\Download"), 0),
            new("Rapports d'erreurs Windows", System.IO.Path.Combine(pd, @"Microsoft\Windows\WER\ReportArchive"), 0),
            new("Rapports d'erreurs en attente", System.IO.Path.Combine(pd, @"Microsoft\Windows\WER\ReportQueue"), 0),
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
            Id = "dismsfc", Title = "Réparer les fichiers de Windows (DISM + SFC)", Minutes = 40, Tool = true,
            Actions =
            [
                "DISM /Online /Cleanup-Image /RestoreHealth : répare l'image de Windows avec les fichiers officiels de Windows Update (10 à 30 minutes)",
                "sfc /scannow : vérifie et répare les fichiers système protégés (10 à 20 minutes)",
            ],
            Run = (ctx, _) =>
            {
                ctx.Set("DISM : réparation de l'image Windows (10 à 30 minutes)...");
                var a = Proc.Run(ctx, Proc.Sys("dism.exe"), "/Online /Cleanup-Image /RestoreHealth /NoRestart");
                ctx.Set("SFC : vérification des fichiers système (10 à 20 minutes)...");
                var b = Proc.Run(ctx, Proc.Sys("sfc.exe"), "/scannow", System.Text.Encoding.Unicode);
                var msg = $"DISM : {(a.Code == 0 ? "réussi" : "code " + a.Code)} ; SFC : {(b.Last != "" ? b.Last : "code " + b.Code)}";
                return (a.Code == 0, msg + @" (détails : C:\Windows\Logs\CBS\CBS.log)");
            }
        });

        Add(new FixDef
        {
            Id = "cleanup", Title = "Nettoyer les fichiers inutiles", Minutes = 3, Tool = true, Irreversible = true,
            Actions =
            [
                "Supprimer les fichiers temporaires de plus de 2 jours (votre compte et Windows)",
                "Vider la corbeille de tous les disques",
                "Vider le cache de téléchargement de Windows Update (les mises à jour installées ne sont pas touchées)",
                "Supprimer les anciens rapports d'erreurs de Windows",
            ],
            Run = (ctx, _) =>
            {
                long freed = 0;
                foreach (var loc in JunkLocations())
                {
                    ctx.Set("Nettoyage : " + loc.Name);
                    long f;
                    if (loc.Path.Contains("SoftwareDistribution", StringComparison.OrdinalIgnoreCase))
                    {
                        var was = ServiceRunning("wuauserv");
                        StopService("wuauserv", ctx);
                        f = RemoveOldFiles(loc.Path, 0);
                        if (was) { try { StartService("wuauserv"); } catch { } }
                    }
                    else f = RemoveOldFiles(loc.Path, loc.Age);
                    ctx.Out($"  {loc.Name} : {Fmt.Size(f)} libérés");
                    freed += f;
                }
                ctx.Set("Nettoyage : corbeille");
                var rb = Native.RecycleBinSize();
                if (rb > 0 && Native.EmptyRecycleBin()) { freed += rb; ctx.Out($"  Corbeille : {Fmt.Size(rb)} libérés"); }
                return (true, $"{Fmt.Size(freed)} libérés.");
            }
        });

        Add(new FixDef { Id = "restart", Title = "Redémarrer l'ordinateur", Ui = UiKind.Restart });
        Add(new FixDef { Id = "backup", Title = "Ouvrir la sauvegarde Windows", Ui = UiKind.Open, Target = "ms-settings:backup" });
        Add(new FixDef { Id = "opensecurity", Title = "Ouvrir Sécurité Windows", Ui = UiKind.Open, Target = "windowsdefender:" });
        Add(new FixDef { Id = "gotoupdates", Title = "Voir les mises à jour", Ui = UiKind.Tab, Target = "2" });
        Add(new FixDef { Id = "netsettings", Title = "Ouvrir les paramètres réseau", Ui = UiKind.Open, Target = "ms-settings:network-status" });
        Add(new FixDef { Id = "devmgmt", Title = "Ouvrir le Gestionnaire de périphériques", Ui = UiKind.Open, Target = "devmgmt.msc" });
        Add(new FixDef { Id = "memtest", Title = "Tester la mémoire (Diagnostic de la mémoire Windows)", Ui = UiKind.Open, Target = "mdsched.exe" });
        Add(new FixDef { Id = "startupapps", Title = "Gérer les applications au démarrage", Ui = UiKind.Open, Target = "ms-settings:startupapps" });
        Add(new FixDef { Id = "taskmgr", Title = "Ouvrir le Gestionnaire des tâches", Ui = UiKind.Open, Target = "taskmgr.exe" });
        Add(new FixDef { Id = "storage", Title = "Ouvrir les paramètres de stockage", Ui = UiKind.Open, Target = "ms-settings:storagesense" });

        Add(new FixDef
        {
            Id = "chkdsk", Title = "Réparer le système de fichiers (chkdsk)", Minutes = 1, Reboot = true,
            Actions = ["Marquer le(s) disque(s) concerné(s) pour une vérification complète chkdsk au prochain redémarrage (fsutil dirty set)"],
            Run = (ctx, data) =>
            {
                var letters = data.Length > 0 ? data : [SystemDrive.Substring(0, 1)];
                var msgs = new List<string>(); var ok = true;
                foreach (var l in letters)
                {
                    var r = Proc.Run(ctx, Proc.Sys("fsutil.exe"), $"dirty set {l}:");
                    if (r.Code == 0) msgs.Add($"{l}: vérifié au prochain redémarrage"); else { ok = false; msgs.Add($"{l}: échec (code {r.Code})"); }
                }
                return (ok, string.Join(" ; ", msgs));
            }
        });

        Add(new FixDef
        {
            Id = "services", Title = "Redémarrer les services Windows arrêtés", Minutes = 1,
            Actions =
            [
                "Démarrer les services essentiels arrêtés listés dans le problème",
                "Si un service est « Désactivé », remettre son démarrage d'origine (Automatique, ou Manuel pour Windows Update et BITS)",
            ],
            Run = (ctx, data) =>
            {
                string[] manual = ["wuauserv", "BITS", "W32Time"];
                var msgs = new List<string>(); var ok = true;
                foreach (var n in data)
                {
                    ctx.Set("Service : " + n);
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
            Id = "firewall", Title = "Réactiver le pare-feu Windows", Minutes = 1,
            Actions = ["netsh advfirewall set allprofiles state on : active le pare-feu Windows Defender pour les réseaux privés, publics et de domaine"],
            Run = (ctx, _) =>
            {
                var r = Proc.Run(ctx, Proc.Sys("netsh.exe"), "advfirewall set allprofiles state on");
                return (r.Code == 0, r.Code == 0 ? "Pare-feu activé sur tous les profils." : "Échec : " + r.Last);
            }
        });

        Add(new FixDef
        {
            Id = "defrtp", Title = "Réactiver la protection en temps réel de Microsoft Defender", Minutes = 1,
            Actions = ["Remettre « Protection en temps réel » à Activé (API officielle de Defender) ; si Windows refuse, Sécurité Windows s'ouvre pour l'activer vous-même"],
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
                if (DefenderStatus()?.Bool("RealTimeProtectionEnabled") == true) return (true, "Protection en temps réel activée.");
                Proc.Open("windowsdefender://threat/");
                return (false, "Windows a refusé (protection contre les falsifications ou autre antivirus). Activez « Protection en temps réel » dans la fenêtre Sécurité Windows qui vient de s'ouvrir.");
            }
        });

        Add(new FixDef
        {
            Id = "defsig", Title = "Mettre à jour les définitions de Microsoft Defender", Minutes = 2, Tool = true,
            Actions = ["MpCmdRun.exe -SignatureUpdate : télécharge les dernières définitions de virus depuis Microsoft"],
            Run = (ctx, _) =>
            {
                var mp = MpCmdRun() ?? throw new InvalidOperationException("Microsoft Defender n'est pas installé.");
                ctx.Set("Mise à jour des définitions de virus...");
                var r = Proc.Run(ctx, mp, "-SignatureUpdate");
                return (r.Code == 0, r.Code == 0 ? $"Définitions à jour ({DefenderStatus()?.Str("AntivirusSignatureVersion")})." : $"Échec (code {r.Code}).");
            }
        });

        Add(new FixDef
        {
            Id = "defscan", Title = "Analyse rapide antivirus (Microsoft Defender)", Minutes = 10, Tool = true,
            Actions = ["MpCmdRun.exe -Scan -ScanType 1 : analyse rapide des emplacements sensibles (5 à 15 minutes). Une menace trouvée est traitée par Defender comme d'habitude."],
            Run = (ctx, _) =>
            {
                var mp = MpCmdRun() ?? throw new InvalidOperationException("Microsoft Defender n'est pas installé.");
                ctx.Set("Analyse rapide Microsoft Defender (5 à 15 minutes)...");
                var r = Proc.Run(ctx, mp, "-Scan -ScanType 1");
                return r.Code switch
                {
                    0 => (true, "Aucune menace détectée."),
                    2 => (false, "Menace(s) détectée(s) : ouvrez Sécurité Windows > Historique de protection."),
                    _ => (false, $"Analyse terminée avec le code {r.Code}."),
                };
            }
        });

        Add(new FixDef
        {
            Id = "flushdns", Title = "Vider le cache DNS", Minutes = 1, Tool = true,
            Actions = ["ipconfig /flushdns : efface les adresses Internet mémorisées (sans risque)"],
            Run = (ctx, _) => { var r = Proc.Run(ctx, Proc.Sys("ipconfig.exe"), "/flushdns"); return (r.Code == 0, "Cache DNS vidé."); }
        });

        Add(new FixDef
        {
            Id = "netreset", Title = "Réinitialiser la configuration réseau", Minutes = 1, Reboot = true, Tool = true,
            Actions =
            [
                "ipconfig /flushdns : vide le cache DNS",
                "netsh winsock reset : répare la pile réseau (Winsock)",
                "netsh int ip reset : remet les réglages TCP/IP par défaut (une adresse IP fixe éventuelle devra être ressaisie)",
            ],
            Run = (ctx, _) =>
            {
                Proc.Run(ctx, Proc.Sys("ipconfig.exe"), "/flushdns");
                var a = Proc.Run(ctx, Proc.Sys("netsh.exe"), "winsock reset");
                var b = Proc.Run(ctx, Proc.Sys("netsh.exe"), "int ip reset");
                return (a.Code == 0 && b.Code == 0, "Réseau réinitialisé : redémarrez le PC pour terminer.");
            }
        });

        Add(new FixDef
        {
            Id = "timesync", Title = "Synchroniser l'horloge", Minutes = 1, Tool = true,
            Actions = ["Démarrer le service Temps Windows (W32Time)", "w32tm /resync /force ; en cas d'échec, utiliser le serveur officiel time.windows.com"],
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
                return (r.Code == 0, r.Code == 0 ? "Horloge synchronisée." : $"Synchronisation impossible (code {r.Code}).");
            }
        });

        Add(new FixDef
        {
            Id = "devices", Title = "Relancer les périphériques en erreur", Minutes = 1,
            Actions =
            [
                "pnputil /scan-devices : recherche les changements de matériel et réinstalle les pilotes déjà présents dans Windows",
                "pnputil /restart-device : redémarre chaque périphérique en erreur (l'écran ou le son peuvent se couper une seconde)",
            ],
            Run = (ctx, data) =>
            {
                ctx.Set("Recherche des changements de matériel...");
                Proc.Run(ctx, Proc.Sys("pnputil.exe"), "/scan-devices");
                if (Environment.OSVersion.Version.Build >= 19041)
                    foreach (var id in data) { ctx.Set("Redémarrage du périphérique : " + id); Proc.Run(ctx, Proc.Sys("pnputil.exe"), $"/restart-device \"{id}\""); }
                Thread.Sleep(2000);
                var still = Wmi.Query(@"root\cimv2", "SELECT PNPDeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity")
                    .Count(o => data.Contains(o.Str("PNPDeviceID")) && o.Num("ConfigManagerErrorCode") is not (0 or 22));
                return still > 0
                    ? (false, $"{still} périphérique(s) toujours en erreur : cherchez un pilote dans l'onglet Mises à jour (Windows Update) ou sur le site du fabricant.")
                    : (true, "Périphériques relancés.");
            }
        });

        Add(new FixDef
        {
            Id = "restorepoint", Title = "Créer un point de restauration", Minutes = 1, Tool = true,
            Actions = ["Activer la protection du système sur le disque Windows si besoin, puis créer un point de restauration"],
            Run = (ctx, data) =>
            {
                ctx.Set("Création du point de restauration Windows...");
                const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
                using var k = Registry.LocalMachine.OpenSubKey(key, true);
                var old = k?.GetValue("SystemRestorePointCreationFrequency");
                try
                {
                    // Windows limite à un point par 24 h : la limite est levée le temps de la création.
                    k?.SetValue("SystemRestorePointCreationFrequency", 0, RegistryValueKind.DWord);
                    using var sr = new ManagementClass(@"root\default", "SystemRestore", null);
                    if (!data.Contains("auto")) sr.InvokeMethod("Enable", [SystemDrive + "\\"]);
                    var code = Convert.ToInt32(sr.InvokeMethod("CreateRestorePoint", ["Dashboard PC - avant réparation", 12, 100]));
                    return code == 0 ? (true, "Point de restauration créé.") : (false, $"Point de restauration impossible (code {code} : protection du système désactivée ?).");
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
            Id = "spooler", Title = "Débloquer la file d'impression", Minutes = 1, Tool = true,
            Actions =
            [
                "Arrêter le service Spouleur d'impression",
                @"Supprimer les documents bloqués dans C:\Windows\System32\spool\PRINTERS (ils devront être réimprimés)",
                "Redémarrer le service Spouleur d'impression",
            ],
            Run = (ctx, _) =>
            {
                StopService("Spooler", ctx);
                var n = 0;
                foreach (var f in Directory.GetFiles(Path.Combine(Environment.SystemDirectory, @"spool\PRINTERS"))) { try { File.Delete(f); n++; } catch { } }
                StartService("Spooler");
                return (true, $"{n} fichier(s) d'impression supprimé(s), spouleur redémarré.");
            }
        });

        Add(new FixDef
        {
            Id = "wureset", Title = "Réparer Windows Update", Minutes = 2, Tool = true,
            Actions =
            [
                "Arrêter les services Windows Update, BITS et Services de chiffrement",
                "Renommer les dossiers SoftwareDistribution et catroot2 en « .old-date » (rien n'est supprimé ; l'historique affiché des mises à jour repart de zéro)",
                "Redémarrer ces services ; Windows recrée des dossiers propres",
            ],
            Run = (ctx, _) =>
            {
                string[] svcs = ["wuauserv", "BITS", "CryptSvc"];
                foreach (var s in svcs) { ctx.Set("Arrêt : " + s); StopService(s, ctx); }
                Thread.Sleep(2000);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                var msgs = new List<string>();
                foreach (var p in new[] { Path.Combine(Win, "SoftwareDistribution"), Path.Combine(Environment.SystemDirectory, "catroot2") })
                {
                    if (!Directory.Exists(p)) continue;
                    try { Directory.Move(p, p + ".old-" + stamp); msgs.Add(Path.GetFileName(p) + " renommé"); }
                    catch (Exception ex) { msgs.Add(Path.GetFileName(p) + " : " + ex.Message); }
                }
                foreach (var s in svcs) { ctx.Set("Démarrage : " + s); try { StartService(s); } catch { } }
                return (true, string.Join(" ; ", msgs));
            }
        });

        Add(new FixDef
        {
            Id = "explorer", Title = "Redémarrer l'Explorateur Windows", Minutes = 1, Tool = true,
            Actions = ["Fermer puis relancer explorer.exe (barre des tâches et bureau) : utile si la barre des tâches ou le menu Démarrer ne répondent plus. Les fenêtres de l'Explorateur ouvertes seront fermées."],
            Run = (_, _) =>
            {
                foreach (var p in Process.GetProcessesByName("explorer")) { try { p.Kill(); } catch { } }
                Thread.Sleep(3000);
                if (Process.GetProcessesByName("explorer").Length == 0) Process.Start(Path.Combine(Win, "explorer.exe"));
                return (true, "Explorateur relancé.");
            }
        });

        Add(new FixDef
        {
            Id = "storereset", Title = "Réinitialiser le cache du Microsoft Store", Minutes = 1, Tool = true,
            Actions = ["wsreset.exe : vide le cache du Microsoft Store (vos applications et achats ne sont pas touchés). Le Store s'ouvre ensuite."],
            Run = (ctx, _) => { var r = Proc.Run(ctx, Proc.Sys("wsreset.exe"), "", timeoutMs: 300000); return (r.Code == 0, "Cache du Microsoft Store vidé."); }
        });

        Add(new FixDef
        {
            Id = "hosts", Title = "Remettre le fichier hosts d'origine", Minutes = 1,
            Actions = [@"Sauvegarder C:\Windows\System32\drivers\etc\hosts sous le nom « hosts.sauvegarde-date »", "Remettre le contenu d'origine de Windows (aucune redirection de site)"],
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
                return (true, $"Fichier hosts remis d'origine (sauvegarde : {bak}).");
            }
        });

        Add(new FixDef
        {
            Id = "uac", Title = "Réactiver le Contrôle de compte d'utilisateur (UAC)", Minutes = 1, Reboot = true,
            Actions = [@"Remettre EnableLUA = 1 dans HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System (réglage par défaut de Windows, redémarrage nécessaire)"],
            Run = (_, _) =>
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", true)!;
                k.SetValue("EnableLUA", 1, RegistryValueKind.DWord);
                return (true, "UAC réactivé : redémarrez le PC.");
            }
        });
    }
}
