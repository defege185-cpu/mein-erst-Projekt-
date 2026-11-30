using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows;
using DashboardPC.Core;
using DashboardPC.UI;

namespace DashboardPC;

public static class Program
{
    /// <summary>
    /// DashboardPC.exe                       : ouvre l'application
    /// DashboardPC.exe --data DOSSIER        : dossier du journal et des réglages (tests)
    /// DashboardPC.exe --lang fr|en|de       : langue de l'interface
    /// DashboardPC.exe --capture DOSSIER     : tests : analyse, une capture par onglet, puis fermeture
    /// DashboardPC.exe --selftest FICHIER    : tests : vérifications automatiques sans fenêtre, résultat dans FICHIER
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        AppLog.Init(Arg("--data"));
        L.Init(Arg("--selftest") != null ? "fr" : (Arg("--lang") ?? SavedLanguage()));
        UI.Look.Init(Arg("--selftest") != null ? null : SavedSettings()?.Look);

        var selftest = Arg("--selftest");
        if (selftest != null) return SelfTest(selftest);

        var capture = Arg("--capture");
        using var single = new Mutex(true, @"Global\DashboardPC.App", out var first);
        if (!first && args.Contains("--restart"))
        {
            // changement de langue : attendre que l'ancienne fenêtre soit fermée
            try { first = single.WaitOne(TimeSpan.FromSeconds(15)); } catch (AbandonedMutexException) { first = true; }
        }
        if (!first && capture == null)
        {
            MessageBox.Show(L.T("Le Dashboard PC est déjà ouvert."), "Dashboard PC", MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) =>
        {
            AppLog.Write("Erreur inattendue : " + e.Exception);
            MessageBox.Show(L.T("Erreur inattendue :") + "\n" + e.Exception.Message + "\n\n" + L.T("Journal : ") + Path.Combine(AppLog.DataPath, "journal.log"), "Dashboard PC", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
        try
        {
            var ui = new MainUi(capture);
            return app.Run(ui.Window);
        }
        catch (Exception ex)
        {
            AppLog.Write("Erreur au démarrage : " + ex);
            MessageBox.Show(L.T("Erreur au démarrage :") + "\n" + ex.Message, "Dashboard PC", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private static UI.Settings? SavedSettings()
    {
        try
        {
            var f = Path.Combine(AppLog.DataPath, "parametres.json");
            if (File.Exists(f)) return JsonSerializer.Deserialize<UI.Settings>(File.ReadAllText(f));
        }
        catch { }
        return null;
    }

    /// <summary>Langue choisie dans l'application (parametres.json), sinon celle de Windows.</summary>
    private static string? SavedLanguage() => SavedSettings()?.Lang;

    /// <summary>Tests automatiques (sans fenêtre) : catalogue, score, lecture de winget, analyse complète, réparation sans risque.</summary>
    private static int SelfTest(string outFile)
    {
        var sb = new StringBuilder();
        int fail = 0;
        void Check(string name, Func<bool> body)
        {
            try { if (!body()) throw new Exception("résultat inattendu"); sb.AppendLine("[OK]     " + name); }
            catch (Exception ex) { fail++; sb.AppendLine($"[ÉCHEC]  {name} : {ex.Message}"); }
        }

        Check("Catalogue des vérifications", () => Checks.All.Length >= 20);
        Check("Identifiants uniques", () => Checks.All.Select(c => c.Id).Distinct().Count() == Checks.All.Length && Fixes.All.Count >= 25);
        Check("Catégories valides", () => Checks.All.All(c => Checks.Categories.Contains(c.Cat)));
        Check("Réparations complètes (actions affichées, durée)", () =>
        {
            foreach (var f in Fixes.All.Values)
            {
                if (f.Run == null && f.Ui == UiKind.None) throw new Exception("ni script ni action : " + f.Id);
                if (f.Run != null && (f.Actions.Length == 0 || f.Minutes <= 0)) throw new Exception("actions manquantes : " + f.Id);
            }
            return true;
        });
        Check("Score de santé", () =>
            Checks.Score([]) == 100 &&
            Checks.Score([new CheckResult { Level = Level.Crit }, new CheckResult { Level = Level.Warn }, new CheckResult { Level = Level.Info }]) == 72 &&
            Checks.Score(Enumerable.Range(0, 10).Select(_ => new CheckResult { Level = Level.Crit })) == 0);
        Check("Lecture du tableau winget", () =>
        {
            var r = Updates.ParseWingetTable([
                "   - \r   \\ \r",
                "Nom                       ID                      Version     Disponible  Source",
                "---------------------------------------------------------------------------------",
                "Mozilla Firefox (x64 fr)  Mozilla.Firefox         131.0       132.0.1     winget",
                "7-Zip 23.01 (x64)         7zip.7zip               23.01       24.08       winget",
                "2 mises à niveau disponibles."]);
            return r != null && r.Count == 2 && r[0].Id == "Mozilla.Firefox" && r[1].Available == "24.08" && r[0].Source == "winget"
                && Updates.ParseWingetTable(["Aucune mise à jour disponible."]) == null;
        });
        Check("Traductions anglaise et allemande intégrées", () => L.Load("en").Count > 500 && L.Load("de").Count > 500);
        Check("Tailles lisibles", () => Fmt.Size(1536L << 20) == "1,5 Go" && Fmt.Size(10L << 20) == "10 Mo");

        var sw = Stopwatch.StartNew();
        var results = Checks.RunAll(new OpContext("autotest"));
        sw.Stop();
        foreach (var r in results) sb.AppendLine($"         {r.Level,-5} {r.Cat,-13} {r.Title} : {r.Detail}");
        Check($"Analyse complète en {sw.Elapsed.TotalSeconds:0.0} s", () => results.Count == Checks.All.Length && sw.Elapsed.TotalSeconds < 240);
        Check("Résultats valides", () => results.All(r => r.Detail != "" && r.Fixes.All(Fixes.All.ContainsKey)));
        Check("Aucune vérification en erreur interne", () =>
        {
            var bad = results.Where(r => r.Detail.StartsWith("Vérification impossible")).ToList();
            if (bad.Count > 0) throw new Exception(string.Join(" | ", bad.Select(b => $"{b.Id} : {b.Detail}")));
            return true;
        });
        Check($"Score calculé : {Checks.Score(results)}/100", () => true);
        Check("Réparation : vider le cache DNS", () => Fixes.Invoke(new OpContext("autotest"), "flushdns", []).Ok);
        Check("Mesures en direct", () =>
        {
            using var m = new LiveMonitor();
            Thread.Sleep(3500);
            sb.AppendLine($"         processeur {m.Cpu:0} %, mémoire {m.Ram:0} %, carte graphique {(m.Gpu is double g ? $"{g:0} %" : "n/d")}");
            return m.Ready && m.RamTotal > 0;
        });
        Check("Interface (XAML intégré)", () =>
        {
            using var s = typeof(Program).Assembly.GetManifestResourceStream("MainWindow.xaml");
            return s != null && s.Length > 10000;
        });

        sb.AppendLine(fail == 0 ? "Tous les tests sont passés." : $"{fail} test(s) en échec");
        File.WriteAllText(outFile, sb.ToString(), Encoding.UTF8);
        File.WriteAllText(Path.ChangeExtension(outFile, ".json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return fail == 0 ? 0 : 1;
    }
}
