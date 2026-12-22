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
    public string? Lang { get; set; }
    public Appearance Look { get; set; } = new();
}

public sealed class HistoryPoint
{
    public DateTime Date { get; set; }
    public int Score { get; set; }
    public int Crit { get; set; }
    public int Warn { get; set; }
    public int Info { get; set; }
    public int Ok { get; set; }
    /// <summary>Problèmes trouvés, sous la forme « niveau|titre : détail ».</summary>
    public List<string> Problems { get; set; } = new();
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

/// <summary>Icônes des boutons (police Segoe Fluent Icons de Windows 11, ou Segoe MDL2 Assets sous Windows 10).</summary>
public static class Ic
{
    public const string Download = "\uE896", Folder = "\uE838", Open = "\uE8A7", Refresh = "\uE72C", Play = "\uE768", Shell = "\uE756", Copy = "\uE8C8";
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
    private bool _tempsLogged; private int _monTicks;
    private const int Slots = 60;
    private LiveChart _chart = null!, _netChart = null!;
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
        W = (Window)XamlReader.Parse(Look.MapXaml(TranslateXaml(new StreamReader(xs).ReadToEnd())));
        W.SourceInitialized += (_, _) => Look.ApplyWindowEffects(W);
        try { W.Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico")); } catch { }
        Wire();
    }

    public Window Window => W;

    /// <summary>Traduit les textes de l'interface (attributs Text, Content, Header, ToolTip, Title).</summary>
    public static string TranslateXaml(string xaml)
    {
        if (L.Code == "fr") return xaml;
        var doc = System.Xml.Linq.XDocument.Parse(xaml);
        foreach (var e in doc.Descendants())
            foreach (var a in e.Attributes().Where(a => a.Name.LocalName is "Text" or "Content" or "Header" or "ToolTip" or "Title"))
                if (!a.Value.StartsWith('{')) a.Value = L.T(a.Value);
        return doc.ToString();
    }

    private void BuildLanguageChips()
    {
        var host = C<StackPanel>("LangChips");
        foreach (var (code, name) in L.Languages)
        {
            bool on = code == L.Code;
            var b = new Border
            {
                Child = new TextBlock { Text = code.ToUpperInvariant(), FontSize = 12, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal, Foreground = Br(on ? "#FFFFFF" : "#97A1B3") },
                Background = Br(on ? "#22345A" : "#1B2130"), BorderBrush = Br(on ? "#2F6FED" : "#2A3242"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = Th(10, 4, 10, 4), Margin = Th(4, 0, 0, 0), Cursor = System.Windows.Input.Cursors.Hand, ToolTip = name,
            };
            var c = code;
            b.MouseLeftButtonUp += (_, _) => SwitchLanguage(c);
            if (!on)
            {
                b.MouseEnter += (_, _) => { b.Background = Br("#252C3B"); b.BorderBrush = Br("#566078"); };
                b.MouseLeave += (_, _) => { b.Background = Br("#1B2130"); b.BorderBrush = Br("#2A3242"); };
            }
            host.Children.Add(b);
        }
    }

    /// <summary>Mémorise la langue choisie puis relance l'application dans cette langue.</summary>
    private void SwitchLanguage(string code)
    {
        if (code == L.Code) return;
        if (_current != null && _currentModal) { Info(L.T("Une opération est en cours : changez de langue quand elle sera terminée.")); return; }
        _settings.Lang = code;
        SaveSettings();
        RestartApp($"--lang {code}");
    }

    private void SaveSettings() { try { File.WriteAllText(_settingsFile, JsonSerializer.Serialize(_settings)); } catch { } }

    private void RestartApp(string args)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, args + " --restart") { UseShellExecute = false });
            _closingAllowed = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex) { Info(L.T("Redémarrage impossible : ") + ex.Message, MessageBoxImage.Warning); }
    }

    // ------------------------------------------------------------------ panneau Apparence
    private Appearance _pending = new();

    private void BuildLook()
    {
        var layer = C<Grid>("LookLayer");
        C<Button>("BtnLook").Click += (_, _) => { _pending = Clone(Look.A); FillLook(); layer.Visibility = Visibility.Visible; };
        C<Button>("BtnLookClose").Click += (_, _) => layer.Visibility = Visibility.Collapsed;
        C<Border>("LookDim").MouseLeftButtonUp += (_, _) => layer.Visibility = Visibility.Collapsed;
        C<Button>("BtnLookApply").Click += (_, _) =>
        {
            if (_current != null && _currentModal) { Info(L.T("Une opération est en cours : changez les couleurs quand elle sera terminée.")); return; }
            _settings.Look = Clone(_pending); SaveSettings(); RestartApp("");
        };
        C<Button>("BtnLookReset").Click += (_, _) =>
        {
            if (!Confirm(L.T("Remettre l'apparence d'origine (thème sombre, accent bleu, sans transparence, barres et courbes par défaut) ?"))) return;
            _settings.Look = new Appearance(); SaveSettings(); RestartApp("");
        };
    }

    private static Appearance Clone(Appearance a) => JsonSerializer.Deserialize<Appearance>(JsonSerializer.Serialize(a))!;
    private bool ColorsChanged => _pending.Theme != Look.A.Theme || _pending.Accent != Look.A.Accent || _pending.Backdrop != Look.A.Backdrop || _pending.Opacity != Look.A.Opacity;

    /// <summary>Choix sous forme de pastilles ; le choix actif est mis en avant.</summary>
    private WrapPanel Choices<T>(IEnumerable<(T Value, string Label, string? Swatch)> items, T current, Action<T> pick, bool enabled = true)
    {
        var wp = new WrapPanel { Margin = Th(0, 0, 0, 14), IsEnabled = enabled, Opacity = enabled ? 1 : 0.45 };
        foreach (var (value, label, swatch) in items)
        {
            bool on = EqualityComparer<T>.Default.Equals(value, current);
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (swatch != null)
                sp.Children.Add(new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = (Brush)Bc.ConvertFromString(swatch)!, BorderBrush = Br("#3A4356"), BorderThickness = new Thickness(1), Margin = Th(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Foreground = Br(on ? "#FFFFFF" : "#C3CAD6"), VerticalAlignment = VerticalAlignment.Center });
            var b = new Border
            {
                Child = sp, Padding = Th(11, 6, 11, 6), Margin = Th(0, 0, 6, 6), CornerRadius = new CornerRadius(14), Cursor = System.Windows.Input.Cursors.Hand,
                Background = Br(on ? "#22345A" : "#1B2130"), BorderBrush = Br(on ? "#2F6FED" : "#2A3242"), BorderThickness = new Thickness(1),
            };
            var v = value;
            b.MouseLeftButtonUp += (_, _) => { pick(v); FillLook(); };
            wp.Children.Add(b);
        }
        return wp;
    }

    private void Section(StackPanel p, string title, string? help = null)
    {
        p.Children.Add(Text(title, "#E6E9EF", 13.5, true, Th(0, 6, 0, help == null ? 8 : 2)));
        if (help != null) p.Children.Add(Text(help, "#97A1B3", 11.5, false, Th(0, 0, 0, 8)));
    }

    /// <summary>Anneau : pointillés ou plein, bouts arrondis ou droits.</summary>
    private static void StyleRing(Path arc, Ellipse track)
    {
        var cap = Look.A.RingRoundCap ? PenLineCap.Round : PenLineCap.Flat;
        arc.StrokeStartLineCap = cap; arc.StrokeEndLineCap = cap; arc.StrokeDashCap = cap;
        arc.StrokeDashArray = Look.A.RingDash ? new DoubleCollection { 0.55, 1.25 } : null;
        track.StrokeDashArray = Look.A.RingDash ? new DoubleCollection { 0.55, 1.25 } : null;
        track.StrokeDashCap = cap;
    }

    private void ApplyRingAndHeadStyle()
    {
        foreach (var g in _gauges.Values) { g.Track.StrokeThickness = GaugeThick; g.Arc.StrokeThickness = GaugeThick; StyleRing(g.Arc, g.Track); }
        C<Ellipse>("TrackScore").StrokeThickness = ScoreThick; C<Path>("ArcScore").StrokeThickness = ScoreThick;
        StyleRing(C<Path>("ArcScore"), C<Ellipse>("TrackScore"));
        StyleRing(C<Path>("ArcHead"), C<Ellipse>("TrackHead"));
        bool ring = Look.A.HeadStyle == "ring";
        C<StackPanel>("HeadBarMode").Visibility = ring ? Visibility.Collapsed : Visibility.Visible;
        C<DockPanel>("HeadRingMode").Visibility = ring ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Barres, anneaux et courbes : appliqués tout de suite, sans redémarrer.</summary>
    private void ApplyLiveLook()
    {
        Look.A.BarThick = _pending.BarThick; Look.A.BarRound = _pending.BarRound;
        Look.A.CurveStyle = _pending.CurveStyle; Look.A.CurveThick = _pending.CurveThick;
        Look.A.CurveFill = _pending.CurveFill; Look.A.CurveGlow = _pending.CurveGlow; Look.A.RingThick = _pending.RingThick;
        Look.A.BarStyle = _pending.BarStyle; Look.A.RingDash = _pending.RingDash; Look.A.RingRoundCap = _pending.RingRoundCap;
        Look.A.FillLevel = _pending.FillLevel; Look.A.CurvePoints = _pending.CurvePoints; Look.A.HeadStyle = _pending.HeadStyle;
        var keepColors = _settings.Look;
        _settings.Look = Clone(Look.A);
        _settings.Look.Theme = keepColors.Theme; _settings.Look.Accent = keepColors.Accent; _settings.Look.Backdrop = keepColors.Backdrop; _settings.Look.Opacity = keepColors.Opacity;
        SaveSettings();
        ApplyRingAndHeadStyle();
        _lastStamp = 0; UpdateMonitor();
        UpdateDisks();
        if (_results.Count > 0) UpdateScoreView();
        _chart.Render(); _netChart.Render(); _histChart.Render();
    }

    private void FillLook()
    {
        var p = C<StackPanel>("LookPanel");
        p.Children.Clear();
        var themeNames = new Dictionary<string, (string Label, string Swatch)>
        {
            ["dark"] = (L.T("Sombre"), "#161A22"), ["navy"] = (L.T("Bleu nuit"), "#111B2E"), ["graphite"] = (L.T("Graphite"), "#252932"),
            ["black"] = (L.T("Noir profond"), "#000000"), ["aubergine"] = (L.T("Aubergine"), "#1C1529"), ["forest"] = (L.T("Forêt"), "#121F18"),
            ["ocean"] = (L.T("Océan"), "#0D2026"), ["wine"] = (L.T("Bordeaux"), "#221218"), ["light"] = (L.T("Clair"), "#FFFFFF"), ["sand"] = (L.T("Sable"), "#F3EEE6"),
        };
        Section(p, L.T("Thème de couleurs"));
        p.Children.Add(Choices(Look.Themes.Select(t => (t, themeNames[t].Label, (string?)themeNames[t].Swatch)), _pending.Theme, v => _pending.Theme = v));
        var accentNames = new Dictionary<string, string>
        {
            ["blue"] = L.T("Bleu"), ["indigo"] = L.T("Indigo"), ["violet"] = L.T("Violet"), ["magenta"] = L.T("Magenta"), ["pink"] = L.T("Rose"), ["red"] = L.T("Rouge"),
            ["orange"] = L.T("Orange"), ["amber"] = L.T("Ambre"), ["lime"] = L.T("Citron vert"), ["green"] = L.T("Vert"), ["teal"] = L.T("Sarcelle"), ["cyan"] = L.T("Turquoise"),
        };
        Section(p, L.T("Couleur d'accent"), L.T("Boutons, onglet actif, liens et logo."));
        p.Children.Add(Choices(Look.Accents.Select(a => (a.Id, accentNames[a.Id], (string?)a.Hex)), _pending.Accent, v => _pending.Accent = v));

        Section(p, L.T("Transparence"), Look.BackdropSupported
            ? L.T("Effet verre de Windows 11 : le fond de votre bureau apparaît flouté derrière la fenêtre.")
            : L.T("L'effet verre nécessite Windows 11 (version 22H2 ou plus récente)."));
        p.Children.Add(Choices(new[] { ("none", L.T("Aucune"), (string?)null), ("mica", L.T("Mica (léger)"), null), ("tabbed", L.T("Mica Alt (teinté)"), null), ("acrylic", L.T("Acrylique (flou)"), null) },
            _pending.Backdrop, v => _pending.Backdrop = v, Look.BackdropSupported));
        p.Children.Add(Text(L.T("Opacité des cartes"), "#97A1B3", 12, false, Th(0, 0, 0, 6)));
        p.Children.Add(Choices(new[] { 40, 50, 60, 70, 80, 90, 100 }.Select(o => (o, $"{o} %", (string?)null)), _pending.Opacity, v => _pending.Opacity = v,
            Look.BackdropSupported && _pending.Backdrop != "none"));

        Section(p, L.T("Santé du PC (en haut à droite)"));
        p.Children.Add(Choices(new[] { ("bar", L.T("Barre"), (string?)null), ("ring", L.T("Cercle"), null) }, _pending.HeadStyle, v => { _pending.HeadStyle = v; ApplyLiveLook(); }));

        Section(p, L.T("Barres"), L.T("Disques, résultats par catégorie, score de santé."));
        p.Children.Add(Choices(new[] { (2.0, L.T("Extra fines"), (string?)null), (3.0, L.T("Très fines"), null), (6.0, L.T("Fines"), null), (9.0, L.T("Normales"), null), (13.0, L.T("Épaisses"), null), (18.0, L.T("Très épaisses"), null) },
            _pending.BarThick, v => { _pending.BarThick = v; ApplyLiveLook(); }));
        p.Children.Add(Choices(new[] { ("solid", L.T("Pleines"), (string?)null), ("gradient", L.T("Dégradé"), null), ("segments", L.T("Segments"), null) },
            _pending.BarStyle, v => { _pending.BarStyle = v; ApplyLiveLook(); }));
        p.Children.Add(Choices(new[] { (true, L.T("Bouts arrondis"), (string?)null), (false, L.T("Bouts carrés"), null) }, _pending.BarRound, v => { _pending.BarRound = v; ApplyLiveLook(); }));

        Section(p, L.T("Anneaux des jauges"));
        p.Children.Add(Choices(new[] { (2.0, L.T("Extra fins"), (string?)null), (3.0, L.T("Très fins"), null), (5.0, L.T("Fins"), null), (8.0, L.T("Normaux"), null), (12.0, L.T("Épais"), null), (16.0, L.T("Très épais"), null) },
            _pending.RingThick, v => { _pending.RingThick = v; ApplyLiveLook(); }));
        p.Children.Add(Choices(new[] { (false, L.T("Trait plein"), (string?)null), (true, L.T("Pointillés"), null) }, _pending.RingDash, v => { _pending.RingDash = v; ApplyLiveLook(); }));
        p.Children.Add(Choices(new[] { (true, L.T("Bouts arrondis"), (string?)null), (false, L.T("Bouts droits"), null) }, _pending.RingRoundCap, v => { _pending.RingRoundCap = v; ApplyLiveLook(); }));

        Section(p, L.T("Courbes"), L.T("Activité, réseau et évolution du score."));
        p.Children.Add(Choices(new[] { ("smooth", L.T("Lissées"), (string?)null), ("straight", L.T("Droites"), null), ("step", L.T("En escalier"), null) },
            _pending.CurveStyle, v => { _pending.CurveStyle = v; ApplyLiveLook(); }));
        p.Children.Add(Choices(new[] { (0.8, L.T("Très fin"), (string?)null), (1.2, L.T("Trait fin"), null), (2.2, L.T("Trait normal"), null), (3.5, L.T("Trait épais"), null), (5.0, L.T("Très épais"), null) },
            _pending.CurveThick, v => { _pending.CurveThick = v; ApplyLiveLook(); }));
        p.Children.Add(Choices(new[] { (0, L.T("Sans dégradé"), (string?)null), (1, L.T("Dégradé léger"), null), (2, L.T("Dégradé fort"), null) }, _pending.FillLevel, v => { _pending.FillLevel = v; ApplyLiveLook(); }));
        p.Children.Add(Choices(new[] { (true, L.T("Halo lumineux"), (string?)null), (false, L.T("Sans halo"), null) }, _pending.CurveGlow, v => { _pending.CurveGlow = v; ApplyLiveLook(); }));
        p.Children.Add(Choices(new[] { (false, L.T("Sans points"), (string?)null), (true, L.T("Points sur la courbe"), null) }, _pending.CurvePoints, v => { _pending.CurvePoints = v; ApplyLiveLook(); }));

        Section(p, L.T("Températures du processeur et de la mémoire"), L.T("Windows ne les fournit pas. Installez et lancez LibreHardwareMonitor (gratuit, open source, en administrateur) : le Dashboard affiche alors automatiquement les températures du processeur, de la mémoire, de la carte graphique, du disque et de la carte mère."));
        var lhmBtn = new Button { Content = L.T("Télécharger LibreHardwareMonitor"), Tag = Ic.Download, Style = (Style)W.FindResource("Small"), HorizontalAlignment = HorizontalAlignment.Left, Margin = Th(0, 0, 0, 12) };
        lhmBtn.Click += (_, _) => Proc.Open("https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases/latest");
        p.Children.Add(lhmBtn);

        Section(p, L.T("Logos des marques"), L.T("Les marques sont affichées en badges de couleur. Pour voir un vrai logo, déposez une image au nom de la marque (par exemple intel.png, nvidia.png, rog.png, samsung.png, kingston-fury.png) dans le dossier des logos, puis redémarrez l'application."));
        var openLogos = new Button { Content = L.T("Ouvrir le dossier des logos"), Tag = Ic.Folder, Style = (Style)W.FindResource("Small"), HorizontalAlignment = HorizontalAlignment.Left, Margin = Th(0, 0, 0, 12) };
        openLogos.Click += (_, _) => { try { Directory.CreateDirectory(LogoDir); } catch { } Proc.Open(LogoDir); };
        p.Children.Add(openLogos);

        C<TextBlock>("TxtLookNote").Text = ColorsChanged
            ? L.T("Couleurs modifiées : cliquez sur « Appliquer les couleurs », l'application redémarre en quelques secondes.")
            : L.T("Les barres, les anneaux et les courbes changent tout de suite. Le thème, l'accent et la transparence s'appliquent après un redémarrage rapide.");
        C<Button>("BtnLookApply").IsEnabled = ColorsChanged;
    }
    private T C<T>(string name) where T : class => (W.FindName(name) as T) ?? throw new InvalidOperationException(L.T("Élément manquant : ") + name);

    // ------------------------------------------------------------------ petits outils d'interface
    private static readonly BrushConverter Bc = new();
    private static Brush Br(string hex) => (Brush)Bc.ConvertFromString(Look.Map(hex))!;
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
        if (Look.A.BarStyle == "segments")
        {
            // 20 petits blocs : allumés jusqu'à la valeur
            const int n = 20;
            int on = (int)Math.Round(n * v / Math.Max(1e-9, max));
            var ug = new UniformGrid { Columns = n, Rows = 1 };
            for (int k = 0; k < n; k++)
                ug.Children.Add(new Border { Background = Br(k < on ? color : "#232A38"), Margin = Th(k == 0 ? 0 : 1.5, 0, 0, 0), CornerRadius = Look.BarRadius(Math.Min(height, 6)) });
            g.Children.Add(ug);
            return g;
        }
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, v), GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, max - v), GridUnitType.Star) });
        var bg = new Border { Background = Br("#232A38"), CornerRadius = Look.BarRadius(height) };
        Grid.SetColumnSpan(bg, 2); g.Children.Add(bg);
        if (v > 0) g.Children.Add(new Border { Background = BarFill(color), CornerRadius = Look.BarRadius(height) });
        return g;
    }

    /// <summary>Remplissage d'une barre : couleur pleine, ou dégradé (plus clair au début).</summary>
    private static Brush BarFill(string color)
    {
        if (Look.A.BarStyle != "gradient") return Br(color);
        var c = (Color)ColorConverter.ConvertFromString(Look.Map(color));
        return new LinearGradientBrush(Color.FromArgb(110, c.R, c.G, c.B), c, 0);
    }

    private void Info(string text, MessageBoxImage icon = MessageBoxImage.Information) => MessageBox.Show(W, text, "Dashboard PC", MessageBoxButton.OK, icon);
    private bool Confirm(string text, MessageBoxImage icon = MessageBoxImage.Question) =>
        MessageBox.Show(W, text, "Dashboard PC", MessageBoxButton.YesNo, icon, MessageBoxResult.No) == MessageBoxResult.Yes;
    private static string Bullets(IEnumerable<string> items, int max = 20)
    {
        var l = items.Select(i => "   - " + i).ToList();
        if (l.Count > max) l = l.Take(max - 1).Append(L.F("   ... et {0} autre(s)", l.Count - max + 1)).ToList();
        return string.Join("\n", l);
    }
    private void RequestRestart(string text)
    {
        if (!Confirm(text + L.T("\n\nRedémarrer l'ordinateur maintenant ?\n(Enregistrez d'abord votre travail en cours.)"))) return;
        AppLog.Write(L.T("Redémarrage demandé."));
        Proc.Run(null, Proc.Sys("shutdown.exe"), L.T("/r /t 5 /c \"Dashboard PC : redémarrage pour terminer les réparations\""));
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


    // ------------------------------------------------------------------ opérations en arrière-plan
    private async Task<(T? Result, string? Error)> RunOp<T>(string name, bool modal, string key, Func<OpContext, T> work)
    {
        if (key != "" && !_keys.Add(key)) return (default, L.T("déjà en cours"));
        try
        {
            if (_queue.Busy)
            {
                AppLog.Write(L.F("En attente : {0}", name) + (_current != null ? L.F(" (après « {0} »)", _current.Name) : ""));
                if (modal && _current != null) Info(L.F("« {0} » démarrera dès que « {1} » sera terminé.", name, _current.Name));
            }
            await _queue.Enter(modal);
            var ctx = new OpContext(name);
            _current = ctx; _currentModal = modal; _currentStart = DateTime.Now;
            AppLog.Write(L.T("Début : ") + name);
            if (modal) { C<TextBlock>("TxtBusyTitle").Text = name; C<Grid>("Overlay").Visibility = Visibility.Visible; }
            C<ProgressBar>("PbTask").Visibility = Visibility.Visible;
            try { return (await Task.Run(() => work(ctx)), null); }
            catch (Exception ex) { AppLog.Write(L.T("ERREUR : ") + ex.Message); return (default, ex.Message); }
            finally
            {
                AppLog.Write(L.F("Fin : {0} ({1:mm\\:ss})", name, DateTime.Now - _currentStart));
                _current = null;
                C<Grid>("Overlay").Visibility = Visibility.Collapsed;
                C<ProgressBar>("PbTask").Visibility = Visibility.Collapsed;
                C<TextBlock>("TxtTask").Text = L.T("Prêt.");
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
            C<TextBlock>("TxtBusyTime").Text = L.F("Temps écoulé : {0}  ·  Ne fermez pas la fenêtre. Les détails sont dans l'onglet Journal.", elTxt);
        }
        if (c.Name.StartsWith("CMD : ")) C<TextBlock>("TxtConsoleStatus").Text = (c.Status2 != "" ? c.Status2 : L.T("En cours...")) + $"   ({elTxt})";
        if (c.Name == L.T("Analyse du PC"))
        {
            if (c.Progress >= 0) C<ProgressBar>("PbScan").Value = 100 * c.Progress;
            C<TextBlock>("TxtScanStatus").Text = c.Status;
        }
    }

    // ------------------------------------------------------------------ analyse et réparations
    private void UpdateFixCount()
    {
        var n = _fixBoxes.Count(b => b.IsChecked == true);
        var btn = C<Button>("BtnFixSel"); btn.Content = L.F("Réparer la sélection ({0})", n); btn.IsEnabled = n > 0;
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
                        var label = f.Title + (fid == rec ? L.T("  (recommandé)") : "") + (f.Reboot ? L.T("  · redémarrage") : "");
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
                        var b = new Button { Content = f.Title, Tag = Ic.Open, Style = (Style)W.FindResource("Small") };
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
            case UiKind.Restart: RequestRestart(L.T("Un redémarrage termine les installations en attente et libère la mémoire.")); break;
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
            sp.Children.Add(Text(L.F("~{0} min", f.Minutes) + (f.Reboot ? L.T(" · redémarrage") : ""), "#97A1B3", 11));
            var b = new Button { Content = sp, Width = 260, Padding = Th(14, 10, 14, 10), ToolTip = string.Join("\n", f.Actions) };
            var id = f.Id;
            b.Click += (_, _) => _ = Repair([new FixItem(id, [], L.T("Boîte à outils"), Level.Info, true)], "");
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
        if (byId.Count == 0) { Info(L.T("Aucune réparation n'est cochée.")); return; }
        var t = new List<string>();
        if (intro != "") { t.Add(intro); t.Add(""); }
        t.Add(L.T("Voici exactement ce qui va être fait :"));
        int minutes = 0; bool irrev = false;
        foreach (var (id, data) in byId)
        {
            var f = Fixes.All[id];
            minutes += f.Minutes; irrev |= f.Irreversible;
            t.Add(""); t.Add("■ " + f.Title + (f.Reboot ? L.T("  (redémarrage nécessaire)") : ""));
            foreach (var a in f.Actions) t.Add("     - " + a);
            if (id is "services" or "chkdsk") t.Add(L.T("     Concerné : ") + string.Join(", ", data));
            if (id == "devices") t.Add(L.F("     {0} périphérique(s) concerné(s)", data.Count));
        }
        t.Add("");
        var wantRp = C<CheckBox>("ChkRestore").IsChecked == true && Checks.IsClient && !byId.ContainsKey("restorepoint");
        if (wantRp) t.Add(L.T("Un point de restauration Windows sera créé d'abord."));
        if (irrev) t.Add(L.T("Les fichiers supprimés par le nettoyage ne peuvent pas être récupérés."));
        t.Add(L.F("Durée estimée : jusqu'à {0} minute(s). Vous pouvez continuer à utiliser le PC.", Math.Max(1, minutes)));
        t.Add(""); t.Add(L.T("Lancer ces réparations ?"));
        if (!Confirm(string.Join("\n", t), MessageBoxImage.Warning)) { AppLog.Write(L.T("Réparation annulée : non confirmée.")); return; }

        var list = new List<(string Id, string[] Data)>();
        if (wantRp) list.Add(("restorepoint", ["auto"]));
        list.AddRange(byId.Select(kv => (kv.Key, kv.Value.ToArray())));
        AppLog.Write(L.T("Réparations confirmées : ") + string.Join(", ", list.Select(l => l.Id)));
        var (res, err) = await RunOp(L.T("Réparation en cours"), true, "", ctx => list.Select(x => Fixes.Invoke(ctx, x.Id, x.Data)).ToList());
        res ??= new();
        var okN = res.Count(r => r.Ok);
        var summary = L.F("{0} réparation(s) réussie(s) sur {1}.\n\n", okN, res.Count) + string.Join("\n", res.Select(r => $"{(r.Ok ? "✔" : "✖")} {r.Title} : {r.Message}"));
        if (err != null) summary += L.T("\n\nErreur : ") + err;
        UpdateDisks();
        if (res.Any(r => r.Reboot)) RequestRestart(summary + L.T("\n\nCertaines réparations se terminent au redémarrage."));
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
        C<ProgressBar>("PbScan").Value = 0; C<TextBlock>("TxtScanStatus").Text = L.T("Analyse en cours...");
        var (res, err) = await RunOp(L.T("Analyse du PC"), false, "scan", ctx => Checks.RunAll(ctx));
        C<Button>("BtnScan").IsEnabled = true; C<Button>("BtnDashScan").IsEnabled = true;
        if (res == null) { C<TextBlock>("TxtScanStatus").Text = err == L.T("déjà en cours") ? L.T("Analyse déjà en cours.") : L.T("Analyse impossible : ") + err; return; }
        _results = res; _lastScan = DateTime.Now;
        C<ProgressBar>("PbScan").Value = 100;
        C<TextBlock>("TxtScanStatus").Text = L.F("Analyse terminée à {0:HH:mm} : {1} point(s) vérifié(s).", _lastScan, res.Count);
        BuildDiagList(); UpdateScoreView(); AddHistoryPoint();
        var probs = ProblemItems();
        if (probs.Count > 0 && C<CheckBox>("ChkAutoPrompt").IsChecked == true && _captureDir == null)
        {
            var sig = string.Join("|", probs.Select(p => p.Check).OrderBy(x => x));
            if (sig != _lastPrompted)
            {
                _lastPrompted = sig;
                var names = _results.Where(r => r.Level is Level.Crit or Level.Warn).Select(r => $"{r.Title} ({Fmt.Label(r.Level)})").ToList();
                await Repair(probs, L.F("L'analyse a trouvé {0} problème(s) :\n{1}", names.Count, Bullets(names, 10)));
            }
        }
    }

    private void UpdateScoreView()
    {
        var score = Checks.Score(_results);
        var col = ScoreColor(score);
        SetRing(C<Path>("ArcScore"), score, 168, ScoreThick, col);
        var ts = C<TextBlock>("TxtScore"); ts.Text = score.ToString(); ts.Foreground = Br(col);
        int nc = _results.Count(r => r.Level == Level.Crit), nw = _results.Count(r => r.Level == Level.Warn),
            ni = _results.Count(r => r.Level == Level.Info), no = _results.Count(r => r.Level == Level.Ok);
        C<TextBlock>("TxtNCrit").Text = L.F("{0} critique(s)", nc); C<TextBlock>("TxtNWarn").Text = L.F("{0} à surveiller", nw);
        C<TextBlock>("TxtNInfo").Text = L.F("{0} conseil(s)", ni); C<TextBlock>("TxtNOk").Text = $"{no} OK";
        var lbl = C<TextBlock>("TxtScoreLabel");
        lbl.Text = nc > 0 ? L.T("Des problèmes importants sont à réparer") : nw > 0 ? L.T("Quelques points à surveiller") : ni > 0 ? L.T("Bon état, quelques conseils") : L.T("Excellent état");
        lbl.Foreground = Br(col);
        var top = _results.Where(r => r.Level is Level.Crit or Level.Warn).OrderBy(r => r.Level).Take(3).Select(r => r.Title).ToList();
        C<TextBlock>("TxtScoreDetail").Text = top.Count > 0 ? L.T("À traiter : ") + string.Join(", ", top) + "." : L.T("Aucun problème important détecté.");
        C<Button>("BtnDashFix").IsEnabled = ProblemItems().Count > 0;
        C<TextBlock>("TxtLastScan").Text = L.F("Dernière analyse : {0:dd/MM/yyyy HH:mm}", _lastScan);
        // En-tête : score en %, état en mots et barre colorée (vert / jaune / rouge)
        var hp = C<TextBlock>("TxtHeadPct"); hp.Text = $"{score} %"; hp.Foreground = Br(col);
        var hs = C<TextBlock>("TxtHeadScore"); hs.Text = score >= 85 ? L.T("Excellent état") : score >= 60 ? L.T("Quelques points à surveiller") : L.T("Des problèmes importants sont à réparer");
        hs.ToolTip = hs.Text;
        var hb = C<Grid>("HeadBar"); hb.Children.Clear(); hb.Children.Add(Bar(score, 100, col, Look.A.BarThick));
        C<Border>("HeadBadge").ToolTip = L.F("Santé : {0}/100", score);
        SetRing(C<Path>("ArcHead"), score, 54, 5, col);
        var hr = C<TextBlock>("TxtHeadRingPct"); hr.Text = $"{score} %"; hr.Foreground = Br(col);
        C<TextBlock>("TxtHeadScore2").Text = hs.Text;

        var cat = C<StackPanel>("CatPanel");
        cat.Children.Clear();
        foreach (var c in Checks.Categories)
        {
            var items = _results.Where(r => r.Cat == c && r.Level != Level.Na).ToList();
            if (items.Count == 0) continue;
            // Trois couleurs : vert (OK), jaune (à surveiller ou conseil), rouge (critique)
            const string Green = "#5BD48A", Yellow = "#FBBF24", Red = "#EF4444";
            int nOk = items.Count(r => r.Level == Level.Ok), nMid = items.Count(r => r.Level is Level.Warn or Level.Info), nCrit = items.Count(r => r.Level == Level.Crit);
            var (status, color) = nCrit > 0 ? (L.F("{0} critique(s)", nCrit), Red)
                : items.Any(r => r.Level == Level.Warn) ? (L.F("{0} à surveiller", items.Count(r => r.Level == Level.Warn)), Yellow)
                : nMid > 0 ? (L.F("{0} conseil(s)", nMid), Yellow) : ("OK", Green);
            var dp = new DockPanel { Margin = Th(0, 0, 0, 4) };
            var cnt = Text(status, color, 11.5);
            DockPanel.SetDock(cnt, Dock.Right); dp.Children.Add(cnt);
            dp.Children.Add(Text(c, "#C3CAD6", 12.5));
            cat.Children.Add(dp);
            var g = new Grid { Height = Look.A.BarThick, Margin = Th(0, 0, 0, 12) };
            int k = 0;
            foreach (var (n, segCol, label) in new[] { (nOk, Green, "OK"), (nMid, Yellow, L.T("À surveiller / conseil")), (nCrit, Red, L.T("Critique")) })
            {
                if (n == 0) continue;
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(n, GridUnitType.Star) });
                var seg = new Border { Background = BarFill(segCol), Margin = Th(0, 0, 3, 0), CornerRadius = Look.BarRadius(Look.A.BarThick), ToolTip = $"{label} : {n}" };
                Grid.SetColumn(seg, k++); g.Children.Add(seg);
            }
            cat.Children.Add(g);
        }
    }

    private void AddHistoryPoint()
    {
        _history.Add(new HistoryPoint
        {
            Date = DateTime.Now, Score = Checks.Score(_results),
            Crit = _results.Count(r => r.Level == Level.Crit), Warn = _results.Count(r => r.Level == Level.Warn),
            Info = _results.Count(r => r.Level == Level.Info), Ok = _results.Count(r => r.Level == Level.Ok),
            Problems = _results.Where(r => r.Level is Level.Crit or Level.Warn or Level.Info).OrderBy(r => r.Level)
                .Select(r => $"{r.Level.ToString().ToLowerInvariant()}|{r.Title} : {(r.Detail.Length > 160 ? r.Detail[..157] + "..." : r.Detail)}").ToList(),
        });
        if (_history.Count > 30) _history = _history.TakeLast(30).ToList();
        if (_captureDir == null) try { File.WriteAllText(_historyFile, JsonSerializer.Serialize(_history)); } catch { }
        UpdateHistoryChart();
    }

    private HistoryChart _histChart = null!;
    private void UpdateHistoryChart() => _histChart.SetData(_history);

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
            var right = Text(L.F("{0} libres sur {1}", Fmt.Size(d.AvailableFreeSpace), Fmt.Size(d.TotalSize)), "#97A1B3", 12);
            DockPanel.SetDock(right, Dock.Right); dp.Children.Add(right);
            var isSys = string.Equals(d.Name, sys, StringComparison.OrdinalIgnoreCase);
            string label = "";
            try { label = d.VolumeLabel; } catch { }
            dp.Children.Add(Text($"{d.Name.TrimEnd('\\')}  {(label != "" ? label : isSys ? "Windows" : "")}", "#E6E9EF", 13, true));
            panel.Children.Add(dp);
            var bar = Bar(used, 100, UsageColor(used, "#3B82F6"), Look.A.BarThick + 4); bar.Margin = Th(0, 0, 0, 14); bar.ToolTip = L.F("{0:0} % utilisés", used);
            panel.Children.Add(bar);
            if (isSys && _gauges.TryGetValue(Part.Disk, out var gd))
            {
                SetRing(gd.Arc, used, GaugeSize, GaugeThick, UsageColor(used));
                gd.Value.Text = $"{used:0} %";
                gd.Extra.Text = L.F("Disque {0} · {1} libres", d.Name.TrimEnd('\\'), Fmt.Size(d.AvailableFreeSpace));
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
            if (build >= 22000) name = name.Replace(L.T("Windows 10"), L.T("Windows 11"));
            AddInfoRow(L.T("Système"), L.F("{0} {1} (build {2}.{3})", name, cv?.GetValue("DisplayVersion"), build, cv?.GetValue("UBR")));
        }
        catch { }
        try
        {
            var cpu = Wmi.First(@"root\cimv2", "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
            if (cpu != null) AddInfoRow(L.T("Processeur"), L.F("{0} · {1} cœurs / {2} threads", System.Text.RegularExpressions.Regex.Replace(cpu.Str("Name"), @"\s+", " ").Trim(), cpu.Num("NumberOfCores"), cpu.Num("NumberOfLogicalProcessors")));
        }
        catch { }
        AddInfoRow(L.T("Mémoire"), Fmt.Size(Native.Memory().ullTotalPhys));
        try
        {
            var gpus = Wmi.Query(@"root\cimv2", "SELECT Name FROM Win32_VideoController").Select(o => o.Str("Name"))
                .Where(n => !System.Text.RegularExpressions.Regex.IsMatch(n, "Basic Display|Remote|Mirror|Virtual")).ToList();
            if (gpus.Count > 0) AddInfoRow(L.T("Carte graphique"), string.Join(" · ", gpus));
            var cs = Wmi.First(@"root\cimv2", "SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            if (cs != null) AddInfoRow(L.T("Modèle"), $"{cs.Str("Manufacturer")} {cs.Str("Model")}");
        }
        catch { }
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        AddInfoRow(L.T("Allumé depuis"), L.F("{0} j {1} h {2} min", up.Days, up.Hours, up.Minutes));
    }

    // ------------------------------------------------------------------ mises à jour
    private void UpdateUpdCounts()
    {
        int n = _wgBoxes.Count(b => b.IsChecked == true), m = _wuBoxes.Count(b => b.IsChecked == true);
        var a = C<Button>("BtnWgUpdate"); a.Content = L.F("Mettre à jour la sélection ({0})", n); a.IsEnabled = n > 0;
        var b = C<Button>("BtnWuInstall"); b.Content = L.F("Installer la sélection ({0})", m); b.IsEnabled = m > 0;
        var s = C<TextBlock>("TxtUpdSoftN"); s.Text = _wgList == null ? "?" : _wgList.Count.ToString();
        var w = C<TextBlock>("TxtUpdWinN"); w.Text = _wuList == null ? "?" : _wuList.Count(u => !u.Optional).ToString();
        foreach (var t in new[] { s, w }) t.Foreground = Br(t.Text == "?" ? "#97A1B3" : t.Text == "0" ? "#5BD48A" : "#FBBF24");
        if (_wgList != null || _wuList != null) C<TextBlock>("TxtUpdState").Text = L.F("Dernière recherche : {0:HH:mm}", DateTime.Now);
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
            if (pk.Truncated) { var cb = _wgBoxes[^1]; cb.IsEnabled = false; cb.ToolTip = L.T("Identifiant tronqué par winget : mettez ce logiciel à jour depuis le logiciel lui-même."); }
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
            if (u.Size > 0) sub.Add(L.T("jusqu'à ") + Fmt.Size(u.Size));
            p.Children.Add(UpdateRow(u.Title, string.Join("   ·   ", sub), u, _wuBoxes, [u.Driver ? L.T("Pilote") : "", u.Optional ? L.T("Facultative") : L.T("Importante")]));
        }
        UpdateUpdCounts();
    }

    private async Task StartWingetScan()
    {
        var msg = C<TextBlock>("TxtWgMsg");
        var wg = Updates.WingetPath();
        if (wg == null)
        {
            msg.Text = L.T("winget n'est pas disponible. Installez « Programme d'installation d'application » (App Installer) depuis le Microsoft Store, puis réessayez.");
            msg.Foreground = Br("#FBBF24"); return;
        }
        msg.Text = L.T("Recherche en cours..."); msg.Foreground = Br("#97A1B3");
        var (lines, err) = await RunOp(L.T("Recherche des mises à jour des logiciels"), false, "wgscan", ctx => Updates.FindWingetUpdates(ctx, wg));
        if (lines == null) { if (err != L.T("déjà en cours")) { msg.Text = L.T("Recherche impossible : ") + err; msg.Foreground = Br("#F87171"); } return; }
        try { File.WriteAllLines(System.IO.Path.Combine(AppLog.DataPath, "winget-derniere-recherche.txt"), lines, Encoding.UTF8); } catch { }
        var list = Updates.ParseWingetTable(lines);
        if (list == null)
        {
            _wgList = new();
            var last = lines.Select(Proc.Clean).LastOrDefault(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"\w{3}")) ?? "";
            if (last.Length > 200) last = last[..197] + "...";
            msg.Text = L.T("Aucune mise à jour trouvée. ") + last; msg.Foreground = Br("#5BD48A");
        }
        else
        {
            _wgList = list;
            msg.Text = list.Count > 0 ? L.F("{0} mise(s) à jour disponible(s). Cochez celles à installer.", list.Count) : L.T("Tous vos logiciels connus de winget sont à jour.");
            msg.Foreground = Br(list.Count > 0 ? "#FBBF24" : "#5BD48A");
        }
        AppLog.Write(L.F("winget : {0} mise(s) à jour disponible(s).", _wgList.Count));
        BuildWgList();
    }

    private async Task StartWuScan()
    {
        var msg = C<TextBlock>("TxtWuMsg");
        msg.Text = L.T("Recherche en cours (une à plusieurs minutes)..."); msg.Foreground = Br("#97A1B3");
        var (list, err) = await RunOp(L.T("Recherche Windows Update"), false, "wuscan", Updates.FindWindowsUpdates);
        if (list == null) { if (err != L.T("déjà en cours")) { msg.Text = L.T("Recherche impossible : ") + err; msg.Foreground = Br("#F87171"); } return; }
        _wuList = list;
        var imp = list.Count(u => !u.Optional);
        msg.Text = list.Count > 0 ? L.F("{0} mise(s) à jour, dont {1} importante(s).", list.Count, imp) : L.T("Windows est à jour.");
        msg.Foreground = Br(imp > 0 ? "#FBBF24" : "#5BD48A");
        AppLog.Write(L.F("Windows Update : {0} mise(s) à jour disponible(s).", list.Count));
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
        var msg = L.F("Vous allez mettre à jour {0} logiciel(s) avec winget, l'outil officiel de Microsoft :\n\n{1}\n\nFermez ces logiciels avant de continuer. Une mise à jour ne peut pas être annulée.\n\nConfirmez-vous ?", sel.Count, Bullets(sel.Select(p => $"{p.Name}  ({p.Version} → {p.Available})")));
        if (!Confirm(msg)) { AppLog.Write(L.T("Mises à jour des logiciels annulées : non confirmées.")); return; }
        var wg = Updates.WingetPath()!;
        var (res, _) = await RunOp(L.T("Mise à jour des logiciels"), true, "", ctx => Updates.InstallWinget(ctx, wg, sel));
        res ??= new();
        var done = res.Where(r => r.Ok).Select(r => r.Id).ToHashSet();
        _wgList = _wgList?.Where(p => !done.Contains(p.Id)).ToList();
        BuildWgList();
        var bad = res.Where(r => !r.Ok).Select(r => L.F("{0} (code {1})", r.Title, r.Code)).ToList();
        var summary = L.F("{0} logiciel(s) mis à jour sur {1}.", done.Count, res.Count);
        if (bad.Count > 0) Info(summary + L.T("\n\nÉchecs :\n") + Bullets(bad) + L.T("\n\nCertains logiciels doivent être fermés, ou mis à jour depuis le logiciel lui-même."), MessageBoxImage.Warning);
        else Info(summary);
    }

    private async Task InstallWu()
    {
        var sel = _wuBoxes.Where(b => b.IsChecked == true).Select(b => (WinUpdate)b.Tag).ToList();
        if (sel.Count == 0) return;
        var msg = L.F("Vous allez télécharger et installer {0} mise(s) à jour Windows :\n\n{1}\n\nLes conditions de licence de Microsoft éventuelles seront acceptées. Le PC devra peut-être redémarrer.\n\nConfirmez-vous ?", sel.Count, Bullets(sel.Select(u => u.Title)));
        if (!Confirm(msg)) { AppLog.Write(L.T("Mises à jour Windows annulées : non confirmées.")); return; }
        var ids = sel.Select(u => u.Id).ToList();
        var (res, err) = await RunOp(L.T("Installation des mises à jour Windows"), true, "", ctx => Updates.InstallWindowsUpdates(ctx, ids));
        res ??= new();
        var done = res.Where(r => r.Ok).Select(r => r.Id).ToHashSet();
        _wuList = _wuList?.Where(u => !done.Contains(u.Id)).ToList();
        BuildWuList();
        var summary = L.F("{0} mise(s) à jour installée(s) sur {1}.", done.Count, res.Count);
        if (err != null) summary += L.T("\n\nErreur : ") + err;
        var bad = res.Where(r => !r.Ok).Select(r => r.Title).ToList();
        if (bad.Count > 0) summary += L.T("\n\nÉchecs :\n") + Bullets(bad);
        if (res.Any(r => r.Reboot)) RequestRestart(summary + L.T("\n\nWindows doit redémarrer pour terminer l'installation."));
        else Info(summary, bad.Count > 0 || err != null ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    // ------------------------------------------------------------------ surveillance en direct
    private void UpdateMonitor()
    {
        var m = _mon;
        if (!m.Ready || m.Stamp == _lastStamp) return;
        _lastStamp = m.Stamp;
        _chart.Push(L.T("Processeur"), m.Cpu);
        var gc = _gauges[Part.Cpu]; SetRing(gc.Arc, m.Cpu, GaugeSize, GaugeThick, UsageColor(m.Cpu)); gc.Value.Text = $"{m.Cpu:0} %";
        _chart.Push(L.T("Mémoire"), m.Ram);
        var gr = _gauges[Part.Ram]; SetRing(gr.Arc, m.Ram, GaugeSize, GaugeThick, UsageColor(m.Ram)); gr.Value.Text = $"{m.Ram:0} %";
        gr.Extra.Text = L.F("{0} utilisés sur {1}", Fmt.Size(m.RamUsed), Fmt.Size(m.RamTotal));
        var gg = _gauges[Part.Gpu];
        if (m.Gpu is double g) { _chart.Push(L.T("Carte graphique"), g); SetRing(gg.Arc, g, GaugeSize, GaugeThick, UsageColor(g)); gg.Value.Text = $"{g:0} %"; }
        else gg.Value.Text = "n/d";
        var lhm = L.T("Pour l'afficher, lancez HWiNFO ou LibreHardwareMonitor (gratuits) : le Dashboard lit automatiquement leurs capteurs.");
        SetTemp(Part.Cpu, m.CpuTemp, L.T("Windows ne donne pas la température du processeur sans pilote spécial.") + "\n" + lhm);
        SetTemp(Part.Ram, m.RamTemp, L.T("Windows ne donne pas la température de la mémoire.") + "\n" + lhm);
        SetTemp(Part.Gpu, m.GpuTemp, L.T("Le pilote de la carte graphique ne communique pas sa température.") + "\n" + string.Join("\n", m.Sources.Where(x => x.Key.StartsWith("gpu-error")).Select(x => x.Value)) + "\n" + lhm);
        SetTemp(Part.Disk, m.DiskTemp, L.T("Le disque ne communique pas sa température.") + "\n" + lhm);
        SetTemp(Part.Board, m.BoardTemp, L.T("La carte mère ne communique pas de température à Windows (capteur ACPI absent)."));
        var gb = _gauges[Part.Board];
        if (m.BoardTemp is int bt)
        {
            var (w, h) = TempLimits(Part.Board);
            SetRing(gb.Arc, bt, GaugeSize, GaugeThick, TempColor(bt, w, h)); gb.Value.Text = $"{bt} °C";
        }
        else gb.Value.Text = "n/d";
        gb.Temp.Text = m.BoardTemp is int ? m.Sources.GetValueOrDefault("board", "ACPI") switch { "LibreHardwareMonitor" => "LHM", "OpenHardwareMonitor" => "OHM", var x => x } : "– °C";
        gb.Temp.Foreground = Br("#6B7590");
        // une fois, après le démarrage : sources des températures dans le journal (aide au dépannage)
        if (!_tempsLogged && ++_monTicks == 12)
        {
            _tempsLogged = true;
            string T(int? v, string key) => v is int t ? $"{t} °C ({m.Sources.GetValueOrDefault(key, "?")})" : "n/d";
            AppLog.Write(L.F("Températures : processeur {0} · mémoire {1} · carte graphique {2} · disque {3} · carte mère {4}",
                T(m.CpuTemp, "app"), T(m.RamTemp, "app"), T(m.GpuTemp, "gpu"), T(m.DiskTemp, "disk"), T(m.BoardTemp, "board")));
            foreach (var e in m.Sources.Where(x => x.Key.Contains("error"))) AppLog.Write("   " + e.Value);
        }

        _chart.Render();

        _netChart.Push(L.T("Réception"), m.NetDown); _netChart.Push(L.T("Envoi"), m.NetUp);
        C<TextBlock>("TxtNetDown").Text = Fmt.Rate(m.NetDown); C<TextBlock>("TxtNetUp").Text = Fmt.Rate(m.NetUp);
        _netChart.Render();
    }

    // ------------------------------------------------------------------ jauges et détails du matériel
    private const double GaugeSize = 112;
    private static double GaugeThick => Look.A.RingThick;
    private static double ScoreThick => Look.A.RingThick + 3;
    private sealed record Gauge(Path Arc, TextBlock Value, TextBlock Name, TextBlock Sub, TextBlock Extra, TextBlock Temp, Ellipse Track, WrapPanel BrandPanel);
    private readonly Dictionary<Part, Gauge> _gauges = new();

    private void BuildGauges()
    {
        var grid = C<UniformGrid>("GaugeGrid");
        foreach (var (part, title) in new[] { (Part.Cpu, L.T("Processeur")), (Part.Ram, L.T("Mémoire")), (Part.Gpu, L.T("Carte graphique")), (Part.Disk, L.T("Disque")), (Part.Board, L.T("Carte mère")) })
        {
            var sp = new StackPanel { Margin = Th(6, 0, 6, 0) };
            var ring = new Grid { Width = GaugeSize, Height = GaugeSize, HorizontalAlignment = HorizontalAlignment.Center };
            var track = new Ellipse { Stroke = Br("#232A38"), StrokeThickness = GaugeThick };
            ring.Children.Add(track);
            var arc = new Path { StrokeThickness = GaugeThick, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Stroke = Br(Cold) };
            ring.Children.Add(arc);
            // centre du cercle : pourcentage, et la température en dessous (la taille du cercle ne change pas)
            var center = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var val = new TextBlock { Text = "--", FontSize = 22, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Br("#E6E9EF") };
            var temp = new TextBlock { Text = "– °C", FontSize = 12.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Br("#6B7590"), Margin = Th(0, -1, 0, 0) };
            center.Children.Add(val); center.Children.Add(temp);
            // « – °C » cliquable : assistant pour obtenir la température
            temp.MouseLeftButtonUp += (_, e) => { if (temp.Text.StartsWith("–")) { e.Handled = true; ShowTempHelp(); } };
            ring.Children.Add(center);
            sp.Children.Add(ring);
            TextBlock Line(string text, string color, double size, bool bold = false, double top = 2)
            {
                var t = Text(text, color, size, bold, Th(0, top, 0, 0));
                t.TextAlignment = TextAlignment.Center; t.HorizontalAlignment = HorizontalAlignment.Center;
                sp.Children.Add(t); return t;
            }
            Line(title, "#E6E9EF", 13, true, 10);
            var brands = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = Th(0, 5, 0, 2) };
            sp.Children.Add(brands);
            var name = Line("…", "#C3CAD6", 11.5);
            var sub = Line("", "#97A1B3", 11);
            var extra = Line("", "#97A1B3", 11);
            var linkText = new TextBlock { Text = L.T("Voir tous les détails ›"), Foreground = Br("#7FB0FF"), FontSize = 12 };
            var link = new Border
            {
                Child = linkText, Padding = Th(12, 5, 12, 5), Margin = Th(0, 6, 0, 0), CornerRadius = new CornerRadius(12),
                HorizontalAlignment = HorizontalAlignment.Center, Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand,
                BorderBrush = Br("#2A3242"), BorderThickness = new Thickness(1),
            };
            link.MouseEnter += (_, _) => link.Background = Br("#1B2130");
            link.MouseLeave += (_, _) => link.Background = Brushes.Transparent;
            var p = part;
            link.MouseLeftButtonUp += (_, e) => { e.Handled = true; _ = ShowDetails(p, title); };
            sp.Children.Add(link);
            grid.Children.Add(sp);
            _gauges[part] = new Gauge(arc, val, name, sub, extra, temp, track, brands);
        }
        // Lecture du matériel en arrière-plan, puis affichage par le fil de l'interface
        // (la fenêtre n'est pas encore ouverte ici : pas de contexte de synchronisation utilisable).
        var dispatcher = W.Dispatcher;
        Task.Run(() =>
        {
            Dictionary<Part, PartSummary>? sums = null;
            try { sums = Hardware.Summaries(); } catch (Exception ex) { AppLog.Write("Matériel : " + ex.Message); }
            if (sums == null) return;
            dispatcher.BeginInvoke(() =>
            {
                foreach (var (part, sum) in sums)
                {
                    var g = _gauges[part];
                    g.Name.Text = sum.Name; g.Sub.Text = sum.Sub;
                    g.Name.ToolTip = sum.Name;
                    g.BrandPanel.Children.Clear();
                    foreach (var b in sum.Brands.Take(4)) g.BrandPanel.Children.Add(BrandBadge(b));
                }
            });
        });
    }

    /// <summary>Dossier des logos personnels : un fichier « nom-de-la-marque.png » remplace le badge de couleur.</summary>
    public static string LogoDir => System.IO.Path.Combine(AppLog.DataPath, "logos");

    private static string LogoFileName(string brand) => System.Text.RegularExpressions.Regex.Replace(brand.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');

    private FrameworkElement BrandBadge(BrandTag b)
    {
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".ico", ".bmp" })
        {
            var f = System.IO.Path.Combine(LogoDir, LogoFileName(b.Text) + ext);
            if (!File.Exists(f)) continue;
            try
            {
                var img = new BitmapImage();
                img.BeginInit(); img.CacheOption = BitmapCacheOption.OnLoad; img.UriSource = new Uri(f); img.DecodePixelHeight = 64; img.EndInit();
                return new Image { Source = img, Height = 20, MaxWidth = 90, Margin = Th(2, 2, 2, 2), ToolTip = b.Text, Stretch = Stretch.Uniform };
            }
            catch { }
        }
        return new Border
        {
            Background = (Brush)Bc.ConvertFromString(b.Bg)!, CornerRadius = new CornerRadius(4), Padding = Th(6, 1, 6, 2), Margin = Th(2, 2, 2, 2),
            BorderBrush = Br("#2E3647"), BorderThickness = new Thickness(b.Bg is "#111111" or "#1D1D1D" ? 1 : 0),
            Child = new TextBlock { Text = b.Text, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = (Brush)Bc.ConvertFromString(b.Fg)! },
            ToolTip = L.F("Marque détectée : {0}. Pour afficher un logo, déposez « {1}.png » dans le dossier des logos (menu Apparence).", b.Text, LogoFileName(b.Text)),
        };
    }

    /// <summary>Assistant : comment afficher la température du processeur et de la mémoire.</summary>
    private void ShowTempHelp()
    {
        if (_tempHelp != null) { _tempHelp.Activate(); return; }
        var win = new Window
        {
            Title = L.T("Afficher la température du processeur et de la mémoire"), Owner = W, Width = 620, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Br("#0E1116"), Foreground = Br("#E6E9EF"), FontFamily = new FontFamily("Segoe UI"), Icon = W.Icon, ResizeMode = ResizeMode.NoResize,
        };
        foreach (var key in W.Resources.Keys) win.Resources[key] = W.Resources[key];
        var sp = new StackPanel { Margin = Th(24, 20, 24, 20) };
        sp.Children.Add(Text(L.T("Pourquoi « – °C » ?"), "#E6E9EF", 18, true, Th(0, 0, 0, 8)));
        sp.Children.Add(Text(L.T("Windows ne donne pas la température du processeur ni de la mémoire : il faut un pilote spécial que seuls certains logiciels de capteurs installent. Le Dashboard lit automatiquement les valeurs que ces logiciels partagent. Choisissez l'un des deux (gratuits) :"), "#C3CAD6", 13, false, Th(0, 0, 0, 14)));
        Border Option(string title, string[] steps, string url, string button)
        {
            var card = Card();
            var c = new StackPanel();
            c.Children.Add(Text(title, "#E6E9EF", 14.5, true, Th(0, 0, 0, 6)));
            int i = 1;
            foreach (var st in steps) c.Children.Add(Text($"{i++}. {st}", "#AEB6C6", 12.5, false, Th(0, 2, 0, 2)));
            var b = new Button { Content = button, Tag = Ic.Download, Style = (Style)W.FindResource("Accent"), HorizontalAlignment = HorizontalAlignment.Left, Margin = Th(0, 10, 0, 0) };
            b.Click += (_, _) => Proc.Open(url);
            c.Children.Add(b);
            card.Child = c;
            return card;
        }
        sp.Children.Add(Option("HWiNFO", [
            L.T("Téléchargez et installez HWiNFO (version gratuite)."),
            L.T("Lancez-le en mode « Capteurs seulement » (Sensors-only)."),
            L.T("Dans ses réglages (Settings), cochez « Shared Memory Support », puis validez."),
            L.T("Laissez HWiNFO ouvert (il peut être réduit près de l'horloge) : les degrés apparaissent ici en quelques secondes.")],
            "https://www.hwinfo.com/download/", L.T("Télécharger HWiNFO")));
        sp.Children.Add(Option("LibreHardwareMonitor", [
            L.T("Téléchargez LibreHardwareMonitor (gratuit, open source) et décompressez-le."),
            L.T("Lancez LibreHardwareMonitor.exe en administrateur (clic droit → Exécuter en tant qu'administrateur)."),
            L.T("Dans le menu Options, activez « Remote Web Server » (et « Run On Windows Startup » pour qu'il démarre avec Windows)."),
            L.T("Laissez-le ouvert : les degrés apparaissent ici en quelques secondes.")],
            "https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases/latest", L.T("Télécharger LibreHardwareMonitor")));
        sp.Children.Add(Text(L.T("La température de la mémoire n'existe que si vos barrettes ont un capteur (c'est le cas de la plupart des barrettes DDR5)."), "#97A1B3", 12, false, Th(0, 4, 0, 12)));
        var close = new Button { Content = L.T("Fermer"), HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => win.Close();
        sp.Children.Add(close);
        win.Content = sp;
        _tempHelp = win;
        win.Closed += (_, _) => _tempHelp = null;
        win.Show();
    }
    private Window? _tempHelp;

    private void SetTemp(Part part, int? temp, string why)
    {
        var t = _gauges[part].Temp;
        if (temp is int v)
        {
            var (w, h) = TempLimits(part);
            t.Text = $"{v} °C"; t.Foreground = Br(TempColor(v, w, h)); t.Cursor = null;
            t.ToolTip = L.F("{0} : tiède à partir de {1} °C, chaud à partir de {2} °C.", (v >= h ? L.T("Chaud") : v >= w ? L.T("Tiède") : L.T("Froid")), w, h);
        }
        else
        {
            t.Text = "– °C"; t.Foreground = Br("#6B7590"); t.Cursor = System.Windows.Input.Cursors.Hand;
            t.ToolTip = why + "\n\n" + L.T("Cliquez pour savoir comment afficher cette température.");
        }
    }

    private readonly Dictionary<Part, Window> _detailWindows = new();

    /// <summary>Haut de la fenêtre Détails : courbe d'utilisation et programmes qui consomment le plus (mis à jour toutes les 2,5 s).</summary>
    private FrameworkElement? BuildDetailLive(Part part, Window win)
    {
        string? series = part switch { Part.Cpu => L.T("Processeur"), Part.Ram => L.T("Mémoire"), Part.Gpu => L.T("Carte graphique"), _ => null };
        (string Title, Func<List<ProcUse>> Read, Func<double, string> Fmt, bool Percent)? procs = part switch
        {
            Part.Cpu => (L.T("Programmes qui utilisent le plus le processeur"), () => ProcessStats.Cpu(), v => $"{v:0.0} %", true),
            Part.Ram => (L.T("Programmes qui utilisent le plus de mémoire"), () => ProcessStats.Ram(), v => Core.Fmt.Size(v), false),
            Part.Gpu => (L.T("Programmes qui utilisent le plus la carte graphique"), () => ProcessStats.Gpu(), v => $"{v:0.0} %", true),
            Part.Disk => (L.T("Programmes qui lisent et écrivent le plus (disque et autres entrées/sorties)"), () => ProcessStats.Disk(), v => Core.Fmt.Size(v) + "/s", false),
            _ => null,
        };
        if (series == null && procs == null) return null;
        var host = new StackPanel();

        Canvas? curve = null; TextBlock? curveInfo = null;
        if (series != null)
        {
            var card = Card();
            var sp = new StackPanel();
            var dp = new DockPanel();
            curveInfo = Text("", "#97A1B3", 12);
            DockPanel.SetDock(curveInfo, Dock.Right); dp.Children.Add(curveInfo);
            dp.Children.Add(Text(L.T("Utilisation des 2 dernières minutes"), "#E6E9EF", 14, true));
            sp.Children.Add(dp);
            curve = new Canvas { Height = 110, Margin = Th(0, 10, 0, 0), ClipToBounds = true };
            sp.Children.Add(curve);
            card.Child = sp; host.Children.Add(card);
        }

        StackPanel? list = null; TextBlock? listInfo = null;
        if (procs != null)
        {
            var card = Card();
            var sp = new StackPanel();
            sp.Children.Add(Text(procs.Value.Title, "#E6E9EF", 14, true));
            listInfo = Text(L.T("Mesure en cours…"), "#97A1B3", 11.5, false, Th(0, 2, 0, 10));
            sp.Children.Add(listInfo);
            list = new StackPanel();
            sp.Children.Add(list);
            card.Child = sp; host.Children.Add(card);
        }

        void DrawCurve()
        {
            if (curve == null || series == null) return;
            var data = _chart.DataOf(series);
            curve.Children.Clear();
            double w = curve.ActualWidth, h = curve.ActualHeight;
            if (w <= 0 || data.Length < 2) return;
            foreach (var pct in new[] { 0, 50, 100 })
                curve.Children.Add(new Line { X1 = 0, X2 = w, Y1 = h - (h - 2) * pct / 100.0 - 1, Y2 = h - (h - 2) * pct / 100.0 - 1, Stroke = Br("#232A38"), StrokeDashArray = pct == 0 ? null : new DoubleCollection { 2, 4 } });
            double step = w / (Slots - 1), x0 = w - (data.Length - 1) * step;
            var pts = data.Select((v, i) => new Point(x0 + i * step, h - 1 - (h - 2) * Math.Clamp(v, 0, 100) / 100)).ToList();
            var col = (Color)ColorConverter.ConvertFromString(Look.Map(UsageColor(data[^1])));
            curve.Children.Add(new Path { Data = Look.Curve(pts, h, true), Fill = new LinearGradientBrush(Color.FromArgb(90, col.R, col.G, col.B), Color.FromArgb(0, col.R, col.G, col.B), 90) });
            curve.Children.Add(new Path { Data = Look.Curve(pts, h, false), Stroke = new SolidColorBrush(col), StrokeThickness = Look.A.CurveThick });
            curveInfo!.Text = L.F("actuel {0}   ·   moyenne {1}   ·   maximum {2}", $"{data[^1]:0} %", $"{data.Average():0} %", $"{data.Max():0} %");
        }

        bool busy = false;
        async Task RefreshProcs()
        {
            if (procs == null || busy) return;
            busy = true;
            try
            {
                var items = await Task.Run(procs.Value.Read);
                list!.Children.Clear();
                double max = procs.Value.Percent ? Math.Max(10, items.Select(x => x.Value).DefaultIfEmpty(0).Max()) : items.Select(x => x.Value).DefaultIfEmpty(1).Max();
                foreach (var it in items)
                {
                    var row = new Grid { Margin = Th(0, 0, 0, 8) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
                    var name = Text(it.Name + (it.Count > 1 ? $"  ×{it.Count}" : ""), "#E6E9EF", 12.5);
                    name.TextTrimming = TextTrimming.CharacterEllipsis; name.TextWrapping = TextWrapping.NoWrap; name.ToolTip = it.Name;
                    var share = procs.Value.Percent ? it.Value : 100 * it.Value / Math.Max(1, max);
                    var bar = Bar(it.Value, max, procs.Value.Percent ? UsageColor(it.Value * 2) : UsageColor(share * 0.7), Math.Max(6, Look.A.BarThick));
                    bar.VerticalAlignment = VerticalAlignment.Center; bar.Margin = Th(8, 0, 8, 0);
                    var val = Text(procs.Value.Fmt(it.Value), "#C3CAD6", 12.5); val.TextAlignment = TextAlignment.Right;
                    Grid.SetColumn(bar, 1); Grid.SetColumn(val, 2);
                    row.Children.Add(name); row.Children.Add(bar); row.Children.Add(val);
                    list.Children.Add(row);
                }
                if (items.Count == 0) list.Children.Add(Text(L.T("Aucun programme ne consomme de ressources en ce moment."), "#97A1B3", 12.5));
                listInfo!.Text = L.F("Mis à jour à {0:HH:mm:ss} · toutes les 2,5 secondes", DateTime.Now);
            }
            catch (Exception ex) { listInfo!.Text = L.T("Mesure impossible : ") + ex.Message; }
            finally { busy = false; }
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        timer.Tick += async (_, _) => { DrawCurve(); await RefreshProcs(); };
        win.ContentRendered += async (_, _) => { DrawCurve(); timer.Start(); await RefreshProcs(); };
        win.Closed += (_, _) => timer.Stop();
        if (curve != null) curve.SizeChanged += (_, _) => DrawCurve();
        return host;
    }

    private async Task ShowDetails(Part part, string title)
    {
        if (_detailWindows.TryGetValue(part, out var open)) { open.Activate(); return; }
        var win = new Window
        {
            Title = L.T("Détails : ") + title, Owner = W, Width = 700, Height = 780, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Br("#0E1116"), Foreground = Br("#E6E9EF"), FontFamily = new FontFamily(L.T("Segoe UI")), Icon = W.Icon,
        };
        var root = new StackPanel { Margin = Th(20, 16, 20, 20) };
        var head = new DockPanel { Margin = Th(0, 0, 0, 10) };
        var refresh = new Button { Content = L.T("Actualiser"), Tag = Ic.Refresh, Style = (Style)W.FindResource("Small") };
        DockPanel.SetDock(refresh, Dock.Right); head.Children.Add(refresh);
        head.Children.Add(Text(title, "#E6E9EF", 20, true));
        root.Children.Add(head);
        var live = BuildDetailLive(part, win);
        if (live != null) root.Children.Add(live);
        var body = new StackPanel();
        root.Children.Add(body);
        win.Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        foreach (var key in W.Resources.Keys) win.Resources[key] = W.Resources[key];

        async Task Load()
        {
            body.Children.Clear();
            body.Children.Add(Text(L.T("Lecture des informations…"), "#97A1B3", 12.5));
            List<DetailSection> sections;
            try { sections = await Task.Run(() => Hardware.Details(part, _mon)); }
            catch (Exception ex) { body.Children.Clear(); body.Children.Add(Text(L.T("Informations indisponibles : ") + ex.Message, Hot, 12.5)); return; }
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
            body.Children.Add(Text(L.F("Relevé à {0:HH:mm:ss}. Le texte peut être sélectionné et copié.", DateTime.Now), "#6B7590", 11));
        }
        refresh.Click += async (_, _) => await Load();
        _detailWindows[part] = win;
        win.Closed += (_, _) => _detailWindows.Remove(part);
        win.Show();
        await Load();
    }

    // ------------------------------------------------------------------ onglet Terminal CMD
    private void ConsoleWrite(string text, string? color = null)
    {
        var box = C<TextBox>("TxtConsole");
        box.AppendText(text + "\r\n");
        box.ScrollToEnd();
    }

    private CmdDef[] _commands = [];

    private string _shell = "cmd";
    private Dictionary<string, CmdDef[]> _shells = new();

    private void BuildTerminal()
    {
        ConsoleWrite("Microsoft Windows [" + Environment.OSVersion.Version + "]");
        ConsoleWrite(L.T("Les commandes lancées depuis la liste s'affichent ici."));
        ConsoleWrite("");
        _shells = new() { ["cmd"] = Commands.All(), ["ps"] = Commands.PowerShell(), ["run"] = Commands.RunDialog() };
        _commands = _shells["cmd"];
        var search = C<TextBox>("TxtCmdSearch");
        search.TextChanged += (_, _) => FillCommands(search.Text);
        SelectShell("cmd");
        void Safe(Action a) { try { a(); } catch (Exception ex) { Info(ex.Message, MessageBoxImage.Warning); } }
        C<Button>("BtnCmd").Click += (_, _) => Safe(Commands.OpenCmd);
        C<Button>("BtnCmdAdmin").Click += (_, _) => Safe(() => Commands.OpenCmdAdmin());
        C<Button>("BtnPs").Click += (_, _) => Safe(() => Commands.OpenPowerShell());
        C<Button>("BtnRunDlg").Click += (_, _) => Safe(Commands.OpenRunDialog);
        C<Button>("BtnConsoleClear").Click += (_, _) => C<TextBox>("TxtConsole").Clear();
    }

    /// <summary>Choix entre CMD, PowerShell et la fenêtre Exécuter : textes, boutons et liste adaptés.</summary>
    private void SelectShell(string shell)
    {
        _shell = shell;
        _commands = _shells[shell];
        var chips = C<StackPanel>("ShellChips");
        chips.Children.Clear();
        foreach (var (id, label) in new[] { ("cmd", "CMD"), ("ps", "PowerShell"), ("run", L.T("Exécuter (Win+R)")) })
        {
            bool on = id == shell;
            var b = new Border
            {
                Child = new TextBlock { Text = $"{label}  ({_shells[id].Length})", FontSize = 13, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal, Foreground = Br(on ? "#FFFFFF" : "#C3CAD6") },
                Padding = Th(14, 7, 14, 7), Margin = Th(0, 0, 8, 0), CornerRadius = new CornerRadius(16), Cursor = System.Windows.Input.Cursors.Hand,
                Background = Br(on ? "#22345A" : "#1B2130"), BorderBrush = Br(on ? "#2F6FED" : "#2A3242"), BorderThickness = new Thickness(1),
            };
            var sid = id;
            b.MouseLeftButtonUp += (_, _) => SelectShell(sid);
            chips.Children.Add(b);
        }
        var (title, p1, p2, help, console) = shell switch
        {
            "ps" => (L.T("Qu'est-ce que PowerShell ?"),
                L.T("PowerShell est l'outil de commandes moderne de Windows : plus puissant que CMD, il donne des informations détaillées et bien présentées (disques, réseau, sécurité, programmes...)."),
                L.T("Comme pour CMD, la version administrateur est nécessaire pour les commandes qui vérifient ou modifient Windows. Les commandes ci-dessous sont prêtes à l'emploi : rien à taper."),
                L.T("« Exécuter » lance la commande ici, en administrateur, et affiche le résultat à droite. « Dans PowerShell » l'ouvre dans une vraie fenêtre PowerShell administrateur."),
                L.T("Administrateur : Windows PowerShell")),
            "run" => (L.T("Qu'est-ce que la fenêtre Exécuter ?"),
                L.T("La fenêtre Exécuter (touches Windows + R) ouvre directement un outil de Windows en tapant son nom court, par exemple services.msc. C'est le chemin le plus rapide vers les outils d'administration."),
                L.T("Les raccourcis ci-dessous ouvrent ces outils en un clic. Ils ne modifient rien par eux-mêmes : vous faites ensuite vos réglages dans la fenêtre de Windows."),
                L.T("« Ouvrir » lance l'outil de Windows. « Copier » copie son nom pour le taper dans Win+R."),
                L.T("Administrateur : Invite de commandes")),
            _ => (L.T("Qu'est-ce que CMD ?"),
                L.T("CMD (« Invite de commandes ») est la fenêtre noire de Windows où l'on tape des commandes texte. Elle permet de lancer des outils de Windows qui n'ont pas toujours de bouton dans les Paramètres."),
                L.T("CMD administrateur est la même fenêtre avec les droits administrateur : elle est nécessaire pour les commandes qui vérifient ou modifient Windows (DISM, SFC...). Windows demande alors votre accord. Une commande mal tapée en administrateur peut modifier le système : utilisez de préférence les boutons ci-dessous."),
                L.T("« Exécuter » lance la commande ici, en administrateur, et affiche le résultat à droite. « Dans CMD » l'ouvre dans une vraie fenêtre CMD administrateur."),
                L.T("Administrateur : Invite de commandes")),
        };
        C<TextBlock>("TxtShellTitle").Text = title; C<TextBlock>("TxtShellP1").Text = p1; C<TextBlock>("TxtShellP2").Text = p2;
        C<TextBlock>("TxtShellHelp").Text = help;
        if (_current == null || !_current.Name.StartsWith("CMD : ")) C<TextBlock>("TxtConsoleTitle").Text = console;
        C<Button>("BtnCmd").Visibility = shell == "cmd" ? Visibility.Visible : Visibility.Collapsed;
        C<Button>("BtnCmdAdmin").Visibility = shell == "cmd" ? Visibility.Visible : Visibility.Collapsed;
        C<Button>("BtnPs").Visibility = shell == "ps" ? Visibility.Visible : Visibility.Collapsed;
        C<Button>("BtnRunDlg").Visibility = shell == "run" ? Visibility.Visible : Visibility.Collapsed;
        FillCommands(C<TextBox>("TxtCmdSearch").Text);
    }

    /// <summary>Affiche les commandes par catégorie, filtrées par la recherche.</summary>
    private void FillCommands(string filter)
    {
        var panel = C<StackPanel>("CmdPanel");
        panel.Children.Clear();
        filter = filter.Trim();
        bool Match(CmdDef c) => filter == "" || c.Title.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
            || c.Cmd.Contains(filter, StringComparison.OrdinalIgnoreCase) || c.What.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
        int shown = 0;
        foreach (var cat in Commands.Categories)
        {
            var items = _commands.Where(c => c.Cat == cat && Match(c)).ToList();
            if (items.Count == 0) continue;
            panel.Children.Add(Text(cat, "#7FB0FF", 13, true, Th(4, shown == 0 ? 2 : 14, 0, 6)));
            foreach (var c in items) { panel.Children.Add(CommandCard(c)); shown++; }
        }
        if (shown == 0) panel.Children.Add(Text(L.T("Aucune commande ne correspond à la recherche."), "#97A1B3", 12.5, false, Th(4, 4, 0, 0)));
    }

    private Border CommandCard(CmdDef c)
    {
        var card = Card();
        var sp = new StackPanel();
        var head = new WrapPanel();
        var t = Text(c.Title, "#E6E9EF", 14, true, Th(0, 0, 10, 0)); t.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(t);
        head.Children.Add(Badge("⏱ " + c.Duration, "#97A1B3", "#1B2130"));
        if (!c.Gui && c.Admin) head.Children.Add(Badge(L.T("administrateur"), "#FBBF24", "#33290F"));
        if (c.Warning != null) head.Children.Add(Badge(L.T("modifie Windows"), "#F87171", "#3A1618"));
        else if (!c.Gui) head.Children.Add(Badge(L.T("sans risque"), "#5BD48A", "#14301F"));
        sp.Children.Add(head);
        sp.Children.Add(new Border
        {
            Background = Br("#05070A"), CornerRadius = new CornerRadius(6), Padding = Th(10, 6, 10, 6), Margin = Th(0, 8, 0, 6),
            Child = new TextBlock { Text = (c.Shell switch { "ps" => "PS> ", "run" => "Win+R ▸ ", _ => "> " }) + c.Cmd, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, Foreground = Br("#C7F0D2"), TextWrapping = TextWrapping.Wrap },
        });
        sp.Children.Add(Text(c.What, "#AEB6C6", 12.5));
        if (c.Warning != null) sp.Children.Add(Text("⚠ " + c.Warning, "#FBBF24", 12, false, Th(0, 4, 0, 0)));
        var btns = new WrapPanel { Margin = Th(0, 6, 0, 0) };
        var run = new Button { Content = c.Gui ? L.T("Ouvrir") : L.T("Exécuter"), Tag = c.Gui ? Ic.Open : Ic.Play, Style = (Style)W.FindResource("Small"), Background = Br("#2F6FED") };
        run.Click += (_, _) => _ = RunCommand(c);
        btns.Children.Add(run);
        if (c.Shell == "ps")
        {
            var inPs = new Button { Content = L.T("Dans PowerShell"), Tag = Ic.Shell, Style = (Style)W.FindResource("Small"), ToolTip = L.T("Ouvrir une fenêtre PowerShell administrateur qui lance cette commande") };
            inPs.Click += (_, _) => { try { Commands.OpenPowerShell(c.Cmd); AppLog.Write("PowerShell : " + c.Cmd); } catch (Exception ex) { Info(ex.Message, MessageBoxImage.Warning); } };
            btns.Children.Add(inPs);
        }
        else if (!c.Gui)
        {
            var full = System.IO.Path.GetFileNameWithoutExtension(c.Exe) + (c.Args != "" ? " " + c.Args : "");
            var inCmd = new Button { Content = L.T("Dans CMD"), Tag = Ic.Shell, Style = (Style)W.FindResource("Small"), ToolTip = L.T("Ouvrir une fenêtre CMD administrateur qui lance cette commande") };
            inCmd.Click += (_, _) => { try { Commands.OpenCmdAdmin(full); AppLog.Write("CMD : " + full); } catch (Exception ex) { Info(ex.Message, MessageBoxImage.Warning); } };
            btns.Children.Add(inCmd);
        }
        var copy = new Button { Content = L.T("Copier"), Tag = Ic.Copy, Style = (Style)W.FindResource("Small"), ToolTip = L.T("Copier la commande dans le presse-papiers") };
        copy.Click += (_, _) => { try { Clipboard.SetText(c.Cmd); } catch { } };
        btns.Children.Add(copy);
        sp.Children.Add(btns);
        card.Child = sp;
        return card;
    }

    private async Task RunCommand(CmdDef c)
    {
        if (c.Gui)
        {
            try
            {
                if (c.Shell == "run") Commands.RunTarget(c.Exe);
                else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(c.Exe, c.Args) { UseShellExecute = true });
                AppLog.Write(L.T("Ouverture : ") + c.Cmd);
            }
            catch (Exception ex) { Info(ex.Message, MessageBoxImage.Warning); }
            return;
        }
        if (c.Warning != null && !Confirm(L.F("Lancer la commande :\n\n   {0}\n\n{1}\n\n{2}\n\nDurée : {3}. Continuer ?", c.Cmd, c.What, c.Warning, c.Duration), MessageBoxImage.Warning))
            return;
        var status = C<TextBlock>("TxtConsoleStatus");
        C<TextBlock>("TxtConsoleTitle").Text = c.Shell == "ps" ? L.T("Administrateur : Windows PowerShell") : L.T("Administrateur : Invite de commandes");
        ConsoleWrite((c.Shell == "ps" ? "PS " + Environment.SystemDirectory + "> " : Environment.SystemDirectory + "> ") + c.Cmd);
        var (res, err) = await RunOp("CMD : " + c.Cmd, false, "cmd", ctx =>
        {
            bool lastEmpty = false;
            ctx.OnRaw = line =>
            {
                var t = line.Trim();
                // barres et lignes de progression (sfc, dism, chkdsk, defrag) : affichées en bas, pas dans la console
                if (t.Length > 0 && t.Length < 120 && (
                        System.Text.RegularExpressions.Regex.IsMatch(t, @"^[\[\]=\s\d.,%|/\\-]+$") && t.Contains('=')
                     || System.Text.RegularExpressions.Regex.IsMatch(t, @"^[\p{L}\s]{3,30}:?\s*\d+([.,]\d+)?\s?%\s*[\p{L}\s.]{0,30}$")
                     || System.Text.RegularExpressions.Regex.IsMatch(t, @"ETA:|\d+\s?%;"))) return;
                if (t.Length == 0) { if (lastEmpty) return; lastEmpty = true; } else lastEmpty = false;
                W.Dispatcher.BeginInvoke(() => ConsoleWrite(line));
            };
            return Proc.Run(ctx, c.Exe, c.Args, c.Enc);
        });
        if (res == null) { ConsoleWrite(err == L.T("déjà en cours") ? L.T("Une commande est déjà en cours.") : L.T("ERREUR : ") + err); return; }
        ConsoleWrite("");
        status.Text = L.F("Terminé à {0:HH:mm:ss} · code de sortie {1}", DateTime.Now, res.Code);
        if (c.PostOpen != null && File.Exists(c.PostOpen)) { ConsoleWrite(L.T("Ouverture du rapport : ") + c.PostOpen); Proc.Open(c.PostOpen); ConsoleWrite(""); }
    }

    // ------------------------------------------------------------------ rapport
    private void ExportReport()
    {
        string E(string s) => WebUtility.HtmlEncode(s);
        var score = Checks.Score(_results);
        var sb = new StringBuilder();
        sb.Append(L.T("<!doctype html><html lang=\"fr\"><head><meta charset=\"utf-8\"><title>Rapport Dashboard PC</title><style>"))
          .Append(L.T("body{font-family:Segoe UI,Arial,sans-serif;background:#0E1116;color:#E6E9EF;margin:0;padding:32px;max-width:1000px}h1{margin:0 0 4px}h2{margin-top:32px;font-size:18px}"))
          .Append(L.T(".m{color:#97A1B3}table{border-collapse:collapse;width:100%}td{padding:10px;border-bottom:1px solid #242B39;vertical-align:top}.b{padding:2px 8px;border-radius:6px;font-size:12px;white-space:nowrap}"))
          .Append(L.F(".s{{font-size:56px;font-weight:700;color:{0}}}@media print{{body{{background:#fff;color:#000}}.m{{color:#555}}td{{border-color:#ccc}}}}</style></head><body>", ScoreColor(score)))
          .Append(L.F("<h1>Rapport Dashboard PC</h1><div class=\"m\">{0:dd/MM/yyyy HH:mm} · version {1}</div>", DateTime.Now, Version))
          .Append(L.F("<h2>Score de santé</h2><div class=\"s\">{0}<span class=\"m\" style=\"font-size:20px\"> / 100</span></div><h2>Ce PC</h2><table>", score));
        var g = C<Grid>("InfoGrid");
        for (int i = 0; i + 1 < g.Children.Count; i += 2)
            sb.Append(L.F("<tr><td class=\"m\">{0}</td><td>{1}</td></tr>", E(((TextBlock)g.Children[i]).Text), E(((TextBlock)g.Children[i + 1]).Text)));
        sb.Append(L.T("</table><h2>Résultats de l'analyse</h2><table>"));
        foreach (var r in _results.OrderBy(r => r.Level))
        {
            var li = LevelInfo[r.Level];
            sb.Append(L.F("<tr><td><span class=\"b\" style=\"color:{0};background:{1}\">{2}</span></td><td>{3}</td><td><b>{4}</b><br><span class=\"m\">{5}</span></td></tr>", li.Fg, li.Bg, E(Fmt.Label(r.Level)), E(r.Cat), E(r.Title), E(r.Detail)));
        }
        sb.Append(L.T("</table><h2>Mises à jour disponibles</h2><ul>"));
        var upd = (_wgList ?? new()).Select(p => $"{p.Name} : {p.Version} → {p.Available}").Concat((_wuList ?? new()).Select(u => u.Title)).ToList();
        if (upd.Count == 0) sb.Append(L.T("<li class=\"m\">Aucune mise à jour en attente (ou recherche non faite).</li>"));
        foreach (var u in upd) sb.Append($"<li>{E(u)}</li>");
        sb.Append("</ul></body></html>");
        var f = System.IO.Path.Combine(AppLog.DataPath, $"rapport-{DateTime.Now:yyyyMMdd-HHmm}.html");
        File.WriteAllText(f, sb.ToString(), Encoding.UTF8);
        AppLog.Write(L.T("Rapport créé : ") + f);
        Proc.Open(f);
    }

    // ------------------------------------------------------------------ raccourcis clavier
    private static readonly (string Keys, string What)[] Shortcuts =
    [
        ("F5", "Lancer l'analyse de Windows"),
        ("Ctrl+1 … Ctrl+6", "Aller à un onglet (Tableau de bord … À propos)"),
        ("Ctrl+Tab", "Onglet suivant"),
        ("Ctrl+U", "Rechercher les mises à jour"),
        ("Ctrl+F", "Rechercher une commande dans le Terminal"),
        ("Ctrl+E", "Créer un rapport (page web)"),
        ("Ctrl+,", "Ouvrir le panneau Apparence"),
        ("Échap", "Fermer le panneau Apparence"),
        ("F1", "Aide : À propos et raccourcis"),
    ];

    private void WireKeys()
    {
        var tabs = C<TabControl>("Tabs");
        var layer = C<Grid>("LookLayer");
        void Press(string name) { var b = C<Button>(name); if (b.IsEnabled) b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, b)); }
        W.PreviewKeyDown += (_, e) =>
        {
            if (C<Grid>("Overlay").Visibility == Visibility.Visible) return;          // une réparation est en cours
            var mods = System.Windows.Input.Keyboard.Modifiers;
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
            bool ctrl = mods == System.Windows.Input.ModifierKeys.Control;
            bool handled = true;
            if (key == System.Windows.Input.Key.Escape && layer.Visibility == Visibility.Visible) layer.Visibility = Visibility.Collapsed;
            else if (mods == 0 && key == System.Windows.Input.Key.F5) Press("BtnDashScan");
            else if (mods == 0 && key == System.Windows.Input.Key.F1) tabs.SelectedIndex = tabs.Items.Count - 1;
            else if (ctrl && key >= System.Windows.Input.Key.D1 && key <= System.Windows.Input.Key.D6) tabs.SelectedIndex = Math.Min(tabs.Items.Count - 1, key - System.Windows.Input.Key.D1);
            else if (ctrl && key >= System.Windows.Input.Key.NumPad1 && key <= System.Windows.Input.Key.NumPad6) tabs.SelectedIndex = Math.Min(tabs.Items.Count - 1, key - System.Windows.Input.Key.NumPad1);
            else if (ctrl && key == System.Windows.Input.Key.U) { tabs.SelectedIndex = 2; StartUpdateScans(); }
            else if (ctrl && key == System.Windows.Input.Key.E) Press("BtnReport");
            else if (ctrl && key == System.Windows.Input.Key.OemComma) Press("BtnLook");
            else if (ctrl && key == System.Windows.Input.Key.F)
            {
                tabs.SelectedIndex = 3;
                W.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { var t = C<TextBox>("TxtCmdSearch"); t.Focus(); t.SelectAll(); });
            }
            else handled = false;
            if (handled) e.Handled = true;
        };

        var panel = C<StackPanel>("KeysPanel");
        foreach (var (keys, what) in Shortcuts)
        {
            var row = new DockPanel { Margin = Th(0, 3, 0, 3) };
            var keyRow = new StackPanel { Orientation = Orientation.Horizontal, Width = 190 };
            foreach (var k in keys.Split(' '))
            {
                if (k is "…") { keyRow.Children.Add(new TextBlock { Text = "…", Foreground = Br("#97A1B3"), Margin = Th(2, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }); continue; }
                foreach (var (part, i) in k.Split('+').Select((x, i) => (x, i)))
                {
                    if (i > 0) keyRow.Children.Add(new TextBlock { Text = "+", Foreground = Br("#6B7590"), Margin = Th(3, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center });
                    keyRow.Children.Add(new Border
                    {
                        Background = Br("#1F2633"), BorderBrush = Br("#3A4356"), BorderThickness = new Thickness(1, 1, 1, 2.5), CornerRadius = new CornerRadius(6),
                        Padding = Th(8, 2, 8, 2), MinWidth = 26,
                        Child = new TextBlock { Text = L.T(part), FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Foreground = Br("#E6E9EF"), HorizontalAlignment = HorizontalAlignment.Center },
                    });
                }
            }
            DockPanel.SetDock(keyRow, Dock.Left);
            row.Children.Add(keyRow);
            row.Children.Add(new TextBlock { Text = L.T(what), Foreground = Br("#C3CAD6"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(row);
        }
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
        C<Button>("BtnDefSig").Click += (_, _) => _ = Repair([new FixItem("defsig", [], L.T("Mises à jour"), Level.Info, true)], "");
        C<Button>("BtnWgUpdate").Click += (_, _) => _ = InstallWinget();
        C<Button>("BtnWuInstall").Click += (_, _) => _ = InstallWu();

        C<Button>("BtnReport").Click += (_, _) => { try { ExportReport(); } catch (Exception ex) { Info(L.T("Rapport impossible : ") + ex.Message, MessageBoxImage.Warning); } };
        C<Button>("BtnOpenData").Click += (_, _) => Proc.Open(AppLog.DataPath);
        WireKeys();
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
            if (!Confirm(L.T("Une réparation ou une installation est en cours.\nLa fermer maintenant peut laisser Windows dans un état incomplet.\n\nFermer quand même ?"), MessageBoxImage.Warning)) e.Cancel = true;
        };
        W.Closed += (_, _) => { opTimer.Stop(); monTimer.Stop(); _mon.Dispose(); };

        C<TextBlock>("TxtVersion").Text = "Version " + Version;
        C<TextBlock>("TxtDataPath").Text = L.T("Journal, historique et rapports : ") + AppLog.DataPath;
        AppLog.Write(L.F("Dashboard PC {0} (application native) démarré - Windows build {1}.", Version, Environment.OSVersion.Version.Build));
        _chart = new LiveChart(C<Canvas>("CvLive"), C<Canvas>("CvAxis"), C<StackPanel>("SeriesChips"), C<TextBlock>("TxtSeriesStats"), Slots);
        _chart.Add(L.T("Processeur"), "#3B82F6"); _chart.Add(L.T("Mémoire"), "#A78BFA"); _chart.Add(L.T("Carte graphique"), "#34D399");
        _netChart = new LiveChart(C<Canvas>("CvNet"), C<Canvas>("CvNetAxis"), C<StackPanel>("NetChips"), C<TextBlock>("TxtNetScale"), Slots, Fmt.Rate, autoScale: true, minScale: 125000)
            { AllLabel = L.T("les deux courbes") };
        _netChart.Add(L.T("Réception"), "#38BDF8"); _netChart.Add(L.T("Envoi"), "#F472B6");
        _histChart = new HistoryChart(C<Canvas>("CvHist"), C<Canvas>("CvHistAxis"), C<UniformGrid>("HistStats"), C<Border>("HistDetail"), C<TextBlock>("TxtHistFirst"), C<TextBlock>("TxtHistLast"));
        BuildLanguageChips(); BuildTerminal(); BuildLook();
        BuildGauges(); BuildInfo(); UpdateDisks(); BuildTools(); UpdateHistoryChart(); UpdateUpdCounts();
        ApplyRingAndHeadStyle();
        C<TextBlock>("TxtWgMsg").Text = L.T("Cliquez sur « Rechercher » pour vérifier vos logiciels.");
        C<TextBlock>("TxtWuMsg").Text = L.T("Cliquez sur « Rechercher » pour vérifier Windows Update.");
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
        catch (Exception ex) { AppLog.Write(L.T("Capture : ") + ex.Message); }
        _closingAllowed = true;
        W.Close();
    }
}
