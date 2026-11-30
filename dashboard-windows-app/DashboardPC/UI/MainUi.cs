using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using DashboardPC.Core;
using Path = System.Windows.Shapes.Path;

namespace DashboardPC.UI;

public sealed class Settings
{
    public bool AutoScan { get; set; } = true;
    public bool AutoPrompt { get; set; } = true;
    public bool RestorePoint { get; set; } = true;
    public bool AutoUpdates { get; set; } = true;
}

public sealed class HistoryPoint
{
    public DateTime Date { get; set; }
    public int Score { get; set; }
    public int Crit { get; set; }
    public int Warn { get; set; }
}

/// <summary>File d'attente : une seule opération à la fois ; les actions demandées passent avant les recherches automatiques.</summary>
internal sealed class OpQueue
{
    private readonly object _l = new();
    private bool _busy;
    private readonly List<(bool Modal, TaskCompletionSource Tcs)> _waiting = new();
    public bool Busy { get { lock (_l) return _busy || _waiting.Count > 0; } }

    public Task Enter(bool modal)
    {
        lock (_l)
        {
            if (!_busy) { _busy = true; return Task.CompletedTask; }
            var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (modal) { int i = _waiting.FindIndex(w => !w.Modal); _waiting.Insert(i < 0 ? _waiting.Count : i, (true, t)); }
            else _waiting.Add((false, t));
            return t.Task;
        }
    }
    public void Exit()
    {
        lock (_l)
        {
            if (_waiting.Count == 0) { _busy = false; return; }
            var n = _waiting[0]; _waiting.RemoveAt(0); n.Tcs.SetResult();
        }
    }
}

public sealed class MainUi
{
    private readonly Window W;
    private readonly string? _captureDir;
    private readonly string _settingsFile, _historyFile;
    private Settings _settings = new();
    private List<HistoryPoint> _history = new();
    private List<CheckResult> _results = new();
    private DateTime? _lastScan;
    private string _lastPrompted = "";
    private readonly List<CheckBox> _fixBoxes = new(), _wgBoxes = new(), _wuBoxes = new();
    private List<WingetPackage>? _wgList;
    private List<WinUpdate>? _wuList;
    private readonly OpQueue _queue = new();
    private readonly HashSet<string> _keys = new();
    private OpContext? _current; private bool _currentModal; private DateTime _currentStart;
    private readonly LiveMonitor _mon = new();
    private long _lastStamp;
    private const int Slots = 60;
    private readonly List<double> _hCpu = new(), _hRam = new(), _hGpu = new(), _hDown = new(), _hUp = new();
    private readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private int _tick;
    private bool _closingAllowed;

    private static readonly Dictionary<Level, (string Fg, string Bg, string Icon)> LevelInfo = new()
    {
        [Level.Crit] = ("#F87171", "#3A1618", "!"),
        [Level.Warn] = ("#FBBF24", "#33290F", "!"),
        [Level.Info] = ("#7FB0FF", "#172440", "i"),
        [Level.Ok] = ("#5BD48A", "#14301F", "✓"),
        [Level.Na] = ("#97A1B3", "#1B2130", "–"),
    };

    public static string Version => typeof(MainUi).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public MainUi(string? captureDir)
    {
        _captureDir = captureDir;
        _settingsFile = System.IO.Path.Combine(AppLog.DataPath, "parametres.json");
        _historyFile = System.IO.Path.Combine(AppLog.DataPath, "historique.json");
        try { if (File.Exists(_settingsFile)) _settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsFile)) ?? new(); } catch { }
        try { if (File.Exists(_historyFile)) _history = JsonSerializer.Deserialize<List<HistoryPoint>>(File.ReadAllText(_historyFile)) ?? new(); } catch { }

        using var xs = typeof(MainUi).Assembly.GetManifestResourceStream("MainWindow.xaml")!;
        W = (Window)XamlReader.Load(xs);
        try { W.Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico")); } catch { }
        Wire();
    }

    public Window Window => W;
    private T C<T>(string name) where T : class => (W.FindName(name) as T) ?? throw new InvalidOperationException("Élément manquant : " + name);

    // ------------------------------------------------------------------ petits outils d'interface
    private static readonly BrushConverter Bc = new();
    private static Brush Br(string hex) => (Brush)Bc.ConvertFromString(hex)!;
    private static Thickness Th(double l, double t, double r, double b) => new(l, t, r, b);

    private static TextBlock Text(string text, string color = "#E6E9EF", double size = 13, bool bold = false, Thickness? margin = null)
    {
        var tb = new TextBlock { Text = text, Foreground = Br(color), FontSize = size, TextWrapping = TextWrapping.Wrap };
        if (bold) tb.FontWeight = FontWeights.SemiBold;
        if (margin != null) tb.Margin = margin.Value;
        return tb;
    }
    private static Border Badge(string text, string fg, string bg) => new()
    {
        Background = Br(bg), CornerRadius = new CornerRadius(6), Padding = Th(8, 2, 8, 2), Margin = Th(0, 0, 6, 0),
        VerticalAlignment = VerticalAlignment.Center, Child = Text(text, fg, 11.5),
    };
    private static Border Card() => new()
    {
        Background = Br("#161A22"), BorderBrush = Br("#242B39"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10), Padding = Th(14, 12, 14, 12), Margin = Th(0, 0, 0, 8),
    };
    private static Grid Bar(double value, double max, string color, double height)
    {
        var g = new Grid { Height = height };
        var v = Math.Clamp(value, 0, max);
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, v), GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, max - v), GridUnitType.Star) });
        var bg = new Border { Background = Br("#232A38"), CornerRadius = new CornerRadius(height / 2) };
        Grid.SetColumnSpan(bg, 2); g.Children.Add(bg);
        if (v > 0) g.Children.Add(new Border { Background = Br(color), CornerRadius = new CornerRadius(height / 2) });
        return g;
    }

    private void Info(string text, MessageBoxImage icon = MessageBoxImage.Information) => MessageBox.Show(W, text, "Dashboard PC", MessageBoxButton.OK, icon);
    private bool Confirm(string text, MessageBoxImage icon = MessageBoxImage.Question) =>
        MessageBox.Show(W, text, "Dashboard PC", MessageBoxButton.YesNo, icon, MessageBoxResult.No) == MessageBoxResult.Yes;
    private static string Bullets(IEnumerable<string> items, int max = 20)
    {
        var l = items.Select(i => "   - " + i).ToList();
        if (l.Count > max) l = l.Take(max - 1).Append($"   ... et {l.Count - max + 1} autre(s)").ToList();
        return string.Join("\n", l);
    }
    private void RequestRestart(string text)
    {
        if (!Confirm(text + "\n\nRedémarrer l'ordinateur maintenant ?\n(Enregistrez d'abord votre travail en cours.)")) return;
        AppLog.Write("Redémarrage demandé.");
        Proc.Run(null, Proc.Sys("shutdown.exe"), "/r /t 5 /c \"Dashboard PC : redémarrage pour terminer les réparations\"");
    }

    // ------------------------------------------------------------------ graphiques
    private void SetRing(Path path, double value, double size, double thick, string? color = null)
    {
        var v = Math.Clamp(value, 0, 100) / 100;
        double r = (size - thick) / 2, c = size / 2;
        if (color != null) path.Stroke = Br(color);
        if (v <= 0.002) { path.Data = null; return; }
        if (v >= 0.999) { path.Data = new EllipseGeometry(new Point(c, c), r, r); return; }
        var a = 2 * Math.PI * v - Math.PI / 2;
        var fig = new PathFigure { StartPoint = new Point(c, c - r), IsClosed = false };
        fig.Segments.Add(new ArcSegment(new Point(c + r * Math.Cos(a), c + r * Math.Sin(a)), new Size(r, r), 0, v > 0.5, SweepDirection.Clockwise, true));
        var g = new PathGeometry(); g.Figures.Add(fig);
        path.Data = g;
    }
    // Trois couleurs : bleu froid (faible), jaune tiède (moyen), rouge chaud (élevé).
    public const string Cold = "#3B82F6", Warm = "#FBBF24", Hot = "#EF4444";
    private static string UsageColor(double v, string normal = Cold) => v >= 85 ? Hot : v >= 60 ? Warm : Cold;
    private static string TempColor(int t, int warm, int hot) => t >= hot ? Hot : t >= warm ? Warm : Cold;
    /// <summary>Seuils de température (tiède, chaud) en °C, par composant.</summary>
    private static (int Warm, int Hot) TempLimits(Part p) => p switch
    {
        Part.Gpu => (70, 83), Part.Disk => (50, 60), Part.Board => (50, 70), _ => (70, 85),
    };
    private static string ScoreColor(int s) => s >= 85 ? "#5BD48A" : s >= 60 ? "#FBBF24" : "#F87171";

    private static void SetLine(Polyline line, IList<double> values, double max, double w, double h, Polygon? fill = null)
    {
        var pc = new PointCollection();
        if (values.Count > 0 && w > 0)
        {
            double step = w / (Slots - 1), x0 = w - (values.Count - 1) * step;
            for (int i = 0; i < values.Count; i++) pc.Add(new Point(x0 + i * step, h - 1 - (h - 2) * Math.Clamp(values[i], 0, max) / max));
            if (fill != null)
            {
                var pg = new PointCollection(pc) { new Point(w, h), new Point(x0, h) };
                fill.Points = pg;
            }
        }
        line.Points = pc;
    }
    private static void Push(List<double> l, double v) { l.Add(v); while (l.Count > Slots) l.RemoveAt(0); }

    // ------------------------------------------------------------------ opérations en arrière-plan
    private async Task<(T? Result, string? Error)> RunOp<T>(string name, bool modal, string key, Func<OpContext, T> work)
    {
        if (key != "" && !_keys.Add(key)) return (default, "déjà en cours");
        try
        {
            if (_queue.Busy)
            {
                AppLog.Write($"En attente : {name}" + (_current != null ? $" (après « {_current.Name} »)" : ""));
                if (modal && _current != null) Info($"« {name} » démarrera dès que « {_current.Name} » sera terminé.");
            }
            await _queue.Enter(modal);
            var ctx = new OpContext(name);
            _current = ctx; _currentModal = modal; _currentStart = DateTime.Now;
            AppLog.Write("Début : " + name);
            if (modal) { C<TextBlock>("TxtBusyTitle").Text = name; C<Grid>("Overlay").Visibility = Visibility.Visible; }
            C<ProgressBar>("PbTask").Visibility = Visibility.Visible;
            try { return (await Task.Run(() => work(ctx)), null); }
            catch (Exception ex) { AppLog.Write("ERREUR : " + ex.Message); return (default, ex.Message); }
            finally
            {
                AppLog.Write($"Fin : {name} ({DateTime.Now - _currentStart:mm\\:ss})");
                _current = null;
                C<Grid>("Overlay").Visibility = Visibility.Collapsed;
                C<ProgressBar>("PbTask").Visibility = Visibility.Collapsed;
                C<TextBlock>("TxtTask").Text = "Prêt.";
                _queue.Exit();
            }
        }
        finally { if (key != "") _keys.Remove(key); }
    }

    private void UpdateOpView()
    {
        var c = _current;
        if (c == null) return;
        var el = DateTime.Now - _currentStart;
        var elTxt = $"{(int)el.TotalMinutes:00}:{el.Seconds:00}";
        var pb = C<ProgressBar>("PbTask");
        if (c.Progress >= 0) { pb.IsIndeterminate = false; pb.Value = 100 * c.Progress; } else pb.IsIndeterminate = true;
        C<TextBlock>("TxtTask").Text = $"{c.Name} - {c.Status}   ({elTxt})";
        if (_currentModal)
        {
            C<TextBlock>("TxtBusy").Text = c.Status;
            var s2 = c.Status2; if (s2.Length > 140) s2 = s2[..137] + "...";
            C<TextBlock>("TxtBusy2").Text = s2;
            C<TextBlock>("TxtBusyTime").Text = $"Temps écoulé : {elTxt}  ·  Ne fermez pas la fenêtre. Les détails sont dans l'onglet Journal.";
        }
        if (c.Name == "Analyse du PC")
        {
            if (c.Progress >= 0) C<ProgressBar>("PbScan").Value = 100 * c.Progress;
            C<TextBlock>("TxtScanStatus").Text = c.Status;
        }
    }

    // ------------------------------------------------------------------ analyse et réparations
    private void UpdateFixCount()
    {
        var n = _fixBoxes.Count(b => b.IsChecked == true);
        var btn = C<Button>("BtnFixSel"); btn.Content = $"Réparer la sélection ({n})"; btn.IsEnabled = n > 0;
    }

    private sealed record FixItem(string Id, string[] Data, string Check, Level Level, bool Recommended);

    private void BuildDiagList()
    {
        var panel = C<StackPanel>("DiagPanel");
        panel.Children.Clear(); _fixBoxes.Clear();
        foreach (var r in _results.OrderBy(r => r.Level).ThenBy(r => r.Cat))
        {
            var li = LevelInfo[r.Level];
            var card = Card();
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var icon = new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Background = Br(li.Bg),
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left,
            };
            var it = Text(li.Icon, li.Fg, 16, true); it.HorizontalAlignment = HorizontalAlignment.Center; it.VerticalAlignment = VerticalAlignment.Center;
            icon.Child = it; grid.Children.Add(icon);

            var sp = new StackPanel(); Grid.SetColumn(sp, 1);
            var head = new WrapPanel();
            var title = Text(r.Title, "#E6E9EF", 14, true, Th(0, 0, 10, 0)); title.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(title);
            head.Children.Add(Badge(Fmt.Label(r.Level), li.Fg, li.Bg));
            head.Children.Add(Badge(r.Cat, "#97A1B3", "#1B2130"));
            sp.Children.Add(head);
            sp.Children.Add(Text(r.Detail, "#AEB6C6", 12.5, false, Th(0, 6, 0, 0)));

            if (r.Level is not (Level.Ok or Level.Na) && r.Fixes.Length > 0)
            {
                var rec = Checks.Recommended(r);
                var fx = new WrapPanel { Margin = Th(0, 6, 0, 0) };
                foreach (var fid in r.Fixes)
                {
                    if (!Fixes.All.TryGetValue(fid, out var f)) continue;
                    if (f.Run != null)
                    {
                        var label = f.Title + (fid == rec ? "  (recommandé)" : "") + (f.Reboot ? "  · redémarrage" : "");
                        var cb = new CheckBox
                        {
                            Content = label, Margin = Th(0, 6, 18, 0), ToolTip = string.Join("\n", f.Actions),
                            Tag = new FixItem(fid, r.Data, r.Title, r.Level, fid == rec),
                        };
                        cb.Click += (_, _) => UpdateFixCount();
                        _fixBoxes.Add(cb); fx.Children.Add(cb);
                    }
                    else
                    {
                        var b = new Button { Content = f.Title, Style = (Style)W.FindResource("Small") };
                        var id = fid;
                        b.Click += (_, _) => UiFix(id);
                        fx.Children.Add(b);
                    }
                }
                sp.Children.Add(fx);
            }
            grid.Children.Add(sp);
            card.Child = grid;
            panel.Children.Add(card);
        }
        UpdateFixCount();
    }

    private void UiFix(string id)
    {
        var f = Fixes.All[id];
        switch (f.Ui)
        {
            case UiKind.Open: Proc.Open(f.Target); break;
            case UiKind.Tab: C<TabControl>("Tabs").SelectedIndex = int.Parse(f.Target); if (id == "gotoupdates") StartUpdateScans(); break;
            case UiKind.Restart: RequestRestart("Un redémarrage termine les installations en attente et libère la mémoire."); break;
        }
    }

    private void BuildTools()
    {
        var panel = C<WrapPanel>("ToolsPanel");
        panel.Children.Clear();
        foreach (var f in Fixes.All.Values.Where(f => f.Tool))
        {
            var sp = new StackPanel();
            sp.Children.Add(Text(f.Title, "#E6E9EF", 13, true));
            sp.Children.Add(Text($"~{f.Minutes} min" + (f.Reboot ? " · redémarrage" : ""), "#97A1B3", 11));
            var b = new Button { Content = sp, Width = 260, Padding = Th(14, 10, 14, 10), ToolTip = string.Join("\n", f.Actions) };
            var id = f.Id;
            b.Click += (_, _) => _ = Repair([new FixItem(id, [], "Boîte à outils", Level.Info, true)], "");
            panel.Children.Add(b);
        }
    }

    /// <summary>Regroupe les réparations, affiche la liste exacte des actions, demande « Oui », puis lance.</summary>
    private async Task Repair(IEnumerable<FixItem> items, string intro)
    {
        var byId = new Dictionary<string, List<string>>();
        foreach (var it in items)
        {
            if (!byId.TryGetValue(it.Id, out var l)) byId[it.Id] = l = new List<string>();
            foreach (var d in it.Data) if (!l.Contains(d)) l.Add(d);
        }
        if (byId.Count == 0) { Info("Aucune réparation n'est cochée."); return; }
        var t = new List<string>();
        if (intro != "") { t.Add(intro); t.Add(""); }
        t.Add("Voici exactement ce qui va être fait :");
        int minutes = 0; bool irrev = false;
        foreach (var (id, data) in byId)
        {
            var f = Fixes.All[id];
            minutes += f.Minutes; irrev |= f.Irreversible;
            t.Add(""); t.Add("■ " + f.Title + (f.Reboot ? "  (redémarrage nécessaire)" : ""));
            foreach (var a in f.Actions) t.Add("     - " + a);
            if (id is "services" or "chkdsk") t.Add("     Concerné : " + string.Join(", ", data));
            if (id == "devices") t.Add($"     {data.Count} périphérique(s) concerné(s)");
        }
        t.Add("");
        var wantRp = C<CheckBox>("ChkRestore").IsChecked == true && Checks.IsClient && !byId.ContainsKey("restorepoint");
        if (wantRp) t.Add("Un point de restauration Windows sera créé d'abord.");
        if (irrev) t.Add("Les fichiers supprimés par le nettoyage ne peuvent pas être récupérés.");
        t.Add($"Durée estimée : jusqu'à {Math.Max(1, minutes)} minute(s). Vous pouvez continuer à utiliser le PC.");
        t.Add(""); t.Add("Lancer ces réparations ?");
        if (!Confirm(string.Join("\n", t), MessageBoxImage.Warning)) { AppLog.Write("Réparation annulée : non confirmée."); return; }

        var list = new List<(string Id, string[] Data)>();
        if (wantRp) list.Add(("restorepoint", ["auto"]));
        list.AddRange(byId.Select(kv => (kv.Key, kv.Value.ToArray())));
        AppLog.Write("Réparations confirmées : " + string.Join(", ", list.Select(l => l.Id)));
        var (res, err) = await RunOp("Réparation en cours", true, "", ctx => list.Select(x => Fixes.Invoke(ctx, x.Id, x.Data)).ToList());
        res ??= new();
        var okN = res.Count(r => r.Ok);
        var summary = $"{okN} réparation(s) réussie(s) sur {res.Count}.\n\n" + string.Join("\n", res.Select(r => $"{(r.Ok ? "✔" : "✖")} {r.Title} : {r.Message}"));
        if (err != null) summary += "\n\nErreur : " + err;
        UpdateDisks();
        if (res.Any(r => r.Reboot)) RequestRestart(summary + "\n\nCertaines réparations se terminent au redémarrage.");
        else Info(summary, okN == res.Count ? MessageBoxImage.Information : MessageBoxImage.Warning);
        _ = StartScan();
    }

    private List<FixItem> ProblemItems() => _results
        .Where(r => r.Level is Level.Crit or Level.Warn)
        .Select(r => (r, f: Checks.Recommended(r)))
        .Where(x => x.f != null)
        .Select(x => new FixItem(x.f!, x.r.Data, x.r.Title, x.r.Level, true)).ToList();

    private void SelectRecommended()
    {
        foreach (var cb in _fixBoxes) { var it = (FixItem)cb.Tag; cb.IsChecked = it.Recommended && it.Level is Level.Crit or Level.Warn; }
        UpdateFixCount();
    }

    private async Task StartScan()
    {
        C<Button>("BtnScan").IsEnabled = false; C<Button>("BtnDashScan").IsEnabled = false;
        C<ProgressBar>("PbScan").Value = 0; C<TextBlock>("TxtScanStatus").Text = "Analyse en cours...";
        var (res, err) = await RunOp("Analyse du PC", false, "scan", ctx => Checks.RunAll(ctx));
        C<Button>("BtnScan").IsEnabled = true; C<Button>("BtnDashScan").IsEnabled = true;
        if (res == null) { C<TextBlock>("TxtScanStatus").Text = err == "déjà en cours" ? "Analyse déjà en cours." : "Analyse impossible : " + err; return; }
        _results = res; _lastScan = DateTime.Now;
        C<ProgressBar>("PbScan").Value = 100;
        C<TextBlock>("TxtScanStatus").Text = $"Analyse terminée à {_lastScan:HH:mm} : {res.Count} point(s) vérifié(s).";
        BuildDiagList(); UpdateScoreView(); AddHistoryPoint();
        var probs = ProblemItems();
        if (probs.Count > 0 && C<CheckBox>("ChkAutoPrompt").IsChecked == true && _captureDir == null)
        {
            var sig = string.Join("|", probs.Select(p => p.Check).OrderBy(x => x));
            if (sig != _lastPrompted)
            {
                _lastPrompted = sig;
                var names = _results.Where(r => r.Level is Level.Crit or Level.Warn).Select(r => $"{r.Title} ({Fmt.Label(r.Level)})").ToList();
                await Repair(probs, $"L'analyse a trouvé {names.Count} problème(s) :\n{Bullets(names, 10)}");
            }
        }
    }

    private void UpdateScoreView()
    {
        var score = Checks.Score(_results);
        var col = ScoreColor(score);
        SetRing(C<Path>("ArcScore"), score, 168, 8, col);
        var ts = C<TextBlock>("TxtScore"); ts.Text = score.ToString(); ts.Foreground = Br(col);
        int nc = _results.Count(r => r.Level == Level.Crit), nw = _results.Count(r => r.Level == Level.Warn),
            ni = _results.Count(r => r.Level == Level.Info), no = _results.Count(r => r.Level == Level.Ok);
        C<TextBlock>("TxtNCrit").Text = $"{nc} critique(s)"; C<TextBlock>("TxtNWarn").Text = $"{nw} à surveiller";
        C<TextBlock>("TxtNInfo").Text = $"{ni} conseil(s)"; C<TextBlock>("TxtNOk").Text = $"{no} OK";
        var lbl = C<TextBlock>("TxtScoreLabel");
        lbl.Text = nc > 0 ? "Des problèmes importants sont à réparer" : nw > 0 ? "Quelques points à surveiller" : ni > 0 ? "Bon état, quelques conseils" : "Excellent état";
        lbl.Foreground = Br(col);
        var top = _results.Where(r => r.Level is Level.Crit or Level.Warn).OrderBy(r => r.Level).Take(3).Select(r => r.Title).ToList();
        C<TextBlock>("TxtScoreDetail").Text = top.Count > 0 ? "À traiter : " + string.Join(", ", top) + "." : "Aucun problème important détecté.";
        C<Button>("BtnDashFix").IsEnabled = ProblemItems().Count > 0;
        C<TextBlock>("TxtLastScan").Text = $"Dernière analyse : {_lastScan:dd/MM/yyyy HH:mm}";
        var hs = C<TextBlock>("TxtHeadScore"); hs.Text = $"Santé : {score}/100"; hs.Foreground = Br(col);

        var cat = C<StackPanel>("CatPanel");
        cat.Children.Clear();
        foreach (var c in Checks.Categories)
        {
            var items = _results.Where(r => r.Cat == c && r.Level != Level.Na).ToList();
            if (items.Count == 0) continue;
            var bad = items.Count(r => r.Level is Level.Crit or Level.Warn);
            var dp = new DockPanel { Margin = Th(0, 0, 0, 2) };
            var cnt = Text(bad > 0 ? $"{bad} problème(s)" : "OK", bad > 0 ? "#FBBF24" : "#5BD48A", 11.5);
            DockPanel.SetDock(cnt, Dock.Right); dp.Children.Add(cnt);
            dp.Children.Add(Text(c, "#C3CAD6", 12.5));
            cat.Children.Add(dp);
            var g = new Grid { Height = 8, Margin = Th(0, 0, 0, 10) };
            int k = 0;
            foreach (var lv in new[] { Level.Ok, Level.Info, Level.Warn, Level.Crit })
            {
                var n = items.Count(r => r.Level == lv);
                if (n == 0) continue;
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(n, GridUnitType.Star) });
                var seg = new Border { Background = Br(LevelInfo[lv].Fg), Margin = Th(0, 0, 2, 0), CornerRadius = new CornerRadius(3), ToolTip = $"{Fmt.Label(lv)} : {n}" };
                Grid.SetColumn(seg, k++); g.Children.Add(seg);
            }
            cat.Children.Add(g);
        }
    }

    private void AddHistoryPoint()
    {
        _history.Add(new HistoryPoint { Date = DateTime.Now, Score = Checks.Score(_results), Crit = _results.Count(r => r.Level == Level.Crit), Warn = _results.Count(r => r.Level == Level.Warn) });
        if (_history.Count > 30) _history = _history.TakeLast(30).ToList();
        if (_captureDir == null) try { File.WriteAllText(_historyFile, JsonSerializer.Serialize(_history)); } catch { }
        UpdateHistoryChart();
    }

    private void UpdateHistoryChart()
    {
        var hp = C<Grid>("HistPanel");
        hp.Children.Clear(); hp.ColumnDefinitions.Clear();
        if (_history.Count == 0) return;
        int slots = Math.Max(12, _history.Count);
        for (int i = 0; i < slots; i++) hp.ColumnDefinitions.Add(new ColumnDefinition());
        int off = slots - _history.Count;
        for (int i = 0; i < _history.Count; i++)
        {
            var h = _history[i];
            var bar = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom, Margin = Th(3, 0, 3, 0), Height = Math.Max(4, 124.0 * h.Score / 100),
                Background = Br(ScoreColor(h.Score)), CornerRadius = new CornerRadius(4, 4, 0, 0), ToolTip = $"{h.Date:dd/MM HH:mm} : {h.Score}/100",
            };
            Grid.SetColumn(bar, off + i); hp.Children.Add(bar);
        }
        C<TextBlock>("TxtHistFirst").Text = $"{_history[0].Date:dd/MM/yyyy}";
        C<TextBlock>("TxtHistLast").Text = $"{_history[^1].Date:dd/MM/yyyy HH:mm} · {_history.Count} analyse(s)";
    }

    // ------------------------------------------------------------------ disques et fiche du PC
    private void UpdateDisks()
    {
        var panel = C<StackPanel>("DiskPanel");
        panel.Children.Clear();
        var sys = Fixes.SystemDrive + "\\";
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            double used = 100.0 * (d.TotalSize - d.AvailableFreeSpace) / d.TotalSize;
            var dp = new DockPanel { Margin = Th(0, 0, 0, 4) };
            var right = Text($"{Fmt.Size(d.AvailableFreeSpace)} libres sur {Fmt.Size(d.TotalSize)}", "#97A1B3", 12);
            DockPanel.SetDock(right, Dock.Right); dp.Children.Add(right);
            var isSys = string.Equals(d.Name, sys, StringComparison.OrdinalIgnoreCase);
            string label = "";
            try { label = d.VolumeLabel; } catch { }
            dp.Children.Add(Text($"{d.Name.TrimEnd('\\')}  {(label != "" ? label : isSys ? "Windows" : "")}", "#E6E9EF", 13, true));
            panel.Children.Add(dp);
            var bar = Bar(used, 100, UsageColor(used, "#3B82F6"), 12); bar.Margin = Th(0, 0, 0, 14); bar.ToolTip = $"{used:0} % utilisés";
            panel.Children.Add(bar);
            if (isSys && _gauges.TryGetValue(Part.Disk, out var gd))
            {
                SetRing(gd.Arc, used, GaugeSize, GaugeThick, UsageColor(used));
                gd.Value.Text = $"{used:0} %";
                gd.Extra.Text = $"Disque {d.Name.TrimEnd('\\')} · {Fmt.Size(d.AvailableFreeSpace)} libres";
            }
        }
    }

    private void AddInfoRow(string key, string value)
    {
        var g = C<Grid>("InfoGrid");
        int row = g.RowDefinitions.Count;
        g.RowDefinitions.Add(new RowDefinition());
        var k = Text(key, "#97A1B3", 12.5, false, Th(0, 0, 16, 7));
        var v = Text(value, "#E6E9EF", 12.5, false, Th(0, 0, 0, 7));
        Grid.SetRow(k, row); Grid.SetRow(v, row); Grid.SetColumn(v, 1);
        g.Children.Add(k); g.Children.Add(v);
    }

    private void BuildInfo()
    {
        try
        {
            using var cv = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var build = Environment.OSVersion.Version.Build;
            var name = Convert.ToString(cv?.GetValue("ProductName")) ?? "Windows";
            if (build >= 22000) name = name.Replace("Windows 10", "Windows 11");
            AddInfoRow("Système", $"{name} {cv?.GetValue("DisplayVersion")} (build {build}.{cv?.GetValue("UBR")})");
        }
        catch { }
        try
        {
            var cpu = Wmi.First(@"root\cimv2", "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
            if (cpu != null) AddInfoRow("Processeur", $"{System.Text.RegularExpressions.Regex.Replace(cpu.Str("Name"), @"\s+", " ").Trim()} · {cpu.Num("NumberOfCores")} cœurs / {cpu.Num("NumberOfLogicalProcessors")} threads");
        }
        catch { }
        AddInfoRow("Mémoire", Fmt.Size(Native.Memory().ullTotalPhys));
        try
        {
            var gpus = Wmi.Query(@"root\cimv2", "SELECT Name FROM Win32_VideoController").Select(o => o.Str("Name"))
                .Where(n => !System.Text.RegularExpressions.Regex.IsMatch(n, "Basic Display|Remote|Mirror|Virtual")).ToList();
            if (gpus.Count > 0) AddInfoRow("Carte graphique", string.Join(" · ", gpus));
            var cs = Wmi.First(@"root\cimv2", "SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            if (cs != null) AddInfoRow("Modèle", $"{cs.Str("Manufacturer")} {cs.Str("Model")}");
        }
        catch { }
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        AddInfoRow("Allumé depuis", $"{up.Days} j {up.Hours} h {up.Minutes} min");
    }

    // ------------------------------------------------------------------ mises à jour
    private void UpdateUpdCounts()
    {
        int n = _wgBoxes.Count(b => b.IsChecked == true), m = _wuBoxes.Count(b => b.IsChecked == true);
        var a = C<Button>("BtnWgUpdate"); a.Content = $"Mettre à jour la sélection ({n})"; a.IsEnabled = n > 0;
        var b = C<Button>("BtnWuInstall"); b.Content = $"Installer la sélection ({m})"; b.IsEnabled = m > 0;
        var s = C<TextBlock>("TxtUpdSoftN"); s.Text = _wgList == null ? "?" : _wgList.Count.ToString();
        var w = C<TextBlock>("TxtUpdWinN"); w.Text = _wuList == null ? "?" : _wuList.Count(u => !u.Optional).ToString();
        foreach (var t in new[] { s, w }) t.Foreground = Br(t.Text == "?" ? "#97A1B3" : t.Text == "0" ? "#5BD48A" : "#FBBF24");
        if (_wgList != null || _wuList != null) C<TextBlock>("TxtUpdState").Text = $"Dernière recherche : {DateTime.Now:HH:mm}";
    }

    private Border UpdateRow(string title, string sub, object tag, List<CheckBox> boxes, IEnumerable<string> badges)
    {
        var card = Card();
        var dp = new DockPanel();
        var cb = new CheckBox { Tag = tag, Margin = Th(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        cb.Click += (_, _) => UpdateUpdCounts();
        boxes.Add(cb); dp.Children.Add(cb);
        var sp = new StackPanel();
        var wp = new WrapPanel();
        var t = Text(title, "#E6E9EF", 13, true, Th(0, 0, 10, 0)); t.VerticalAlignment = VerticalAlignment.Center;
        wp.Children.Add(t);
        foreach (var b in badges.Where(b => b != "")) wp.Children.Add(Badge(b, "#7FB0FF", "#172440"));
        sp.Children.Add(wp);
        sp.Children.Add(Text(sub, "#97A1B3", 12, false, Th(0, 4, 0, 0)));
        dp.Children.Add(sp);
        card.Child = dp;
        return card;
    }

    private void BuildWgList()
    {
        var p = C<StackPanel>("WgPanel"); p.Children.Clear(); _wgBoxes.Clear();
        foreach (var pk in _wgList ?? new())
        {
            p.Children.Add(UpdateRow(pk.Name, $"{pk.Version} → {pk.Available}   ·   {pk.Id}", pk, _wgBoxes, [pk.Source]));
            if (pk.Truncated) { var cb = _wgBoxes[^1]; cb.IsEnabled = false; cb.ToolTip = "Identifiant tronqué par winget : mettez ce logiciel à jour depuis le logiciel lui-même."; }
        }
        UpdateUpdCounts();
    }

    private void BuildWuList()
    {
        var p = C<StackPanel>("WuPanel"); p.Children.Clear(); _wuBoxes.Clear();
        foreach (var u in (_wuList ?? new()).OrderBy(u => u.Optional).ThenBy(u => u.Driver))
        {
            var sub = new List<string>();
            if (u.Kb != "") sub.Add(u.Kb);
            if (u.Size > 0) sub.Add("jusqu'à " + Fmt.Size(u.Size));
            p.Children.Add(UpdateRow(u.Title, string.Join("   ·   ", sub), u, _wuBoxes, [u.Driver ? "Pilote" : "", u.Optional ? "Facultative" : "Importante"]));
        }
        UpdateUpdCounts();
    }

    private async Task StartWingetScan()
    {
        var msg = C<TextBlock>("TxtWgMsg");
        var wg = Updates.WingetPath();
        if (wg == null)
        {
            msg.Text = "winget n'est pas disponible. Installez « Programme d'installation d'application » (App Installer) depuis le Microsoft Store, puis réessayez.";
            msg.Foreground = Br("#FBBF24"); return;
        }
        msg.Text = "Recherche en cours..."; msg.Foreground = Br("#97A1B3");
        var (lines, err) = await RunOp("Recherche des mises à jour des logiciels", false, "wgscan", ctx => Updates.FindWingetUpdates(ctx, wg));
        if (lines == null) { if (err != "déjà en cours") { msg.Text = "Recherche impossible : " + err; msg.Foreground = Br("#F87171"); } return; }
        try { File.WriteAllLines(System.IO.Path.Combine(AppLog.DataPath, "winget-derniere-recherche.txt"), lines, Encoding.UTF8); } catch { }
        var list = Updates.ParseWingetTable(lines);
        if (list == null)
        {
            _wgList = new();
            var last = lines.Select(Proc.Clean).LastOrDefault(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"\w{3}")) ?? "";
            if (last.Length > 200) last = last[..197] + "...";
            msg.Text = "Aucune mise à jour trouvée. " + last; msg.Foreground = Br("#5BD48A");
        }
        else
        {
            _wgList = list;
            msg.Text = list.Count > 0 ? $"{list.Count} mise(s) à jour disponible(s). Cochez celles à installer." : "Tous vos logiciels connus de winget sont à jour.";
            msg.Foreground = Br(list.Count > 0 ? "#FBBF24" : "#5BD48A");
        }
        AppLog.Write($"winget : {_wgList.Count} mise(s) à jour disponible(s).");
        BuildWgList();
    }

    private async Task StartWuScan()
    {
        var msg = C<TextBlock>("TxtWuMsg");
        msg.Text = "Recherche en cours (une à plusieurs minutes)..."; msg.Foreground = Br("#97A1B3");
        var (list, err) = await RunOp("Recherche Windows Update", false, "wuscan", Updates.FindWindowsUpdates);
        if (list == null) { if (err != "déjà en cours") { msg.Text = "Recherche impossible : " + err; msg.Foreground = Br("#F87171"); } return; }
        _wuList = list;
        var imp = list.Count(u => !u.Optional);
        msg.Text = list.Count > 0 ? $"{list.Count} mise(s) à jour, dont {imp} importante(s)." : "Windows est à jour.";
        msg.Foreground = Br(imp > 0 ? "#FBBF24" : "#5BD48A");
        AppLog.Write($"Windows Update : {list.Count} mise(s) à jour disponible(s).");
        BuildWuList();
    }

    private void StartUpdateScans()
    {
        if (_wgList == null) _ = StartWingetScan();
        if (_wuList == null) _ = StartWuScan();
    }

    private async Task InstallWinget()
    {
        var sel = _wgBoxes.Where(b => b.IsChecked == true).Select(b => (WingetPackage)b.Tag).ToList();
        if (sel.Count == 0) return;
        var msg = $"Vous allez mettre à jour {sel.Count} logiciel(s) avec winget, l'outil officiel de Microsoft :\n\n{Bullets(sel.Select(p => $"{p.Name}  ({p.Version} → {p.Available})"))}\n\nFermez ces logiciels avant de continuer. Une mise à jour ne peut pas être annulée.\n\nConfirmez-vous ?";
        if (!Confirm(msg)) { AppLog.Write("Mises à jour des logiciels annulées : non confirmées."); return; }
        var wg = Updates.WingetPath()!;
        var (res, _) = await RunOp("Mise à jour des logiciels", true, "", ctx => Updates.InstallWinget(ctx, wg, sel));
        res ??= new();
        var done = res.Where(r => r.Ok).Select(r => r.Id).ToHashSet();
        _wgList = _wgList?.Where(p => !done.Contains(p.Id)).ToList();
        BuildWgList();
        var bad = res.Where(r => !r.Ok).Select(r => $"{r.Title} (code {r.Code})").ToList();
        var summary = $"{done.Count} logiciel(s) mis à jour sur {res.Count}.";
        if (bad.Count > 0) Info(summary + "\n\nÉchecs :\n" + Bullets(bad) + "\n\nCertains logiciels doivent être fermés, ou mis à jour depuis le logiciel lui-même.", MessageBoxImage.Warning);
        else Info(summary);
    }

    private async Task InstallWu()
    {
        var sel = _wuBoxes.Where(b => b.IsChecked == true).Select(b => (WinUpdate)b.Tag).ToList();
        if (sel.Count == 0) return;
        var msg = $"Vous allez télécharger et installer {sel.Count} mise(s) à jour Windows :\n\n{Bullets(sel.Select(u => u.Title))}\n\nLes conditions de licence de Microsoft éventuelles seront acceptées. Le PC devra peut-être redémarrer.\n\nConfirmez-vous ?";
        if (!Confirm(msg)) { AppLog.Write("Mises à jour Windows annulées : non confirmées."); return; }
        var ids = sel.Select(u => u.Id).ToList();
        var (res, err) = await RunOp("Installation des mises à jour Windows", true, "", ctx => Updates.InstallWindowsUpdates(ctx, ids));
        res ??= new();
        var done = res.Where(r => r.Ok).Select(r => r.Id).ToHashSet();
        _wuList = _wuList?.Where(u => !done.Contains(u.Id)).ToList();
        BuildWuList();
        var summary = $"{done.Count} mise(s) à jour installée(s) sur {res.Count}.";
        if (err != null) summary += "\n\nErreur : " + err;
        var bad = res.Where(r => !r.Ok).Select(r => r.Title).ToList();
        if (bad.Count > 0) summary += "\n\nÉchecs :\n" + Bullets(bad);
        if (res.Any(r => r.Reboot)) RequestRestart(summary + "\n\nWindows doit redémarrer pour terminer l'installation.");
        else Info(summary, bad.Count > 0 || err != null ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    // ------------------------------------------------------------------ surveillance en direct
    private void UpdateMonitor()
    {
        var m = _mon;
        if (!m.Ready || m.Stamp == _lastStamp) return;
        _lastStamp = m.Stamp;
        Push(_hCpu, m.Cpu);
        var gc = _gauges[Part.Cpu]; SetRing(gc.Arc, m.Cpu, GaugeSize, GaugeThick, UsageColor(m.Cpu)); gc.Value.Text = $"{m.Cpu:0} %";
        Push(_hRam, m.Ram);
        var gr = _gauges[Part.Ram]; SetRing(gr.Arc, m.Ram, GaugeSize, GaugeThick, UsageColor(m.Ram)); gr.Value.Text = $"{m.Ram:0} %";
        gr.Extra.Text = $"{Fmt.Size(m.RamUsed)} utilisés sur {Fmt.Size(m.RamTotal)}";
        var gg = _gauges[Part.Gpu];
        if (m.Gpu is double g) { Push(_hGpu, g); SetRing(gg.Arc, g, GaugeSize, GaugeThick, UsageColor(g)); gg.Value.Text = $"{g:0} %"; }
        else gg.Value.Text = "n/d";
        SetTemp(Part.Cpu, null, "Windows ne donne pas la température du processeur sans pilote spécial du fabricant (AMD Ryzen Master, Intel XTU…).");
        SetTemp(Part.Ram, null, "Windows ne donne pas la température de la mémoire.");
        SetTemp(Part.Gpu, m.GpuTemp, "Le pilote de la carte graphique ne communique pas sa température.");
        SetTemp(Part.Disk, m.DiskTemp, "Le disque ne communique pas sa température.");
        SetTemp(Part.Board, m.BoardTemp, "La carte mère ne communique pas de température à Windows (capteur ACPI absent).");
        var gb = _gauges[Part.Board];
        if (m.BoardTemp is int bt)
        {
            var (w, h) = TempLimits(Part.Board);
            SetRing(gb.Arc, bt, GaugeSize, GaugeThick, TempColor(bt, w, h)); gb.Value.Text = $"{bt} °C";
        }
        else gb.Value.Text = "n/d";

        var cv = C<Canvas>("CvLive");
        SetLine(C<Polyline>("PlCpu"), _hCpu, 100, cv.ActualWidth, cv.ActualHeight, C<Polygon>("PgCpu"));
        SetLine(C<Polyline>("PlRam"), _hRam, 100, cv.ActualWidth, cv.ActualHeight);
        SetLine(C<Polyline>("PlGpu"), _hGpu, 100, cv.ActualWidth, cv.ActualHeight);

        Push(_hDown, m.NetDown); Push(_hUp, m.NetUp);
        C<TextBlock>("TxtNetDown").Text = Fmt.Rate(m.NetDown); C<TextBlock>("TxtNetUp").Text = Fmt.Rate(m.NetUp);
        var max = Math.Max(125000.0, _hDown.Concat(_hUp).DefaultIfEmpty(0).Max() * 1.15);
        var cn = C<Canvas>("CvNet");
        SetLine(C<Polyline>("PlDown"), _hDown, max, cn.ActualWidth, cn.ActualHeight, C<Polygon>("PgDown"));
        SetLine(C<Polyline>("PlUp"), _hUp, max, cn.ActualWidth, cn.ActualHeight);
        C<TextBlock>("TxtNetScale").Text = "Échelle : " + Fmt.Rate(max) + " · 2 dernières minutes";
    }

    // ------------------------------------------------------------------ jauges et détails du matériel
    private const double GaugeSize = 112, GaugeThick = 5;
    private sealed record Gauge(Path Arc, TextBlock Value, TextBlock Name, TextBlock Sub, TextBlock Extra, TextBlock Temp);
    private readonly Dictionary<Part, Gauge> _gauges = new();

    private void BuildGauges()
    {
        var grid = C<UniformGrid>("GaugeGrid");
        foreach (var (part, title) in new[] { (Part.Cpu, "Processeur"), (Part.Ram, "Mémoire"), (Part.Gpu, "Carte graphique"), (Part.Disk, "Disque"), (Part.Board, "Carte mère") })
        {
            var sp = new StackPanel { Margin = Th(6, 0, 6, 0) };
            var ring = new Grid { Width = GaugeSize, Height = GaugeSize, HorizontalAlignment = HorizontalAlignment.Center };
            ring.Children.Add(new Ellipse { Stroke = Br("#232A38"), StrokeThickness = GaugeThick });
            var arc = new Path { StrokeThickness = GaugeThick, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Stroke = Br(Cold) };
            ring.Children.Add(arc);
            var val = new TextBlock { Text = "--", FontSize = 22, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Br("#E6E9EF") };
            ring.Children.Add(val);
            sp.Children.Add(ring);
            TextBlock Line(string text, string color, double size, bool bold = false, double top = 2)
            {
                var t = Text(text, color, size, bold, Th(0, top, 0, 0));
                t.TextAlignment = TextAlignment.Center; t.HorizontalAlignment = HorizontalAlignment.Center;
                sp.Children.Add(t); return t;
            }
            Line(title, "#E6E9EF", 13, true, 10);
            var name = Line("…", "#C3CAD6", 11.5);
            var sub = Line("", "#97A1B3", 11);
            var extra = Line("", "#97A1B3", 11);
            var temp = Line("Température : …", "#97A1B3", 12, true, 6);
            var link = new Hyperlink(new Run("Voir tous les détails ›")) { Foreground = Br("#7FB0FF"), TextDecorations = null, Cursor = System.Windows.Input.Cursors.Hand };
            var p = part;
            link.Click += (_, _) => _ = ShowDetails(p, title);
            var lt = new TextBlock(link) { HorizontalAlignment = HorizontalAlignment.Center, Margin = Th(0, 8, 0, 0), FontSize = 12 };
            sp.Children.Add(lt);
            grid.Children.Add(sp);
            _gauges[part] = new Gauge(arc, val, name, sub, extra, temp);
        }
        Task.Run(Hardware.Summaries).ContinueWith(t =>
        {
            if (t.Result == null) return;
            foreach (var (part, sum) in t.Result)
            {
                var g = _gauges[part];
                g.Name.Text = sum.Name; g.Sub.Text = sum.Sub;
                g.Name.ToolTip = sum.Name;
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void SetTemp(Part part, int? temp, string why)
    {
        var t = _gauges[part].Temp;
        if (temp is int v)
        {
            var (w, h) = TempLimits(part);
            t.Text = $"🌡 {v} °C"; t.Foreground = Br(TempColor(v, w, h));
            t.ToolTip = $"{(v >= h ? "Chaud" : v >= w ? "Tiède" : "Froid")} : tiède à partir de {w} °C, chaud à partir de {h} °C.";
        }
        else { t.Text = "🌡 n/d"; t.Foreground = Br("#6B7590"); t.ToolTip = why; }
    }

    private async Task ShowDetails(Part part, string title)
    {
        var win = new Window
        {
            Title = "Détails : " + title, Owner = W, Width = 640, Height = 640, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Br("#0E1116"), Foreground = Br("#E6E9EF"), FontFamily = new FontFamily("Segoe UI"), Icon = W.Icon,
        };
        var root = new StackPanel { Margin = Th(20, 16, 20, 20) };
        var head = new DockPanel { Margin = Th(0, 0, 0, 10) };
        var refresh = new Button { Content = "Actualiser", Style = (Style)W.FindResource("Small") };
        DockPanel.SetDock(refresh, Dock.Right); head.Children.Add(refresh);
        head.Children.Add(Text(title, "#E6E9EF", 20, true));
        root.Children.Add(head);
        var body = new StackPanel();
        root.Children.Add(body);
        win.Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        foreach (var key in W.Resources.Keys) win.Resources[key] = W.Resources[key];

        async Task Load()
        {
            body.Children.Clear();
            body.Children.Add(Text("Lecture des informations…", "#97A1B3", 12.5));
            List<DetailSection> sections;
            try { sections = await Task.Run(() => Hardware.Details(part, _mon)); }
            catch (Exception ex) { body.Children.Clear(); body.Children.Add(Text("Informations indisponibles : " + ex.Message, Hot, 12.5)); return; }
            body.Children.Clear();
            foreach (var sec in sections)
            {
                var card = Card();
                var sp = new StackPanel();
                sp.Children.Add(Text(sec.Title, "#E6E9EF", 14, true, Th(0, 0, 0, 8)));
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                foreach (var (k, v) in sec.Rows.Where(r => !string.IsNullOrWhiteSpace(r.Value)))
                {
                    int row = g.RowDefinitions.Count;
                    g.RowDefinitions.Add(new RowDefinition());
                    var kt = Text(k, "#97A1B3", 12.5, false, Th(0, 0, 12, 6));
                    var vt = new TextBox
                    {
                        Text = v, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                        Foreground = Br(v.Contains("°C") && int.TryParse(new string(v.TakeWhile(char.IsDigit).ToArray()), out var deg) ? TempColor(deg, TempLimits(part).Warm, TempLimits(part).Hot) : "#E6E9EF"),
                        FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = Th(0, 0, 0, 6), Padding = new Thickness(0),
                    };
                    Grid.SetRow(kt, row); Grid.SetRow(vt, row); Grid.SetColumn(vt, 1);
                    g.Children.Add(kt); g.Children.Add(vt);
                }
                sp.Children.Add(g);
                card.Child = sp;
                body.Children.Add(card);
            }
            body.Children.Add(Text($"Relevé à {DateTime.Now:HH:mm:ss}. Le texte peut être sélectionné et copié.", "#6B7590", 11));
        }
        refresh.Click += async (_, _) => await Load();
        win.Show();
        await Load();
    }

    // ------------------------------------------------------------------ rapport
    private void ExportReport()
    {
        string E(string s) => WebUtility.HtmlEncode(s);
        var score = Checks.Score(_results);
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"fr\"><head><meta charset=\"utf-8\"><title>Rapport Dashboard PC</title><style>")
          .Append("body{font-family:Segoe UI,Arial,sans-serif;background:#0E1116;color:#E6E9EF;margin:0;padding:32px;max-width:1000px}h1{margin:0 0 4px}h2{margin-top:32px;font-size:18px}")
          .Append(".m{color:#97A1B3}table{border-collapse:collapse;width:100%}td{padding:10px;border-bottom:1px solid #242B39;vertical-align:top}.b{padding:2px 8px;border-radius:6px;font-size:12px;white-space:nowrap}")
          .Append($".s{{font-size:56px;font-weight:700;color:{ScoreColor(score)}}}@media print{{body{{background:#fff;color:#000}}.m{{color:#555}}td{{border-color:#ccc}}}}</style></head><body>")
          .Append($"<h1>Rapport Dashboard PC</h1><div class=\"m\">{DateTime.Now:dd/MM/yyyy HH:mm} · version {Version}</div>")
          .Append($"<h2>Score de santé</h2><div class=\"s\">{score}<span class=\"m\" style=\"font-size:20px\"> / 100</span></div><h2>Ce PC</h2><table>");
        var g = C<Grid>("InfoGrid");
        for (int i = 0; i + 1 < g.Children.Count; i += 2)
            sb.Append($"<tr><td class=\"m\">{E(((TextBlock)g.Children[i]).Text)}</td><td>{E(((TextBlock)g.Children[i + 1]).Text)}</td></tr>");
        sb.Append("</table><h2>Résultats de l'analyse</h2><table>");
        foreach (var r in _results.OrderBy(r => r.Level))
        {
            var li = LevelInfo[r.Level];
            sb.Append($"<tr><td><span class=\"b\" style=\"color:{li.Fg};background:{li.Bg}\">{E(Fmt.Label(r.Level))}</span></td><td>{E(r.Cat)}</td><td><b>{E(r.Title)}</b><br><span class=\"m\">{E(r.Detail)}</span></td></tr>");
        }
        sb.Append("</table><h2>Mises à jour disponibles</h2><ul>");
        var upd = (_wgList ?? new()).Select(p => $"{p.Name} : {p.Version} → {p.Available}").Concat((_wuList ?? new()).Select(u => u.Title)).ToList();
        if (upd.Count == 0) sb.Append("<li class=\"m\">Aucune mise à jour en attente (ou recherche non faite).</li>");
        foreach (var u in upd) sb.Append($"<li>{E(u)}</li>");
        sb.Append("</ul></body></html>");
        var f = System.IO.Path.Combine(AppLog.DataPath, $"rapport-{DateTime.Now:yyyyMMdd-HHmm}.html");
        File.WriteAllText(f, sb.ToString(), Encoding.UTF8);
        AppLog.Write("Rapport créé : " + f);
        Proc.Open(f);
    }

    // ------------------------------------------------------------------ câblage
    private void Wire()
    {
        var log = C<TextBox>("TxtLog");
        AppLog.Line += line => W.Dispatcher.BeginInvoke(() => { log.AppendText(line + "\r\n"); log.ScrollToEnd(); });

        C<Button>("BtnScan").Click += (_, _) => _ = StartScan();
        C<Button>("BtnDashScan").Click += (_, _) => { C<TabControl>("Tabs").SelectedIndex = 1; _ = StartScan(); };
        C<Button>("BtnDashFix").Click += (_, _) => { C<TabControl>("Tabs").SelectedIndex = 1; SelectRecommended(); _ = Repair(ProblemItems(), ""); };
        C<Button>("BtnFixSel").Click += (_, _) => _ = Repair(_fixBoxes.Where(b => b.IsChecked == true).Select(b => (FixItem)b.Tag), "");
        C<Button>("BtnRecommend").Click += (_, _) => SelectRecommended();
        C<Button>("BtnNone").Click += (_, _) => { foreach (var cb in _fixBoxes) cb.IsChecked = false; UpdateFixCount(); };

        void Bind(string name, Func<bool> get, Action<bool> set)
        {
            var cb = C<CheckBox>(name); cb.IsChecked = get();
            cb.Click += (_, _) => { set(cb.IsChecked == true); try { File.WriteAllText(_settingsFile, JsonSerializer.Serialize(_settings)); } catch { } };
        }
        Bind("ChkRestore", () => _settings.RestorePoint, v => _settings.RestorePoint = v);
        Bind("ChkAutoScan", () => _settings.AutoScan, v => _settings.AutoScan = v);
        Bind("ChkAutoPrompt", () => _settings.AutoPrompt, v => _settings.AutoPrompt = v);
        Bind("ChkAutoUpd", () => _settings.AutoUpdates, v => _settings.AutoUpdates = v);
        if (!Checks.IsClient) { var r = C<CheckBox>("ChkRestore"); r.IsChecked = false; r.IsEnabled = false; }

        C<Button>("BtnDashUpdates").Click += (_, _) => { C<TabControl>("Tabs").SelectedIndex = 2; StartUpdateScans(); };
        C<Button>("BtnWgScan").Click += (_, _) => _ = StartWingetScan();
        C<Button>("BtnWuScan").Click += (_, _) => _ = StartWuScan();
        C<Button>("BtnWgAll").Click += (_, _) => { foreach (var cb in _wgBoxes) if (cb.IsEnabled) cb.IsChecked = true; UpdateUpdCounts(); };
        C<Button>("BtnWgNone").Click += (_, _) => { foreach (var cb in _wgBoxes) cb.IsChecked = false; UpdateUpdCounts(); };
        C<Button>("BtnWuAll").Click += (_, _) => { foreach (var cb in _wuBoxes) cb.IsChecked = !((WinUpdate)cb.Tag).Optional; UpdateUpdCounts(); };
        C<Button>("BtnWuNone").Click += (_, _) => { foreach (var cb in _wuBoxes) cb.IsChecked = false; UpdateUpdCounts(); };
        C<Button>("BtnWuSettings").Click += (_, _) => Proc.Open("ms-settings:windowsupdate");
        C<Button>("BtnStoreUpd").Click += (_, _) => Proc.Open("ms-windows-store://downloadsandupdates");
        C<Button>("BtnDefSig").Click += (_, _) => _ = Repair([new FixItem("defsig", [], "Mises à jour", Level.Info, true)], "");
        C<Button>("BtnWgUpdate").Click += (_, _) => _ = InstallWinget();
        C<Button>("BtnWuInstall").Click += (_, _) => _ = InstallWu();

        C<Button>("BtnReport").Click += (_, _) => { try { ExportReport(); } catch (Exception ex) { Info("Rapport impossible : " + ex.Message, MessageBoxImage.Warning); } };
        C<Button>("BtnOpenData").Click += (_, _) => Proc.Open(AppLog.DataPath);
        C<Button>("BtnCbs").Click += (_, _) => Proc.Open(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Logs\CBS\CBS.log"));

        var opTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        opTimer.Tick += (_, _) => { try { UpdateOpView(); } catch { } };
        var monTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        monTimer.Tick += (_, _) =>
        {
            try { UpdateMonitor(); } catch { }
            C<TextBlock>("TxtClock").Text = DateTime.Now.ToString("dddd d MMMM · HH:mm", Fmt.Fr);
            if (++_tick % 60 == 0) try { UpdateDisks(); } catch { }
            // analyse automatique toutes les heures (lecture seule)
            if (C<CheckBox>("ChkAutoScan").IsChecked == true && _lastScan is DateTime ls && (DateTime.Now - ls).TotalMinutes >= 60 && !_queue.Busy) _ = StartScan();
        };

        W.Loaded += (_, _) =>
        {
            opTimer.Start(); monTimer.Start();
            if (_settings.AutoScan || _captureDir != null) _ = StartScan();
            if (_settings.AutoUpdates && _captureDir == null) StartUpdateScans();
        };
        W.ContentRendered += async (_, _) => { if (_captureDir != null) await Capture(); };
        W.Closing += (_, e) =>
        {
            if (_closingAllowed || _captureDir != null || _current == null || !_currentModal) return;
            if (!Confirm("Une réparation ou une installation est en cours.\nLa fermer maintenant peut laisser Windows dans un état incomplet.\n\nFermer quand même ?", MessageBoxImage.Warning)) e.Cancel = true;
        };
        W.Closed += (_, _) => { opTimer.Stop(); monTimer.Stop(); _mon.Dispose(); };

        C<TextBlock>("TxtVersion").Text = "Version " + Version;
        C<TextBlock>("TxtDataPath").Text = "Journal, historique et rapports : " + AppLog.DataPath;
        AppLog.Write($"Dashboard PC {Version} (application native) démarré - Windows build {Environment.OSVersion.Version.Build}.");
        BuildGauges(); BuildInfo(); UpdateDisks(); BuildTools(); UpdateHistoryChart(); UpdateUpdCounts();
        C<TextBlock>("TxtWgMsg").Text = "Cliquez sur « Rechercher » pour vérifier vos logiciels.";
        C<TextBlock>("TxtWuMsg").Text = "Cliquez sur « Rechercher » pour vérifier Windows Update.";
        C<TextBlock>("TxtClock").Text = DateTime.Now.ToString("dddd d MMMM · HH:mm", Fmt.Fr);
    }

    /// <summary>Mode test : attend la fin de l'analyse, enregistre une image PNG par onglet, puis ferme (rien n'est modifié).</summary>
    private async Task Capture()
    {
        var start = DateTime.Now;
        await Task.Delay(3000);
        while ((_queue.Busy || _lastScan == null) && (DateTime.Now - start).TotalSeconds < 240) await Task.Delay(1000);
        try
        {
            Directory.CreateDirectory(_captureDir!);
            var tabs = C<TabControl>("Tabs");
            for (int i = 0; i < tabs.Items.Count; i++)
            {
                tabs.SelectedIndex = i;
                W.UpdateLayout();
                await W.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                await Task.Delay(300);
                var root = (FrameworkElement)W.Content;
                var rtb = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                var bg = new DrawingVisual();
                using (var dc = bg.RenderOpen()) dc.DrawRectangle(W.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                rtb.Render(bg); rtb.Render(root);
                var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = File.Create(System.IO.Path.Combine(_captureDir!, $"dashboard-app-{i}.png"));
                enc.Save(fs);
            }
            File.WriteAllText(System.IO.Path.Combine(_captureDir!, "analyse.json"), JsonSerializer.Serialize(_results, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { AppLog.Write("Capture : " + ex.Message); }
        _closingAllowed = true;
        W.Close();
    }
}
