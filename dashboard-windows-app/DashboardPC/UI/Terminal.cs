using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DashboardPC.UI;

/// <summary>Une commande de l'onglet « Terminal ». Shell : cmd, ps (PowerShell) ou run (fenêtre Exécuter).
/// PostOpen : fichier (rapport) à ouvrir une fois la commande terminée.</summary>
public sealed record CmdDef(string Cat, string Cmd, string Exe, string Args, string Title, string What, string Duration, bool Gui, string? Warning,
    Encoding? Enc = null, string? PostOpen = null, bool Admin = true, string Shell = "cmd");

public static class Commands
{
    private static string Sys(string exe) => Path.Combine(Environment.SystemDirectory, exe);
    private static string Report(string name) => Path.Combine(AppLog.DataPath, name);
    private static string SysDrive => Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');

    public static string[] Categories => [L.T("Réparation de Windows"), L.T("Réseau et Internet"), L.T("Disques et nettoyage"), L.T("Informations sur le PC"), L.T("Énergie et batterie"),
        L.T("Système et sécurité"), L.T("Programmes"), L.T("Outils d'administration"), L.T("Panneau de configuration"), L.T("Dossiers utiles")];

    private static string PsExe => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    /// <summary>Commande PowerShell passée encodée (aucun souci de guillemets), sortie en UTF-8 sur 150 colonnes.</summary>
    public static string PsArgs(string script, bool noExit = false)
    {
        var full = noExit ? script
            : "[Console]::OutputEncoding = [Text.Encoding]::UTF8; $ProgressPreference = 'SilentlyContinue'; & { " + script + " } | Out-String -Width 150";
        return (noExit ? "-NoExit " : "") + "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
    }
    private static CmdDef Ps(string cat, string script, string title, string what, string duration, string? warning = null, bool admin = true) =>
        new(cat, script, PsExe, PsArgs(script), title, what, duration, false, warning, Encoding.UTF8, Admin: admin, Shell: "ps");
    private static CmdDef Run(string cat, string target, string title, string what) =>
        new(cat, target, target, "", title, what, L.T("fenêtre de Windows"), true, null, Shell: "run");

    public static CmdDef[] All()
    {
        var c = Categories;
        var list = new List<CmdDef>
        {
            // ---------------- Réparation de Windows
            new(c[0], "dism /online /cleanup-image /analyzecomponentstore", Sys("dism.exe"), "/Online /Cleanup-Image /AnalyzeComponentStore",
                L.T("Analyser le magasin de composants (WinSxS)"),
                L.T("Mesure la taille réelle du dossier WinSxS, où Windows garde les composants et leurs anciennes versions, et indique si un nettoyage est recommandé. Lecture seule : rien n'est modifié."),
                L.T("1 à 5 minutes"), false, null),
            new(c[0], "dism /online /cleanup-image /restorehealth", Sys("dism.exe"), "/Online /Cleanup-Image /RestoreHealth",
                L.T("Réparer l'image de Windows"),
                L.T("Compare Windows à la version officielle et télécharge depuis Windows Update les composants endommagés pour les remplacer. À lancer avant « sfc /scannow » quand Windows a des bugs, des mises à jour qui échouent ou des écrans bleus."),
                L.T("10 à 30 minutes"), false, L.T("Les composants endommagés de Windows seront remplacés. Gardez le PC branché et connecté à Internet.")),
            new(c[0], "sfc /scannow", Sys("sfc.exe"), "/scannow",
                L.T("Vérifier et réparer les fichiers système"),
                L.T("Contrôle tous les fichiers protégés de Windows et remplace ceux qui sont endommagés par la bonne version. À lancer après « dism /restorehealth » si Windows a des bugs inexpliqués."),
                L.T("10 à 20 minutes"), false,
                L.T("Les fichiers système endommagés seront remplacés. Un redémarrage peut être demandé ensuite."), Encoding.Unicode),
            new(c[0], $"chkdsk {SysDrive} /scan", Sys("chkdsk.exe"), $"{SysDrive} /scan",
                L.T("Vérifier le disque Windows"),
                L.T("Recherche les erreurs du système de fichiers (NTFS) sans arrêter Windows. Si une erreur est trouvée, chkdsk indique comment la réparer au prochain redémarrage."),
                L.T("2 à 10 minutes"), false, null),
            new(c[0], "dism /online /cleanup-image /startcomponentcleanup", Sys("dism.exe"), "/Online /Cleanup-Image /StartComponentCleanup",
                L.T("Nettoyer le magasin de composants"),
                L.T("Supprime les anciennes versions des composants de Windows remplacées par des mises à jour. Libère souvent plusieurs Go."),
                L.T("5 à 30 minutes"), false,
                L.T("Les mises à jour déjà installées ne pourront plus être désinstallées. Cette action ne peut pas être annulée.")),
            new(c[0], "mdsched", Sys("mdsched.exe"), "",
                L.T("Tester la mémoire vive"),
                L.T("Ouvre le Diagnostic de la mémoire Windows : le PC redémarre et teste la RAM (10 à 20 minutes). Utile en cas d'écrans bleus ou de plantages au hasard."),
                L.T("fenêtre de Windows"), true, null),

            // ---------------- Réseau et Internet
            new(c[1], "ipconfig /flushdns", Sys("ipconfig.exe"), "/flushdns",
                L.T("Vider le cache DNS"),
                L.T("Efface la liste des adresses de sites mémorisées par Windows. Utile quand un site ne s'ouvre plus ou après un changement de box. Sans risque."),
                L.T("instantané"), false, null, Admin: false),
            new(c[1], "ipconfig /all", Sys("ipconfig.exe"), "/all",
                L.T("Voir la configuration réseau"),
                L.T("Affiche pour chaque carte réseau l'adresse IP, la passerelle (la box), les serveurs DNS et l'adresse physique (MAC). Lecture seule."),
                L.T("instantané"), false, null, Admin: false),
            new(c[1], "ping -n 6 8.8.8.8", Sys("ping.exe"), "-n 6 8.8.8.8",
                L.T("Tester la connexion Internet"),
                L.T("Envoie 6 petits messages à un serveur de Google et mesure le temps de réponse (en ms) et les pertes. Moins de 50 ms et 0 % de perte : très bien. Des pertes : souci de Wi-Fi ou de box."),
                L.T("6 secondes"), false, null, Admin: false),
            new(c[1], "netsh wlan show interfaces", Sys("netsh.exe"), "wlan show interfaces",
                L.T("Qualité du Wi-Fi"),
                L.T("Affiche le réseau Wi-Fi connecté, la force du signal (en %), la vitesse de réception et d'envoi, la bande (2,4 / 5 / 6 GHz) et le canal. Un signal sous 60 % explique souvent une connexion lente."),
                L.T("instantané"), false, null, Admin: false),
            new(c[1], "netsh winsock reset", Sys("netsh.exe"), "winsock reset",
                L.T("Réparer la pile réseau (Winsock)"),
                L.T("Remet à zéro le catalogue Winsock que les programmes utilisent pour aller sur Internet. Corrige souvent les connexions cassées après un VPN, un antivirus ou un logiciel malveillant."),
                L.T("instantané"), false, L.T("Un redémarrage du PC est nécessaire ensuite. Certains VPN ou logiciels réseau devront peut-être être réinstallés.")),

            // ---------------- Disques et nettoyage
            new(c[2], "cleanmgr", Sys("cleanmgr.exe"), "",
                L.T("Nettoyage de disque"),
                L.T("Ouvre l'outil Nettoyage de disque de Windows : vous choisissez vous-même les fichiers à supprimer (temporaires, corbeille, miniatures...). Le bouton « Nettoyer les fichiers système » y ajoute les anciennes mises à jour."),
                L.T("fenêtre de Windows"), true, null),
            new(c[2], $"defrag {SysDrive} /O /U", Sys("defrag.exe"), $"{SysDrive} /O /U",
                L.T("Optimiser le disque Windows"),
                L.T("Fait l'optimisation adaptée au disque : « TRIM » pour un SSD (garde de bonnes performances), défragmentation pour un disque dur classique. Windows le fait aussi chaque semaine."),
                L.T("1 à 15 minutes"), false, null),

            // ---------------- Informations sur le PC
            new(c[3], "systeminfo", Sys("systeminfo.exe"), "",
                L.T("Résumé du système"),
                L.T("Affiche la version exacte de Windows, la date d'installation, l'heure du dernier démarrage, le modèle du PC, le BIOS, la mémoire et la liste des mises à jour installées. Lecture seule."),
                L.T("10 à 30 secondes"), false, null, Admin: false),
            new(c[3], "msinfo32", Sys("msinfo32.exe"), "",
                L.T("Informations système (détaillées)"),
                L.T("Ouvre la fiche complète du PC : composants, pilotes, services, programmes au démarrage, erreurs. Pratique pour donner des informations à un dépanneur."),
                L.T("fenêtre de Windows"), true, null),
            new(c[3], "perfmon /rel", Sys("perfmon.exe"), "/rel",
                L.T("Moniteur de fiabilité"),
                L.T("Ouvre l'historique de fiabilité de Windows : un graphique jour par jour des plantages, écrans bleus, installations et erreurs, avec le détail de chaque événement. Lecture seule."),
                L.T("fenêtre de Windows"), true, null),
            new(c[3], "resmon", Sys("resmon.exe"), "",
                L.T("Moniteur de ressources"),
                L.T("Montre en direct quel programme utilise le processeur, la mémoire, le disque et le réseau. Idéal pour trouver ce qui ralentit le PC."),
                L.T("fenêtre de Windows"), true, null),

            // ---------------- Énergie et batterie
            new(c[4], "powercfg /batteryreport", Sys("powercfg.exe"), $"/batteryreport /output \"{Report("rapport-batterie.html")}\"",
                L.T("Rapport de batterie (PC portable)"),
                L.T("Crée une page avec la capacité d'origine de la batterie, sa capacité actuelle (usure), le nombre de cycles et l'autonomie estimée. Le rapport s'ouvre ensuite."),
                L.T("quelques secondes"), false, null, PostOpen: Report("rapport-batterie.html")),
            new(c[4], "powercfg /requests", Sys("powercfg.exe"), "/requests",
                L.T("Pourquoi le PC ne se met pas en veille ?"),
                L.T("Liste les programmes et pilotes qui empêchent en ce moment l'écran de s'éteindre ou le PC de se mettre en veille (vidéo, téléchargement, partage...)."),
                L.T("instantané"), false, null),
            new(c[4], "powercfg /energy", Sys("powercfg.exe"), $"/energy /duration 30 /output \"{Report("rapport-energie.html")}\"",
                L.T("Diagnostic d'énergie"),
                L.T("Observe le PC pendant 30 secondes et crée un rapport des problèmes qui augmentent la consommation ou réduisent l'autonomie (pilotes, périphériques USB, réglages). Laissez le PC au repos pendant l'analyse."),
                L.T("30 secondes"), false, null, PostOpen: Report("rapport-energie.html")),
        };
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        list.AddRange(new CmdDef[]
        {
            new(c[3], $"tree \"{docs}\" /A", Sys("tree.com"), $"\"{docs}\" /A",
                L.T("Arborescence des dossiers"),
                L.T("Dessine l'arbre de tous les dossiers et sous-dossiers de vos Documents. Pratique pour voir comment vos fichiers sont rangés. Lecture seule."),
                L.T("quelques secondes"), false, null, Admin: false),
            new(c[3], "tasklist", Sys("tasklist.exe"), "",
                L.T("Programmes en cours d'exécution"),
                L.T("Liste tous les programmes et processus ouverts avec la mémoire qu'ils utilisent. Lecture seule."),
                L.T("instantané"), false, null, Admin: false),
            new(c[3], "driverquery", Sys("driverquery.exe"), "",
                L.T("Pilotes installés"),
                L.T("Liste les pilotes de périphériques installés, leur type et leur date. Lecture seule."),
                L.T("quelques secondes"), false, null, Admin: false),
            new(c[1], "nslookup www.google.com", Sys("nslookup.exe"), "www.google.com",
                L.T("Tester le DNS"),
                L.T("Demande l'adresse d'un site au serveur DNS : si une adresse revient, la traduction des noms de sites fonctionne. Lecture seule."),
                L.T("instantané"), false, null, Admin: false),
            new(c[1], "tracert -d -h 15 8.8.8.8", Sys("tracert.exe"), "-d -h 15 8.8.8.8",
                L.T("Chemin vers Internet"),
                L.T("Montre chaque étape (box, fournisseur d'accès...) jusqu'à un serveur de Google et le temps de chacune. Permet de voir où la connexion ralentit."),
                L.T("10 à 60 secondes"), false, null, Admin: false),
            new(c[1], "netstat -ano", Sys("netstat.exe"), "-ano",
                L.T("Connexions réseau ouvertes"),
                L.T("Liste les connexions Internet et réseau ouvertes en ce moment, avec le numéro (PID) du programme qui les utilise. Lecture seule."),
                L.T("quelques secondes"), false, null, Admin: false),
            new(c[1], "netsh wlan show profiles", Sys("netsh.exe"), "wlan show profiles",
                L.T("Réseaux Wi-Fi enregistrés"),
                L.T("Liste les réseaux Wi-Fi mémorisés par le PC. Lecture seule."),
                L.T("instantané"), false, null, Admin: false),
            new(c[1], "arp -a", Sys("arp.exe"), "-a",
                L.T("Appareils du réseau local"),
                L.T("Affiche les appareils récemment vus sur votre réseau local (box, téléphones, imprimantes...) avec leur adresse IP et MAC. Lecture seule."),
                L.T("instantané"), false, null, Admin: false),
            new(c[5], "gpupdate /force", Sys("gpupdate.exe"), "/force",
                L.T("Appliquer les stratégies de groupe"),
                L.T("Réapplique immédiatement les réglages de stratégie (entreprise, école ou modifiés dans gpedit). Utile après un changement de réglage qui ne s'applique pas."),
                L.T("10 à 60 secondes"), false, null),
            new(c[5], "w32tm /query /status", Sys("w32tm.exe"), "/query /status",
                L.T("État de la synchronisation de l'heure"),
                L.T("Indique le serveur de temps utilisé et la date de la dernière synchronisation de l'horloge. Lecture seule."),
                L.T("instantané"), false, null),
            new(c[5], "vssadmin list shadows", Sys("vssadmin.exe"), "list shadows",
                L.T("Clichés et points de restauration"),
                L.T("Liste les clichés instantanés (utilisés par les points de restauration et les sauvegardes) et leur date. Lecture seule."),
                L.T("quelques secondes"), false, null),
            new(c[5], "bcdedit /enum", Sys("bcdedit.exe"), "/enum",
                L.T("Configuration du démarrage"),
                L.T("Affiche la configuration de démarrage de Windows (systèmes installés, options). Lecture seule."),
                L.T("instantané"), false, null),
            new(c[5], "shutdown /r /o /t 0", Sys("shutdown.exe"), "/r /o /t 0",
                L.T("Redémarrer vers les options avancées"),
                L.T("Redémarre le PC sur l'écran bleu « Choisir une option » : réparation du démarrage, restauration du système, paramètres du BIOS (UEFI), mode sans échec."),
                L.T("instantané"), false, L.T("Le PC redémarre immédiatement : enregistrez votre travail avant.")),
            new(c[4], "powercfg /list", Sys("powercfg.exe"), "/list",
                L.T("Modes d'alimentation"),
                L.T("Liste les modes d'alimentation du PC ; celui marqué d'une étoile (*) est actif. Lecture seule."),
                L.T("instantané"), false, null, Admin: false),
        });
        var wg = Core.Updates.WingetPath();
        if (wg != null)
            list.Insert(list.FindIndex(x => x.Cmd == "systeminfo"), new(c[3], "winget upgrade", wg, "upgrade --accept-source-agreements --disable-interactivity",
                L.T("Logiciels à mettre à jour"),
                L.T("Liste les logiciels installés pour lesquels une nouvelle version existe (navigateurs, lecteurs, outils...). Lecture seule : pour les installer, utilisez l'onglet Mises à jour."),
                L.T("10 à 60 secondes"), false, null, Encoding.UTF8, Admin: false));
        return list.ToArray();
    }

    /// <summary>Commandes PowerShell utiles au quotidien.</summary>
    public static CmdDef[] PowerShell()
    {
        var c = Categories;
        return
        [
            Ps(c[3], "Get-ComputerInfo -Property OsName, OsVersion, OsBuildNumber, CsManufacturer, CsModel, CsProcessors, CsTotalPhysicalMemory, BiosSMBIOSBIOSVersion, OsInstallDate, OsLastBootUpTime",
                L.T("Fiche du PC"), L.T("Version de Windows, modèle, processeur, mémoire, BIOS, date d'installation et dernier démarrage. Lecture seule."), L.T("5 à 20 secondes"), admin: false),
            Ps(c[3], "Get-Process | Sort-Object CPU -Descending | Select-Object -First 15 Name, Id, @{n='CPU (s)';e={[math]::Round($_.CPU)}}, @{n='Mémoire (Mo)';e={[math]::Round($_.WorkingSet64/1MB)}} | Format-Table -AutoSize",
                L.T("Programmes les plus gourmands"), L.T("Les 15 programmes qui ont utilisé le plus de temps processeur, avec leur mémoire. Lecture seule."), L.T("instantané"), admin: false),
            Ps(c[3], "$b = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime; $u = (Get-Date) - $b; \"Démarré le $b — allumé depuis $($u.Days) j $($u.Hours) h $($u.Minutes) min\"",
                L.T("Depuis quand le PC est allumé"), L.T("Date du dernier démarrage et durée depuis. Après plusieurs jours, un redémarrage termine les mises à jour et libère la mémoire."), L.T("instantané"), admin: false),
            Ps(c[5], "Get-Service | Where-Object Status -eq 'Running' | Sort-Object DisplayName | Format-Table Name, DisplayName -AutoSize",
                L.T("Services en cours d'exécution"), L.T("Liste les services Windows actifs en ce moment. Lecture seule."), L.T("instantané"), admin: false),
            Ps(c[5], "Get-CimInstance Win32_StartupCommand | Select-Object Name, Command, Location | Format-List",
                L.T("Programmes au démarrage (détail)"), L.T("Liste les programmes lancés avec Windows, avec leur commande et leur emplacement (registre ou dossier Démarrage). Lecture seule."), L.T("instantané"), admin: false),
            Ps(c[5], "Get-WinEvent -FilterHashtable @{LogName='System'; Level=1,2; StartTime=(Get-Date).AddDays(-1)} -MaxEvents 25 -ErrorAction SilentlyContinue | Format-Table TimeCreated, ProviderName, Id, Message -Wrap",
                L.T("Erreurs système des dernières 24 h"), L.T("Les erreurs et erreurs critiques enregistrées par Windows depuis hier : utile pour comprendre un plantage. Lecture seule."), L.T("quelques secondes")),
            Ps(c[5], "Get-MpComputerStatus | Select-Object AMRunningMode, AntivirusEnabled, RealTimeProtectionEnabled, AntivirusSignatureLastUpdated, QuickScanEndTime, FullScanEndTime | Format-List",
                L.T("État de Microsoft Defender"), L.T("Protection en temps réel, date des définitions de virus, dernière analyse rapide et complète. Lecture seule."), L.T("instantané")),
            Ps(c[5], "Update-MpSignature; Get-MpComputerStatus | Select-Object AntivirusSignatureVersion, AntivirusSignatureLastUpdated | Format-List",
                L.T("Mettre à jour Defender"), L.T("Télécharge les dernières définitions de virus de Microsoft Defender."), L.T("1 à 2 minutes")),
            Ps(c[5], "Start-MpScan -ScanType QuickScan; 'Analyse rapide terminée.'; Get-MpThreatDetection | Select-Object -First 10 InitialDetectionTime, ThreatID, ActionSuccess | Format-Table",
                L.T("Analyse antivirus rapide"), L.T("Lance une analyse rapide avec Microsoft Defender et affiche les dernières menaces détectées."), L.T("5 à 15 minutes")),
            Ps(c[5], "Get-HotFix | Sort-Object InstalledOn -Descending | Select-Object -First 15 HotFixID, Description, InstalledOn | Format-Table -AutoSize",
                L.T("Dernières mises à jour installées"), L.T("Les 15 dernières mises à jour de Windows installées, avec leur date. Lecture seule."), L.T("quelques secondes"), admin: false),
            Ps(c[0], "Repair-WindowsImage -Online -ScanHealth | Format-List ImageHealthState, RestartNeeded",
                L.T("Analyser l'image de Windows"), L.T("Vérification approfondie de l'image de Windows (sans rien réparer). Si l'état n'est pas « Healthy », lancez la réparation DISM."), L.T("5 à 15 minutes")),
            Ps(c[0], "Get-ComputerRestorePoint | Format-Table SequenceNumber, Description, @{n='Date';e={$_.ConvertToDateTime($_.CreationTime)}} -AutoSize",
                L.T("Points de restauration"), L.T("Liste les points de restauration du système avec leur date. Lecture seule."), L.T("instantané")),
            Ps(c[0], "Checkpoint-Computer -Description 'Dashboard PC - point manuel' -RestorePointType MODIFY_SETTINGS; 'Point de restauration créé.'",
                L.T("Créer un point de restauration"), L.T("Crée un point de restauration du système maintenant (Windows en limite la création à un par 24 h)."), L.T("1 minute"),
                L.T("Le point de restauration utilise un peu d'espace disque.")),
            Ps(c[0], "Get-PnpDevice -PresentOnly | Where-Object Status -ne 'OK' | Format-Table Status, Class, FriendlyName -AutoSize",
                L.T("Périphériques en erreur"), L.T("Liste les périphériques qui ne fonctionnent pas correctement (pilote manquant, erreur...). Lecture seule."), L.T("quelques secondes"), admin: false),
            Ps(c[2], "Get-PhysicalDisk | Format-Table FriendlyName, MediaType, BusType, HealthStatus, @{n='Taille (Go)';e={[math]::Round($_.Size/1GB)}} -AutoSize; Get-PhysicalDisk | Get-StorageReliabilityCounter | Format-Table DeviceId, Temperature, Wear, PowerOnHours, ReadErrorsUncorrected -AutoSize",
                L.T("Santé et température des disques"), L.T("État de chaque disque, température, usure et heures de fonctionnement (données SMART). Lecture seule."), L.T("quelques secondes")),
            Ps(c[2], "Get-Volume | Where-Object DriveLetter | Sort-Object DriveLetter | Format-Table DriveLetter, FileSystemLabel, FileSystem, HealthStatus, @{n='Libre (Go)';e={[math]::Round($_.SizeRemaining/1GB,1)}}, @{n='Taille (Go)';e={[math]::Round($_.Size/1GB,1)}} -AutoSize",
                L.T("Espace libre des lecteurs"), L.T("Espace libre et état de chaque lecteur (C:, D:...). Lecture seule."), L.T("instantané"), admin: false),
            Ps(c[2], "Get-ChildItem $env:USERPROFILE -Recurse -File -ErrorAction SilentlyContinue | Sort-Object Length -Descending | Select-Object -First 20 @{n='Taille (Mo)';e={[math]::Round($_.Length/1MB)}}, FullName | Format-Table -AutoSize -Wrap",
                L.T("Les 20 plus gros fichiers"), L.T("Cherche les 20 fichiers les plus volumineux de votre dossier personnel : pratique pour libérer de la place. Lecture seule."), L.T("1 à 5 minutes"), admin: false),
            Ps(c[2], "Clear-RecycleBin -Force -ErrorAction SilentlyContinue; 'Corbeille vidée.'",
                L.T("Vider la corbeille"), L.T("Vide la corbeille de tous les lecteurs."), L.T("instantané"), L.T("Les fichiers de la corbeille seront supprimés définitivement.")),
            Ps(c[1], "Get-NetAdapter | Sort-Object Status | Format-Table Name, InterfaceDescription, Status, LinkSpeed, MacAddress -AutoSize",
                L.T("Cartes réseau"), L.T("Chaque carte réseau (Ethernet, Wi-Fi...) avec son état et sa vitesse de connexion. Lecture seule."), L.T("instantané"), admin: false),
            Ps(c[1], "Test-NetConnection www.microsoft.com -Port 443 | Format-List ComputerName, RemoteAddress, TcpTestSucceeded, PingSucceeded, PingReplyDetails",
                L.T("Tester l'accès aux sites sécurisés"), L.T("Vérifie qu'une connexion sécurisée (HTTPS, port 443) vers Microsoft fonctionne : utile si les sites ne s'ouvrent pas. Lecture seule."), L.T("5 à 20 secondes"), admin: false),
            Ps(c[1], "Get-NetTCPConnection -State Established -ErrorAction SilentlyContinue | Select-Object RemoteAddress, RemotePort, @{n='Programme';e={(Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).ProcessName}} | Sort-Object Programme | Format-Table -AutoSize",
                L.T("Programmes connectés à Internet"), L.T("Montre quels programmes ont une connexion ouverte en ce moment et vers quelle adresse. Lecture seule."), L.T("quelques secondes")),
            Ps(c[6], "Get-ItemProperty HKLM:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*, HKLM:\\Software\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*, HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\* -ErrorAction SilentlyContinue | Where-Object DisplayName | Sort-Object DisplayName -Unique | Format-Table DisplayName, DisplayVersion, Publisher -AutoSize",
                L.T("Logiciels installés"), L.T("Liste les logiciels installés avec leur version et leur éditeur. Lecture seule."), L.T("quelques secondes"), admin: false),
            Ps(c[6], "Get-AppxPackage | Where-Object { -not $_.IsFramework } | Sort-Object Name | Format-Table Name, Version -AutoSize",
                L.T("Applications du Microsoft Store"), L.T("Liste les applications du Store installées pour votre compte. Lecture seule."), L.T("quelques secondes"), admin: false),
        ];
    }

    /// <summary>Raccourcis de la fenêtre Exécuter (Win+R).</summary>
    public static CmdDef[] RunDialog()
    {
        var c = Categories;
        return
        [
            Run(c[7], "services.msc", L.T("Services"), L.T("Liste tous les services de Windows : les démarrer, les arrêter, changer leur type de démarrage.")),
            Run(c[7], "devmgmt.msc", L.T("Gestionnaire de périphériques"), L.T("Matériel installé et pilotes ; un point d'exclamation signale un problème.")),
            Run(c[7], "diskmgmt.msc", L.T("Gestion des disques"), L.T("Partitions et lecteurs : attribuer une lettre, initialiser un nouveau disque, étendre une partition.")),
            Run(c[7], "eventvwr.msc", L.T("Observateur d'événements"), L.T("Journal détaillé de tout ce qui se passe dans Windows : erreurs, avertissements, démarrages.")),
            Run(c[7], "taskschd.msc", L.T("Planificateur de tâches"), L.T("Tâches lancées automatiquement à heure fixe ou au démarrage (mises à jour, sauvegardes, logiciels).")),
            Run(c[7], "compmgmt.msc", L.T("Gestion de l'ordinateur"), L.T("Regroupe services, disques, utilisateurs, dossiers partagés et journaux en une seule fenêtre.")),
            Run(c[7], "gpedit.msc", L.T("Éditeur de stratégie de groupe"), L.T("Réglages avancés de Windows (éditions Pro, Entreprise et Éducation uniquement).")),
            Run(c[7], "regedit", L.T("Éditeur du Registre"), L.T("Base de réglages de Windows. À manipuler avec prudence : une erreur peut empêcher Windows de démarrer.")),
            Run(c[7], "msconfig", L.T("Configuration du système"), L.T("Options de démarrage : mode sans échec, démarrage minimal pour trouver un logiciel qui pose problème.")),
            Run(c[7], "dxdiag", L.T("Diagnostic DirectX"), L.T("Carte graphique, pilote, son et version de DirectX : utile pour les jeux.")),
            Run(c[7], "winver", L.T("Version de Windows"), L.T("Affiche la version et le numéro de build exacts de Windows.")),
            Run(c[8], "control", L.T("Panneau de configuration"), L.T("L'ancien Panneau de configuration de Windows, encore utile pour certains réglages.")),
            Run(c[8], "appwiz.cpl", L.T("Programmes et fonctionnalités"), L.T("Désinstaller un programme ou activer des fonctionnalités de Windows.")),
            Run(c[8], "ncpa.cpl", L.T("Connexions réseau"), L.T("Cartes réseau : activer, désactiver, régler l'adresse IP et les DNS.")),
            Run(c[8], "sysdm.cpl", L.T("Propriétés système"), L.T("Nom du PC, protection du système (points de restauration), mémoire virtuelle, bureau à distance.")),
            Run(c[8], "powercfg.cpl", L.T("Options d'alimentation"), L.T("Mode d'alimentation, mise en veille, action des boutons d'alimentation.")),
            Run(c[8], "mmsys.cpl", L.T("Son"), L.T("Périphériques de lecture et d'enregistrement, haut-parleurs et micro par défaut.")),
            Run(c[8], "firewall.cpl", L.T("Pare-feu Windows Defender"), L.T("Activer le pare-feu, autoriser une application.")),
            Run(c[8], "inetcpl.cpl", L.T("Options Internet"), L.T("Proxy, sécurité et certificats utilisés par certains programmes.")),
            Run(c[9], "%temp%", L.T("Fichiers temporaires"), L.T("Ouvre le dossier des fichiers temporaires de votre compte (vous pouvez supprimer son contenu).")),
            Run(c[9], "shell:startup", L.T("Dossier Démarrage"), L.T("Les raccourcis placés ici se lancent avec Windows.")),
            Run(c[9], "shell:downloads", L.T("Téléchargements"), L.T("Ouvre le dossier Téléchargements.")),
            Run(c[9], "%appdata%", L.T("Données des applications"), L.T("Dossier où les logiciels gardent leurs réglages (AppData\\Roaming).")),
        ];
    }

    /// <summary>Ouvre une commande de la fenêtre Exécuter (variables comme %temp% développées).</summary>
    public static void RunTarget(string target)
    {
        var t = Environment.ExpandEnvironmentVariables(target);
        if (t.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) Process.Start(new ProcessStartInfo("explorer.exe", t) { UseShellExecute = true });
        else Process.Start(new ProcessStartInfo(t) { UseShellExecute = true });
    }

    /// <summary>Ouvre la vraie fenêtre Exécuter (Win+R).</summary>
    public static void OpenRunDialog()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        shell.FileRun();
    }

    /// <summary>PowerShell administrateur, avec éventuellement une commande déjà lancée.</summary>
    public static void OpenPowerShell(string? script = null) =>
        Process.Start(new ProcessStartInfo(PsExe, script == null ? "-NoExit -NoProfile -Command \"Set-Location $env:USERPROFILE\"" : PsArgs(script, noExit: true))
        { UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory });

    /// <summary>CMD normal (sans droits administrateur) : lancé par l'Explorateur, donc non élevé.</summary>
    public static void OpenCmd() => Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), Sys("cmd.exe")) { UseShellExecute = false });

    /// <summary>CMD administrateur (l'application est déjà administrateur), avec éventuellement une commande déjà lancée.</summary>
    public static void OpenCmdAdmin(string? command = null) =>
        Process.Start(new ProcessStartInfo(Sys("cmd.exe"), command == null ? "/k cd /d %USERPROFILE%" : "/k " + command)
        { UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory });
}
