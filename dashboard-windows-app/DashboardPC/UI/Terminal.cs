using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DashboardPC.UI;

/// <summary>Une commande de l'onglet « Terminal CMD ».</summary>
public sealed record CmdDef(string Cmd, string Exe, string Args, string Title, string What, string Duration, bool Gui, string? Warning, Encoding? Enc = null);

public static class Commands
{
    private static string Sys(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    public static CmdDef[] All() =>
    [
        new("dism /online /cleanup-image /analyzecomponentstore", Sys("dism.exe"), "/Online /Cleanup-Image /AnalyzeComponentStore",
            L.T("Analyser le magasin de composants (WinSxS)"),
            L.T("Mesure la taille réelle du dossier WinSxS, où Windows garde les composants et leurs anciennes versions, et indique si un nettoyage est recommandé. Lecture seule : rien n'est modifié."),
            L.T("1 à 5 minutes"), false, null),
        new("dism /online /cleanup-image /startcomponentcleanup", Sys("dism.exe"), "/Online /Cleanup-Image /StartComponentCleanup",
            L.T("Nettoyer le magasin de composants"),
            L.T("Supprime les anciennes versions des composants de Windows remplacées par des mises à jour. Libère souvent plusieurs Go."),
            L.T("5 à 30 minutes"), false,
            L.T("Les mises à jour déjà installées ne pourront plus être désinstallées. Cette action ne peut pas être annulée.")),
        new("ipconfig /flushdns", Sys("ipconfig.exe"), "/flushdns",
            L.T("Vider le cache DNS"),
            L.T("Efface la liste des adresses de sites mémorisées par Windows. Utile quand un site ne s'ouvre plus ou après un changement de box. Sans risque."),
            L.T("instantané"), false, null),
        new("sfc /scannow", Sys("sfc.exe"), "/scannow",
            L.T("Vérifier et réparer les fichiers système"),
            L.T("Contrôle tous les fichiers protégés de Windows et remplace ceux qui sont endommagés par la bonne version. À lancer après « dism /restorehealth » si Windows a des bugs inexpliqués."),
            L.T("10 à 20 minutes"), false,
            L.T("Les fichiers système endommagés seront remplacés. Un redémarrage peut être demandé ensuite."), Encoding.Unicode),
        new("cleanmgr", Sys("cleanmgr.exe"), "",
            L.T("Nettoyage de disque"),
            L.T("Ouvre l'outil Nettoyage de disque de Windows : vous choisissez vous-même les fichiers à supprimer (temporaires, corbeille, miniatures...). Le bouton « Nettoyer les fichiers système » y ajoute les anciennes mises à jour."),
            L.T("fenêtre de Windows"), true, null),
        new("perfmon /rel", Sys("perfmon.exe"), "/rel",
            L.T("Moniteur de fiabilité"),
            L.T("Ouvre l'historique de fiabilité de Windows : un graphique jour par jour des plantages, écrans bleus, installations et erreurs, avec le détail de chaque événement. Lecture seule."),
            L.T("fenêtre de Windows"), true, null),
    ];

    /// <summary>CMD normal (sans droits administrateur) : lancé par l'Explorateur, donc non élevé.</summary>
    public static void OpenCmd() => Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), Sys("cmd.exe")) { UseShellExecute = false });

    /// <summary>CMD administrateur (l'application est déjà administrateur), avec éventuellement une commande déjà lancée.</summary>
    public static void OpenCmdAdmin(string? command = null) =>
        Process.Start(new ProcessStartInfo(Sys("cmd.exe"), command == null ? "/k cd /d %USERPROFILE%" : "/k " + command)
        { UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory });
}
