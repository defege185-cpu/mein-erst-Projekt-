using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DashboardPC.UI;

/// <summary>Une commande de l'onglet « Terminal CMD ». PostOpen : fichier (rapport) à ouvrir une fois la commande terminée.</summary>
public sealed record CmdDef(string Cat, string Cmd, string Exe, string Args, string Title, string What, string Duration, bool Gui, string? Warning,
    Encoding? Enc = null, string? PostOpen = null, bool Admin = true);

public static class Commands
{
    private static string Sys(string exe) => Path.Combine(Environment.SystemDirectory, exe);
    private static string Report(string name) => Path.Combine(AppLog.DataPath, name);
    private static string SysDrive => Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');

    public static string[] Categories => [L.T("Réparation de Windows"), L.T("Réseau et Internet"), L.T("Disques et nettoyage"), L.T("Informations sur le PC"), L.T("Énergie et batterie")];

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
        var wg = Core.Updates.WingetPath();
        if (wg != null)
            list.Insert(list.FindIndex(x => x.Cmd == "systeminfo"), new(c[3], "winget upgrade", wg, "upgrade --accept-source-agreements --disable-interactivity",
                L.T("Logiciels à mettre à jour"),
                L.T("Liste les logiciels installés pour lesquels une nouvelle version existe (navigateurs, lecteurs, outils...). Lecture seule : pour les installer, utilisez l'onglet Mises à jour."),
                L.T("10 à 60 secondes"), false, null, Encoding.UTF8, Admin: false));
        return list.ToArray();
    }

    /// <summary>CMD normal (sans droits administrateur) : lancé par l'Explorateur, donc non élevé.</summary>
    public static void OpenCmd() => Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), Sys("cmd.exe")) { UseShellExecute = false });

    /// <summary>CMD administrateur (l'application est déjà administrateur), avec éventuellement une commande déjà lancée.</summary>
    public static void OpenCmdAdmin(string? command = null) =>
        Process.Start(new ProcessStartInfo(Sys("cmd.exe"), command == null ? "/k cd /d %USERPROFILE%" : "/k " + command)
        { UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory });
}
