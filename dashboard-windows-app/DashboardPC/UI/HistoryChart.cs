using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace DashboardPC.UI;

/// <summary>
/// Évolution du score de santé : zones de couleur (bon / moyen / faible), courbe lissée avec dégradé,
/// un point par analyse (couleur selon le score). Survol = résumé ; clic = détail complet de l'analyse.
/// </summary>
public sealed class HistoryChart
{
    private readonly Canvas _cv, _axis;
    private readonly UniformGrid _stats;
    private readonly Border _detail;
    private readonly TextBlock _first, _last;
    private List<HistoryPoint> _h = new();
    private int _selected = -1, _hover = -1;

    private static readonly BrushConverter Bc = new();
    private static Brush Br(string hex) => (Brush)Bc.ConvertFromString(Look.Map(hex))!;
    private static Color Col(string hex) => (Color)ColorConverter.ConvertFromString(Look.Map(hex));
    private static string ScoreColor(int s) => s >= 85 ? "#5BD48A" : s >= 60 ? "#FBBF24" : "#F87171";
    private static string ScoreLabel(int s) => s >= 85 ? L.T("Bon état") : s >= 60 ? L.T("À surveiller") : L.T("Problèmes importants");

    public HistoryChart(Canvas cv, Canvas axis, UniformGrid stats, Border detail, TextBlock first, TextBlock last)
    {
        _cv = cv; _axis = axis; _stats = stats; _detail = detail; _first = first; _last = last;
        _cv.SizeChanged += (_, _) => Render();
        _cv.MouseMove += (_, e) => { var i = Nearest(e.GetPosition(_cv).X); if (i != _hover) { _hover = i; Render(); } };
        _cv.MouseLeave += (_, _) => { _hover = -1; Render(); };
        _cv.MouseLeftButtonUp += (_, e) => { var i = Nearest(e.GetPosition(_cv).X); if (i >= 0) { _selected = i; Render(); ShowDetail(); } };
    }

    public void SetData(List<HistoryPoint> history)
    {
        _h = history;
        _selected = _h.Count - 1;
        Render(); ShowStats(); ShowDetail();
    }

    private double X(int i, double w) => _h.Count <= 1 ? w / 2 : 10 + (w - 20) * i / (_h.Count - 1);
    private static double Y(double score, double h) => 8 + (h - 16) * (1 - score / 100);
    private int Nearest(double x)
    {
        double w = _cv.ActualWidth; int best = -1; double bd = double.MaxValue;
        for (int i = 0; i < _h.Count; i++) { var d = Math.Abs(X(i, w) - x); if (d < bd) { bd = d; best = i; } }
        return bd <= Math.Max(18, (w / Math.Max(1, _h.Count)) / 2) ? best : -1;
    }

    // ------------------------------------------------------------------ chiffres clés
    private void ShowStats()
    {
        _stats.Children.Clear();
        void Stat(string label, string value, string color, string? sub = null)
        {
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Foreground = Br("#97A1B3") });
            var v = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Br(color) };
            v.Inlines.Add(new Run(value));
            if (sub != null) v.Inlines.Add(new Run("  " + sub) { FontSize = 11.5, FontWeight = FontWeights.Normal, Foreground = Br("#97A1B3") });
            sp.Children.Add(v);
            _stats.Children.Add(sp);
        }
        if (_h.Count == 0) { Stat(L.T("Score actuel"), "--", "#97A1B3"); return; }
        var cur = _h[^1].Score;
        Stat(L.T("Score actuel"), cur.ToString(), ScoreColor(cur), "/ 100");
        if (_h.Count > 1)
        {
            var d = cur - _h[^2].Score;
            Stat(L.T("Depuis la dernière"), d > 0 ? $"▲ +{d}" : d < 0 ? $"▼ {d}" : "= 0", d > 0 ? "#5BD48A" : d < 0 ? "#F87171" : "#97A1B3");
        }
        else Stat(L.T("Depuis la dernière"), "—", "#97A1B3");
        var avg = (int)Math.Round(_h.Average(x => x.Score));
        Stat(L.T("Moyenne"), avg.ToString(), ScoreColor(avg), L.F("{0} analyse(s)", _h.Count));
        Stat(L.T("Meilleur / pire"), $"{_h.Max(x => x.Score)} / {_h.Min(x => x.Score)}", "#E6E9EF");
    }

    // ------------------------------------------------------------------ détail d'une analyse
    private void ShowDetail()
    {
        if (_selected < 0 || _selected >= _h.Count) { _detail.Child = new TextBlock { Text = L.T("Aucune analyse enregistrée."), Foreground = Br("#97A1B3") }; return; }
        var p = _h[_selected];
        var sp = new StackPanel();
        var head = new DockPanel();
        var score = new TextBlock { FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Br(ScoreColor(p.Score)), VerticalAlignment = VerticalAlignment.Center };
        score.Inlines.Add(new Run(p.Score.ToString()));
        score.Inlines.Add(new Run(" / 100") { FontSize = 12, FontWeight = FontWeights.Normal, Foreground = Br("#97A1B3") });
        DockPanel.SetDock(score, Dock.Right); head.Children.Add(score);
        var title = new StackPanel();
        title.Children.Add(new TextBlock { Text = L.F("Analyse du {0:dddd d MMMM yyyy à HH:mm}", p.Date), FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = Br("#E6E9EF") });
        var info = ScoreLabel(p.Score);
        if (_selected > 0) { var d = p.Score - _h[_selected - 1].Score; info += d > 0 ? L.F(" · ▲ +{0} par rapport à l'analyse précédente", d) : d < 0 ? L.F(" · ▼ {0} par rapport à l'analyse précédente", d) : L.T(" · stable"); }
        title.Children.Add(new TextBlock { Text = info, FontSize = 12, Foreground = Br("#97A1B3"), Margin = new Thickness(0, 2, 0, 0) });
        head.Children.Add(title);
        sp.Children.Add(head);

        var badges = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        void Badge(string t, string fg, string bg) => badges.Children.Add(new Border { Background = Br(bg), CornerRadius = new CornerRadius(7), Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(0, 0, 6, 6), Child = new TextBlock { Text = t, Foreground = Br(fg), FontSize = 12 } });
        Badge(L.F("{0} critique(s)", p.Crit), "#F87171", "#3A1618");
        Badge(L.F("{0} à surveiller", p.Warn), "#FBBF24", "#33290F");
        Badge(L.F("{0} conseil(s)", p.Info), "#7FB0FF", "#172440");
        Badge($"{p.Ok} OK", "#5BD48A", "#14301F");
        sp.Children.Add(badges);

        if (p.Problems.Count > 0)
        {
            foreach (var pr in p.Problems)
            {
                var (fg, txt) = pr.StartsWith("crit|") ? ("#F87171", pr[5..]) : pr.StartsWith("warn|") ? ("#FBBF24", pr[5..]) : ("#7FB0FF", pr.Contains('|') ? pr[(pr.IndexOf('|') + 1)..] : pr);
                var tb = new TextBlock { FontSize = 12.5, Foreground = Br("#C3CAD6"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
                tb.Inlines.Add(new Run("●  ") { Foreground = Br(fg) });
                tb.Inlines.Add(new Run(txt));
                sp.Children.Add(tb);
            }
        }
        else if (p.Crit + p.Warn + p.Info == 0) sp.Children.Add(new TextBlock { Text = L.T("Aucun problème détecté lors de cette analyse."), FontSize = 12.5, Foreground = Br("#5BD48A") });
        else sp.Children.Add(new TextBlock { Text = L.T("Détail des problèmes non enregistré pour cette ancienne analyse."), FontSize = 12, Foreground = Br("#6B7590") });
        sp.Children.Add(new TextBlock { Text = L.T("Cliquez sur un point de la courbe pour voir une autre analyse."), FontSize = 11, Foreground = Br("#6B7590"), Margin = new Thickness(0, 8, 0, 0) });
        _detail.Child = sp;
    }

    // ------------------------------------------------------------------ dessin
    public void Render()
    {
        double w = _cv.ActualWidth, h = _cv.ActualHeight;
        if (w <= 0 || h <= 0) return;
        _cv.Children.Clear(); _axis.Children.Clear();

        // zones : bon (85-100), moyen (60-85), faible (0-60)
        foreach (var (lo, hi, col) in new[] { (85, 100, "#5BD48A"), (60, 85, "#FBBF24"), (0, 60, "#F87171") })
        {
            var c = Col(col);
            var r = new Rectangle { Width = w, Height = Y(lo, h) - Y(hi, h), Fill = new SolidColorBrush(Color.FromArgb(14, c.R, c.G, c.B)), IsHitTestVisible = false };
            Canvas.SetTop(r, Y(hi, h)); _cv.Children.Add(r);
        }
        foreach (var v in new[] { 0, 60, 85, 100 })
        {
            var y = Y(v, h);
            _cv.Children.Add(new Line { X1 = 0, X2 = w, Y1 = y, Y2 = y, Stroke = Br("#232A38"), StrokeThickness = 1, StrokeDashArray = v is 0 or 100 ? null : new DoubleCollection { 2, 4 } });
            var t = new TextBlock { Text = v.ToString(), FontSize = 10, Foreground = Br("#6B7590") };
            Canvas.SetLeft(t, 0); Canvas.SetTop(t, y - 7); _axis.Children.Add(t);
        }

        _first.Text = _h.Count > 0 ? $"{_h[0].Date:dd/MM/yyyy HH:mm}" : L.T("Aucune analyse enregistrée.");
        _last.Text = _h.Count > 1 ? $"{_h[^1].Date:dd/MM/yyyy HH:mm}" : "";
        if (_h.Count == 0) return;

        var pts = _h.Select((p, i) => new Point(X(i, w), Y(p.Score, h))).ToList();
        var accent = Col("#7FB0FF");
        if (pts.Count >= 2)
        {
            if (Look.A.FillLevel > 0) _cv.Children.Add(new Path
            {
                Data = Look.Curve(pts, h, true), IsHitTestVisible = false,
                Fill = new LinearGradientBrush(Color.FromArgb((byte)(Look.A.FillLevel == 2 ? 125 : 70), accent.R, accent.G, accent.B), Color.FromArgb(0, accent.R, accent.G, accent.B), 90),
            });
            _cv.Children.Add(new Path
            {
                Data = Look.Curve(pts, h, false), Stroke = new SolidColorBrush(accent), StrokeThickness = Look.A.CurveThick, IsHitTestVisible = false,
                StrokeLineJoin = PenLineJoin.Round, Effect = Look.A.CurveGlow ? new DropShadowEffect { Color = accent, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.5 } : null,
            });
        }
        bool labels = _h.Count <= 12;
        for (int i = 0; i < pts.Count; i++)
        {
            var s = _h[i].Score; var c = Br(ScoreColor(s));
            bool big = i == _selected || i == _hover;
            double r = big ? 7 : 5;
            if (i == _selected)
            {
                var halo = new Ellipse { Width = 22, Height = 22, Fill = new SolidColorBrush(Color.FromArgb(55, 127, 176, 255)), IsHitTestVisible = false };
                Canvas.SetLeft(halo, pts[i].X - 11); Canvas.SetTop(halo, pts[i].Y - 11); _cv.Children.Add(halo);
            }
            var dot = new Ellipse { Width = r * 2, Height = r * 2, Fill = c, Stroke = Br("#0E1116"), StrokeThickness = 2, IsHitTestVisible = false };
            Canvas.SetLeft(dot, pts[i].X - r); Canvas.SetTop(dot, pts[i].Y - r); _cv.Children.Add(dot);
            if (labels || big)
            {
                var t = new TextBlock { Text = s.ToString(), FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = c, IsHitTestVisible = false };
                t.Measure(new Size(100, 100));
                Canvas.SetLeft(t, pts[i].X - t.DesiredSize.Width / 2); Canvas.SetTop(t, Math.Max(-4, pts[i].Y - 22)); _cv.Children.Add(t);
            }
        }

        // survol : petite bulle
        if (_hover >= 0 && _hover < _h.Count)
        {
            var p = _h[_hover];
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = $"{p.Date:dd/MM/yyyy HH:mm}", FontSize = 11, Foreground = Br("#97A1B3") });
            var tb = new TextBlock { FontSize = 13, Foreground = Br("#E6E9EF") };
            tb.Inlines.Add(new Run($"{p.Score} / 100") { FontWeight = FontWeights.SemiBold, Foreground = Br(ScoreColor(p.Score)) });
            tb.Inlines.Add(new Run(L.F("   {0} crit. · {1} à surv. · {2} cons.", p.Crit, p.Warn, p.Info)));
            body.Children.Add(tb);
            body.Children.Add(new TextBlock { Text = L.T("Cliquez pour le détail"), FontSize = 10.5, Foreground = Br("#6B7590") });
            var tip = new Border
            {
                Background = Br("#EE0E1116"), BorderBrush = Br("#2E3647"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6), Child = body, IsHitTestVisible = false,
                Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.5, Color = Colors.Black },
            };
            tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var x = pts[_hover].X; var tw = tip.DesiredSize.Width;
            Canvas.SetLeft(tip, x + 14 + tw > w ? x - 14 - tw : x + 14);
            Canvas.SetTop(tip, Math.Min(h - tip.DesiredSize.Height, Math.Max(0, pts[_hover].Y - tip.DesiredSize.Height / 2)));
            _cv.Children.Add(tip);
        }
    }
}
