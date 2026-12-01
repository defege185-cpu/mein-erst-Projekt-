using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Management;
using System.Net.NetworkInformation;
using System.ServiceProcess;
using Microsoft.Win32;

namespace DashboardPC.Core;

/// <summary>Vérifications en lecture seule : aucune ne modifie le PC. Le premier élément de Fixes est la réparation recommandée.</summary>
public static class Checks
{
    public static readonly string[] Categories = [L.T("Système"), L.T("Disques"), L.T("Sécurité"), L.T("Réseau"), L.T("Matériel"), L.T("Mises à jour"), L.T("Performances")];

    private static Finding F(Level l, string d, params string[] fixes) => new(l, d, fixes, []);
    private static Finding FD(Level l, string d, string[] data, params string[] fixes) => new(l, d, fixes, data);

    private static bool? _isClient;
    public static bool IsClient
    {
        get
        {
            if (_isClient == null)
            {
                try { _isClient = Wmi.First(@"root\cimv2", "SELECT ProductType FROM Win32_OperatingSystem")?.Num("ProductType") == 1; }
                catch { _isClient = true; }
            }
            return _isClient.Value;
        }
    }

    private static bool KeyExists(string path) { using var k = Registry.LocalMachine.OpenSubKey(path); return k != null; }

    private static int CountEvents(string log, string xpath)
    {
        try
        {
            using var r = new EventLogReader(new EventLogQuery(log, PathType.LogName, xpath));
            int n = 0;
            for (var e = r.ReadEvent(); e != null; e = r.ReadEvent()) { using (e) n++; }
            return n;
        }
        catch (EventLogNotFoundException) { return 0; }
    }

    public static readonly CheckDef[] All =
    [
        new CheckDef { Id = "image", Cat = L.T("Système"), Title = L.T("Intégrité de Windows"), Test = () => Native.CheckImageHealth() switch
        {
            0 => F(Level.Ok, L.T("L'image de Windows est saine (DISM CheckHealth). En cas de bug inexpliqué, l'outil « Réparer les fichiers de Windows » fait une vérification complète.")),
            1 => F(Level.Crit, L.T("Des composants de Windows sont endommagés mais réparables : lancez la réparation DISM + SFC."), "dismsfc"),
            _ => F(Level.Crit, L.T("L'image de Windows est endommagée. Tentez la réparation DISM + SFC ; si elle échoue, utilisez Paramètres > Système > Récupération > « Résoudre les problèmes avec Windows Update »."), "dismsfc"),
        } },

        new CheckDef { Id = "reboot", Cat = L.T("Système"), Title = L.T("Redémarrage en attente"), Test = () =>
        {
            var r = new List<string>();
            if (KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")) r.Add(L.T("composants Windows"));
            if (KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")) r.Add(L.T("Windows Update"));
            var days = (int)TimeSpan.FromMilliseconds(Environment.TickCount64).TotalDays;
            if (r.Count > 0) return F(Level.Warn, L.F("Un redémarrage est nécessaire pour terminer une installation ({0}). Tant qu'il n'est pas fait, d'autres mises à jour ou réparations peuvent échouer.", string.Join(", ", r)), "restart");
            if (days >= 7) return F(Level.Info, L.F("Le PC n'a pas redémarré depuis {0} jours (« Arrêter » ne remet pas Windows à zéro quand le démarrage rapide est actif). Un redémarrage libère la mémoire et termine les mises à jour.", days), "restart");
            return F(Level.Ok, L.F("Aucun redémarrage en attente. Dernier démarrage il y a {0} jour(s).", days));
        } },

        new CheckDef { Id = "space", Cat = L.T("Disques"), Title = L.T("Espace disque"), Test = () =>
        {
            var sys = Fixes.SystemDrive + "\\";
            var level = Level.Ok; var lines = new List<string>();
            foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                double pct = 100.0 * d.AvailableFreeSpace / d.TotalSize;
                lines.Add(L.F("{0} {1:0} % libre ({2} sur {3})", d.Name.TrimEnd('\\'), pct, Fmt.Size(d.AvailableFreeSpace), Fmt.Size(d.TotalSize)));
                if (string.Equals(d.Name, sys, StringComparison.OrdinalIgnoreCase))
                {
                    if (pct < 5 || d.AvailableFreeSpace < 5L << 30) level = Level.Crit;
                    else if ((pct < 12 || d.AvailableFreeSpace < 15L << 30) && level != Level.Crit) level = Level.Warn;
                }
                else if (pct < 5 && level == Level.Ok) level = Level.Info;
            }
            var txt = string.Join(" · ", lines);
            return level switch
            {
                Level.Crit => F(Level.Crit, L.T("Le disque Windows est presque plein : Windows ralentit et les mises à jour échouent. ") + txt, "cleanup", "storage"),
                Level.Warn => F(Level.Warn, L.T("Le disque Windows commence à manquer de place. ") + txt, "cleanup", "storage"),
                Level.Info => F(Level.Info, L.T("Un disque de données est presque plein. ") + txt, "storage"),
                _ => F(Level.Ok, txt),
            };
        } },

        new CheckDef { Id = "junk", Cat = L.T("Disques"), Title = L.T("Fichiers inutiles"), Test = () =>
        {
            long total = 0; var parts = new List<string>();
            foreach (var loc in Fixes.JunkLocations())
            {
                var s = Fixes.FolderSize(loc.Path, loc.Age);
                if (s >= 50L << 20) parts.Add($"{loc.Name} : {Fmt.Size(s)}");
                total += s;
            }
            var rb = Native.RecycleBinSize();
            if (rb >= 50L << 20) parts.Add(L.F("Corbeille : {0}", Fmt.Size(rb)));
            total += rb;
            var detail = L.F("{0} récupérables. {1}", Fmt.Size(total), string.Join(" · ", parts));
            if (total >= 5L << 30) return F(Level.Warn, detail, "cleanup");
            if (total >= 1L << 30) return F(Level.Info, detail, "cleanup");
            return F(Level.Ok, L.F("Peu de fichiers inutiles ({0}).", Fmt.Size(total)));
        } },

        new CheckDef { Id = "diskhealth", Cat = L.T("Disques"), Title = L.T("Santé des disques"), Test = () =>
        {
            const string ns = @"root\Microsoft\Windows\Storage";
            var wear = new Dictionary<string, (double Wear, double Temp)>();
            try { foreach (var c in Wmi.Query(ns, "SELECT DeviceId, Wear, Temperature FROM MSFT_StorageReliabilityCounter")) wear[c.Str("DeviceId")] = (c.Num("Wear"), c.Num("Temperature")); } catch { }
            var level = Level.Ok; var lines = new List<string>();
            foreach (var d in Wmi.Query(ns, "SELECT DeviceId, FriendlyName, HealthStatus, MediaType FROM MSFT_PhysicalDisk"))
            {
                var hs = (int)d.Num("HealthStatus");
                var media = (int)d.Num("MediaType") switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => L.T("disque") };
                var line = $"{d.Str("FriendlyName")} ({media}) : {hs switch { 0 => L.T("bon état"), 1 => L.T("avertissement"), 2 => L.T("défaillant"), _ => L.T("état inconnu") }}";
                if (wear.TryGetValue(d.Str("DeviceId"), out var w))
                {
                    if (w.Wear > 0) { line += L.F(", usure {0:0} %", w.Wear); if (w.Wear >= 90 && level == Level.Ok) level = Level.Warn; }
                    if (w.Temp > 0) line += $", {w.Temp:0} °C";
                }
                if (hs == 2) level = Level.Crit; else if (hs == 1 && level != Level.Crit) level = Level.Warn;
                lines.Add(line);
            }
            var txt = string.Join(" · ", lines);
            if (level == Level.Crit) return F(Level.Crit, L.T("Un disque signale une défaillance : sauvegardez vos fichiers MAINTENANT et prévoyez son remplacement. ") + txt, "backup");
            if (level == Level.Warn) return F(Level.Warn, L.T("Un disque montre des signes d'usure : faites une sauvegarde de vos fichiers. ") + txt, "backup");
            return F(Level.Ok, txt);
        } },

        new CheckDef { Id = "volume", Cat = L.T("Disques"), Title = L.T("Système de fichiers"), Test = () =>
        {
            var bad = new List<string>();
            foreach (var v in Wmi.Query(@"root\Microsoft\Windows\Storage", "SELECT DriveLetter, HealthStatus, DriveType FROM MSFT_Volume WHERE DriveType = 3"))
            {
                var letter = v["DriveLetter"] is { } dl ? Convert.ToChar(dl).ToString() : "";
                if (letter.Trim('\0', ' ').Length == 0) continue;
                if ((int)v.Num("HealthStatus") != 0) bad.Add(letter);
            }
            if (bad.Count > 0) return FD(Level.Warn, L.F("Erreurs du système de fichiers à corriger sur : {0}.", string.Join(", ", bad.Select(b => b + ":"))), bad.ToArray(), "chkdsk");
            return F(Level.Ok, L.T("Aucune erreur signalée sur les disques (NTFS)."));
        } },

        new CheckDef { Id = "services", Cat = L.T("Système"), Title = L.T("Services essentiels de Windows"), Test = () =>
        {
            var expected = new List<(string N, string L)>
            {
                ("Winmgmt", L.T("Infrastructure de gestion Windows")), ("EventLog", L.T("Journal d'événements")), ("Dnscache", L.T("Client DNS")),
                ("Dhcp", L.T("Client DHCP")), ("nsi", L.T("Service Interface Store réseau")), ("mpssvc", L.T("Pare-feu Windows Defender")),
                ("BFE", L.T("Moteur de filtrage de base")), ("CryptSvc", L.T("Services de chiffrement")), ("Schedule", L.T("Planificateur de tâches")),
                ("LanmanWorkstation", L.T("Station de travail")), ("Power", L.T("Alimentation")), ("PlugPlay", L.T("Plug-and-Play")),
                ("ProfSvc", L.T("Service de profil utilisateur")), ("SENS", L.T("Notification d'événements système")),
            };
            if (IsClient) expected.AddRange([("Audiosrv", L.T("Audio Windows")), ("AudioEndpointBuilder", L.T("Générateur de points de terminaison audio")), ("Themes", L.T("Thèmes"))]);
            var bad = new List<string>(); var names = new List<string>();
            var all = ServiceController.GetServices().ToDictionary(s => s.ServiceName, StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var (n, l) in expected)
                {
                    if (!all.TryGetValue(n, out var s) || s.Status == ServiceControllerStatus.Running) continue;
                    bad.Add($"{l} ({(s.StartType == ServiceStartMode.Disabled ? L.T("désactivé") : L.T("arrêté"))})"); names.Add(n);
                }
                foreach (var (n, l) in new[] { ("wuauserv", L.T("Windows Update")), ("BITS", L.T("Service de transfert intelligent (BITS)")) })
                    if (all.TryGetValue(n, out var s) && s.StartType == ServiceStartMode.Disabled) { bad.Add(L.F("{0} (désactivé : plus aucune mise à jour)", l)); names.Add(n); }
            }
            finally { foreach (var s in all.Values) s.Dispose(); }
            if (bad.Count > 0) return FD(Level.Crit, L.F("Service(s) arrêté(s) : {0}.", string.Join(", ", bad)), names.ToArray(), "services");
            return F(Level.Ok, L.F("Les {0} services essentiels vérifiés fonctionnent.", expected.Count + 2));
        } },

        new CheckDef { Id = "firewall", Cat = L.T("Sécurité"), Title = L.T("Pare-feu"), Test = () =>
        {
            var off = new List<string>();
            foreach (var (local, policy, name) in new[] { ("DomainProfile", "DomainProfile", L.T("domaine")), ("StandardProfile", "PrivateProfile", L.T("privé")), ("PublicProfile", "PublicProfile", L.T("public")) })
            {
                object? v;
                using (var p = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\WindowsFirewall\" + policy)) v = p?.GetValue("EnableFirewall");
                if (v == null) using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\" + local)) v = k?.GetValue("EnableFirewall");
                if (v is int i && i == 0) off.Add(name);
            }
            if (off.Count == 0) return F(Level.Ok, L.T("Le pare-feu Windows est actif sur tous les réseaux."));
            List<string> other = [];
            try { other = Wmi.Query(@"root\SecurityCenter2", "SELECT displayName FROM FirewallProduct").Select(o => o.Str("displayName")).ToList(); } catch { }
            if (other.Count > 0) return F(Level.Info, L.F("Pare-feu Windows désactivé ({0}), mais un autre pare-feu est installé : {1}.", string.Join(", ", off), string.Join(", ", other)));
            return F(Level.Crit, L.F("Le pare-feu est DÉSACTIVÉ pour les réseaux : {0}. Votre PC est exposé sur le réseau.", string.Join(", ", off)), "firewall");
        } },

        new CheckDef { Id = "antivirus", Cat = L.T("Sécurité"), Title = L.T("Antivirus"), Test = () =>
        {
            List<ManagementBaseObject> av = [];
            try { av = Wmi.Query(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct"); } catch { }
            string Hex(ManagementBaseObject o) => ((int)o.Num("productState")).ToString("X6");
            var third = av.Where(o => Hex(o).Substring(2, 2) is "10" or "11" && !o.Str("displayName").Contains("Defender")).ToList();
            if (third.Count > 0)
            {
                var old = third.FirstOrDefault(o => Hex(o).Substring(4, 2) != "00");
                if (old != null) return F(Level.Warn, L.F("Antivirus {0} : définitions pas à jour. Ouvrez-le pour le mettre à jour.", old.Str("displayName")), "opensecurity");
                return F(Level.Ok, L.T("Protégé par ") + string.Join(", ", third.Select(o => o.Str("displayName"))) + ".");
            }
            var mp = Fixes.DefenderStatus();
            if (mp == null) return av.Count > 0 ? F(Level.Crit, L.T("Aucun antivirus actif : votre PC n'est pas protégé."), "opensecurity") : F(Level.Na, L.T("État de l'antivirus non disponible sur ce système."));
            if (!mp.Bool("RealTimeProtectionEnabled") || !mp.Bool("AntivirusEnabled"))
                return F(Level.Crit, L.T("La protection en temps réel de Microsoft Defender est DÉSACTIVÉE : votre PC n'est pas protégé."), "defrtp", "opensecurity");
            var age = mp.Num("AntivirusSignatureAge");
            if (age >= 3) return F(Level.Warn, L.F("Les définitions de virus de Microsoft Defender ont {0:0} jours.", age), "defsig");
            var q = mp.Num("QuickScanAge");
            if (q >= 14 && q < 4000) return F(Level.Info, L.F("Microsoft Defender est actif et à jour, mais aucune analyse rapide depuis {0:0} jours.", q), "defscan");
            return F(Level.Ok, L.F("Microsoft Defender actif, définitions à jour ({0}).", mp.Str("AntivirusSignatureVersion")));
        } },

        new CheckDef { Id = "uac", Cat = L.T("Sécurité"), Title = L.T("Contrôle de compte d'utilisateur (UAC)"), Test = () =>
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
            if (k?.GetValue("EnableLUA") is int v && v == 0)
                return F(Level.Warn, L.T("L'UAC est désactivé : n'importe quel programme peut modifier Windows sans vous demander. Les applications du Store peuvent aussi ne plus s'ouvrir."), "uac");
            return F(Level.Ok, L.T("L'UAC est actif : Windows demande votre accord avant les changements importants."));
        } },

        new CheckDef { Id = "hosts", Cat = L.T("Sécurité"), Title = L.T("Fichier hosts (redirections de sites)"), Test = () =>
        {
            var lines = File.ReadAllLines(Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts"))
                .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#') && !System.Text.RegularExpressions.Regex.IsMatch(l, @"^\S+\s+localhost(\s|$)")).ToArray();
            if (lines.Length == 0) return F(Level.Ok, L.T("Aucune redirection de site."));
            var sus = lines.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, "microsoft|windowsupdate|windows\\.com|google|bing|defender|avast|norton|kaspersky|mcafee|bitdefender|eset|malwarebytes", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            var show = string.Join(" | ", lines.Take(4));
            return sus
                ? FD(Level.Warn, L.F("{0} redirection(s), dont certaines bloquent des sites de sécurité ou de mises à jour (signe possible de logiciel malveillant ou d'« activateur ») : {1}", lines.Length, show), lines, "hosts")
                : FD(Level.Info, L.F("{0} redirection(s) ajoutée(s) (souvent un bloqueur de publicités ou un logiciel de développement) : {1}", lines.Length, show), lines, "hosts");
        } },

        new CheckDef { Id = "network", Cat = L.T("Réseau"), Title = L.T("Connexion Internet"), Test = () =>
        {
            var up = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)).ToList();
            if (up.Count == 0) return F(Level.Crit, L.T("Aucune connexion réseau active (câble débranché, Wi-Fi ou mode Avion ?)."), "netsettings", "netreset");
            bool dnsOk = false;
            try { dnsOk = System.Net.Dns.GetHostAddresses("www.msftconnecttest.com").Length > 0; } catch { }
            bool httpOk = false;
            var sw = Stopwatch.StartNew();
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                httpOk = http.GetStringAsync("http://www.msftconnecttest.com/connecttest.txt").GetAwaiter().GetResult().StartsWith("Microsoft Connect Test");
            }
            catch { }
            var ms = sw.ElapsedMilliseconds;
            if (!dnsOk)
            {
                bool ipOk = false;
                try { using var p = new Ping(); ipOk = p.Send("1.1.1.1", 2000).Status == IPStatus.Success; } catch { }
                return ipOk
                    ? F(Level.Warn, L.T("Internet répond, mais les noms de sites ne sont pas trouvés (problème DNS)."), "flushdns", "netreset")
                    : F(Level.Crit, L.T("Pas d'accès à Internet. Vérifiez la box ou le Wi-Fi, puis essayez les réparations réseau."), "flushdns", "netreset", "netsettings");
            }
            if (!httpOk) return F(Level.Warn, L.T("Connecté au réseau, mais le test Internet de Microsoft échoue (portail Wi-Fi à valider, proxy ou pare-feu)."), "flushdns", "netreset");
            if (ms > 2500) return F(Level.Info, L.F("Internet fonctionne mais répond lentement ({0} ms).", ms), "flushdns");
            return F(Level.Ok, L.F("Internet fonctionne (réponse en {0} ms).", ms));
        } },

        new CheckDef { Id = "clock", Cat = L.T("Réseau"), Title = L.T("Heure de Windows"), Test = () =>
        {
            DateTimeOffset? date;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                using var resp = http.Send(new HttpRequestMessage(HttpMethod.Head, "http://www.msftconnecttest.com/connecttest.txt"));
                date = resp.Headers.Date;
            }
            catch { return F(Level.Na, L.T("Impossible de comparer l'heure (pas d'Internet).")); }
            if (date == null) return F(Level.Na, L.T("Impossible de comparer l'heure."));
            var skew = (int)Math.Abs((DateTimeOffset.UtcNow - date.Value).TotalSeconds);
            if (skew > 120) return F(Level.Warn, L.F("L'horloge a {0} minute(s) d'écart : les sites sécurisés, Windows Update et le Store peuvent échouer.", skew / 60), "timesync");
            return F(Level.Ok, L.F("Horloge à l'heure (écart {0} s).", skew));
        } },

        new CheckDef { Id = "devices", Cat = L.T("Matériel"), Title = L.T("Périphériques et pilotes"), Test = () =>
        {
            var codes = new Dictionary<int, string>
            {
                [1] = L.T("mal configuré"), [3] = L.T("pilote endommagé"), [10] = L.T("ne peut pas démarrer"), [12] = L.T("conflit de ressources"), [18] = L.T("à réinstaller"),
                [19] = L.T("configuration endommagée"), [28] = L.T("pilote non installé"), [31] = L.T("ne fonctionne pas correctement"), [39] = L.T("pilote introuvable ou endommagé"),
                [43] = L.T("arrêté après un problème"), [48] = L.T("pilote bloqué"), [52] = L.T("signature du pilote invalide"),
            };
            var bad = Wmi.Query(@"root\cimv2", "SELECT Name, PNPDeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0")
                .Where(o => (int)o.Num("ConfigManagerErrorCode") is not (22 or 24 or 45)).ToList();
            if (bad.Count == 0) return F(Level.Ok, L.T("Tous les périphériques fonctionnent."));
            var list = bad.Take(5).Select(o =>
            {
                var c = (int)o.Num("ConfigManagerErrorCode");
                var n = o.Str("Name"); if (n == "") n = o.Str("PNPDeviceID");
                return $"{n} ({(codes.TryGetValue(c, out var t) ? t : L.T("code ") + c)})";
            });
            return FD(Level.Warn, L.F("{0} périphérique(s) en erreur : {1}. Les pilotes manquants sont souvent proposés dans l'onglet Mises à jour (Windows Update).", bad.Count, string.Join(", ", list)),
                bad.Select(o => o.Str("PNPDeviceID")).ToArray(), "devices", "gotoupdates", "devmgmt");
        } },

        new CheckDef { Id = "crashes", Cat = L.T("Matériel"), Title = L.T("Écrans bleus et arrêts brutaux (14 jours)"), Test = () =>
        {
            const string t = "TimeCreated[timediff(@SystemTime) <= 1209600000]";
            var bsod = CountEvents("System", $"*[System[Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001 and {t}]]");
            var k41 = CountEvents("System", $"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41 and {t}]]");
            var u = CountEvents("System", $"*[System[EventID=6008 and {t}]]");
            var brutal = Math.Max(k41, u);
            if (bsod >= 2) return F(Level.Crit, L.F("{0} écrans bleus en 14 jours. Causes fréquentes : pilote (graphique surtout), mémoire, fichiers Windows endommagés, surchauffe.", bsod), "dismsfc", "gotoupdates", "memtest");
            if (bsod == 1) return F(Level.Warn, L.T("Un écran bleu en 14 jours. S'il se répète, réparez Windows et mettez à jour les pilotes."), "dismsfc", "gotoupdates", "memtest");
            if (brutal >= 3) return F(Level.Warn, L.F("{0} arrêts brutaux en 14 jours (coupure de courant, bouton maintenu, surchauffe ou alimentation fatiguée).", brutal), "dismsfc", "memtest");
            if (brutal >= 1) return F(Level.Info, L.F("{0} arrêt(s) brutal(aux) en 14 jours (coupure de courant ou bouton maintenu ?).", brutal));
            return F(Level.Ok, L.T("Aucun écran bleu ni arrêt brutal."));
        } },

        new CheckDef { Id = "appcrash", Cat = L.T("Performances"), Title = L.T("Logiciels qui plantent (7 jours)"), Test = () =>
        {
            var apps = new List<string>();
            try
            {
                using var r = new EventLogReader(new EventLogQuery("Application", PathType.LogName,
                    "*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[timediff(@SystemTime) <= 604800000]]]"));
                for (var e = r.ReadEvent(); e != null && apps.Count < 500; e = r.ReadEvent())
                    using (e) { try { apps.Add(Convert.ToString(e.Properties[0].Value) ?? "?"); } catch { } }
            }
            catch { }
            if (apps.Count < 5) return F(Level.Ok, L.F("{0} plantage(s) de logiciel en 7 jours.", apps.Count));
            var top = apps.GroupBy(a => a).OrderByDescending(g => g.Count()).Take(3).Select(g => L.F("{0} ({1} fois)", g.Key, g.Count()));
            return F(Level.Info, L.F("{0} plantages en 7 jours, surtout : {1}. Une mise à jour de ces logiciels corrige souvent le problème.", apps.Count, string.Join(", ", top)), "gotoupdates");
        } },

        new CheckDef { Id = "winupdate", Cat = L.T("Mises à jour"), Title = L.T("Windows Update"), Test = () =>
        {
            dynamic au = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.AutoUpdate")!)!;
            DateTime? last = null;
            try { last = (DateTime)au.Results.LastInstallationSuccessDate; } catch { }
            if (last == null || last.Value.Year < 2000) return F(Level.Info, L.T("Date de la dernière mise à jour inconnue. Vérifiez les mises à jour Windows."), "gotoupdates");
            var days = (int)(DateTime.UtcNow - last.Value).TotalDays;
            if (days >= 60) return F(Level.Warn, L.F("Aucune mise à jour Windows installée depuis {0} jours : des failles de sécurité ne sont peut-être pas corrigées.", days), "gotoupdates", "wureset");
            if (days >= 35) return F(Level.Info, L.F("Dernière mise à jour Windows il y a {0} jours.", days), "gotoupdates");
            return F(Level.Ok, L.F("Dernière mise à jour Windows installée il y a {0} jour(s).", days));
        } },

        new CheckDef { Id = "restore", Cat = L.T("Système"), Title = L.T("Points de restauration"), Test = () =>
        {
            if (!IsClient) return F(Level.Na, L.T("Non disponible sur Windows Server."));
            List<ManagementBaseObject> rp;
            try { rp = Wmi.Query(@"root\default", "SELECT CreationTime FROM SystemRestore"); }
            catch (Exception ex) { return F(Level.Na, L.T("Points de restauration non disponibles : ") + ex.Message); }
            if (rp.Count == 0) return F(Level.Warn, L.T("Aucun point de restauration : en cas de problème après une mise à jour ou une installation, impossible de revenir en arrière."), "restorepoint");
            var lastRp = rp.Select(o => ManagementDateTimeConverter.ToDateTime(o.Str("CreationTime"))).Max();
            var days = (int)(DateTime.Now - lastRp).TotalDays;
            if (days > 30) return F(Level.Info, L.F("Dernier point de restauration il y a {0} jours.", days), "restorepoint");
            return F(Level.Ok, L.F("{0} point(s) de restauration, le dernier il y a {1} jour(s).", rp.Count, days));
        } },

        new CheckDef { Id = "spooler", Cat = L.T("Matériel"), Title = L.T("File d'impression"), Test = () =>
        {
            var dir = Path.Combine(Environment.SystemDirectory, @"spool\PRINTERS");
            var old = 0;
            try { old = Directory.GetFiles(dir).Count(f => File.GetLastWriteTime(f) < DateTime.Now.AddHours(-2)); } catch { }
            try
            {
                using var s = new ServiceController("Spooler");
                if (s.Status != ServiceControllerStatus.Running && s.StartType != ServiceStartMode.Disabled)
                    return F(Level.Warn, L.T("Le service d'impression est arrêté : impossible d'imprimer."), "spooler");
            }
            catch { }
            if (old > 0) return F(Level.Warn, L.F("{0} document(s) bloqué(s) dans la file d'impression depuis plus de 2 heures.", old), "spooler");
            return F(Level.Ok, L.T("Aucune impression bloquée."));
        } },

        new CheckDef { Id = "startup", Cat = L.T("Performances"), Title = L.T("Programmes au démarrage"), Test = () =>
        {
            int n = 0;
            var sources = new (RegistryKey Hive, string Run, string Approved)[]
            {
                (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
                (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
                (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32"),
            };
            foreach (var (hive, run, approved) in sources)
            {
                using var k = hive.OpenSubKey(run); if (k == null) continue;
                using var ap = hive.OpenSubKey(approved);
                foreach (var name in k.GetValueNames().Where(v => v != ""))
                {
                    if (ap?.GetValue(name) is byte[] b && b.Length > 0 && (b[0] & 1) == 1) continue;   // désactivé dans le Gestionnaire des tâches
                    n++;
                }
            }
            foreach (var f in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) })
                try { if (f != "") n += Directory.GetFiles(f).Count(x => !x.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)); } catch { }
            if (n >= 15) return F(Level.Info, L.F("{0} programmes se lancent avec Windows : le démarrage est ralenti. Désactivez ceux dont vous n'avez pas besoin tout de suite.", n), "startupapps");
            return F(Level.Ok, L.F("{0} programme(s) au démarrage.", n));
        } },

        new CheckDef { Id = "memory", Cat = L.T("Performances"), Title = L.T("Mémoire vive"), Test = () =>
        {
            var m = Native.Memory();
            double used = 100.0 * (m.ullTotalPhys - m.ullAvailPhys) / m.ullTotalPhys;
            var top = Process.GetProcesses().Select(p => { try { return (p.ProcessName, p.WorkingSet64); } catch { return ("?", 0L); } })
                .OrderByDescending(p => p.Item2).Take(3).Select(p => $"{p.Item1} ({Fmt.Size(p.Item2)})");
            var txt = L.F("{0:0} % utilisés sur {1}. Plus gros consommateurs : {2}.", used, Fmt.Size(m.ullTotalPhys), string.Join(", ", top));
            if (used >= 92) return F(Level.Warn, L.T("Mémoire presque pleine : le PC ralentit. ") + txt, "taskmgr");
            if (m.ullTotalPhys < 7.5 * (1L << 30)) return F(Level.Info, L.T("Peu de mémoire pour Windows 11 (8 Go ou plus conseillés). ") + txt, "taskmgr");
            return F(Level.Ok, txt);
        } },

        new CheckDef { Id = "battery", Cat = L.T("Matériel"), Title = L.T("Batterie"), Test = () =>
        {
            if (Wmi.Query(@"root\cimv2", "SELECT Name FROM Win32_Battery").Count == 0) return F(Level.Na, L.T("Pas de batterie (PC de bureau)."));
            double design = 0, full = 0, cycles = 0;
            try { design = Wmi.First(@"root\wmi", "SELECT DesignedCapacity FROM BatteryStaticData")?.Num("DesignedCapacity") ?? 0; } catch { }
            try { full = Wmi.First(@"root\wmi", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity")?.Num("FullChargedCapacity") ?? 0; } catch { }
            try { cycles = Wmi.First(@"root\wmi", "SELECT CycleCount FROM BatteryCycleCount")?.Num("CycleCount") ?? 0; } catch { }
            if (design <= 0 || full <= 0) return F(Level.Na, L.T("Capacité de la batterie non communiquée."));
            var pct = (int)(100 * full / design);
            var txt = L.F("Capacité : {0} % de la capacité d'origine{1}.", Math.Min(100, pct), (cycles > 0 ? L.F(", {0:0} cycles", cycles) : ""));
            if (pct < 60) return F(Level.Warn, L.F("Batterie très usée. {0} Pensez à la faire remplacer.", txt));
            if (pct < 80) return F(Level.Info, L.F("Batterie un peu usée. {0}", txt));
            return F(Level.Ok, txt);
        } },
    ];

    public static List<CheckResult> RunAll(OpContext? ctx)
    {
        var res = new List<CheckResult>();
        for (int i = 0; i < All.Length; i++)
        {
            var c = All[i];
            ctx?.Set(L.T("Analyse : ") + c.Title, (double)i / All.Length);
            var sw = Stopwatch.StartNew();
            Finding f;
            try { f = c.Test(); }
            catch (Exception ex) { f = new Finding(Level.Na, L.T("Vérification impossible : ") + ex.Message, [], []); }
            AppLog.Write(L.F("     {0} : {1} ({2} ms)", c.Title, f.Level, sw.ElapsedMilliseconds));
            res.Add(new CheckResult { Id = c.Id, Cat = c.Cat, Title = c.Title, Level = f.Level, Detail = f.Detail, Fixes = f.Fixes, Data = f.Data });
        }
        ctx?.Set(L.T("Analyse terminée"), 1);
        return res;
    }

    /// <summary>Score de santé sur 100 : chaque problème retire des points selon sa gravité.</summary>
    public static int Score(IEnumerable<CheckResult> results)
    {
        int s = 100;
        foreach (var r in results) s -= r.Level switch { Level.Crit => 18, Level.Warn => 8, Level.Info => 2, _ => 0 };
        return Math.Clamp(s, 0, 100);
    }

    public static string? Recommended(CheckResult r) => r.Fixes.FirstOrDefault(f => Fixes.All.TryGetValue(f, out var d) && d.Run != null);
}
