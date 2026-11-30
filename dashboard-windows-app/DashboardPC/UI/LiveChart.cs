using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using DashboardPC.Core;
using Path = System.Windows.Shapes.Path;

namespace DashboardPC.UI;

/// <summary>
/// Graphique d'activité moderne : courbes lissées, dégradé sous chaque courbe, point lumineux sur la dernière valeur,
/// lignes de repère discrètes, valeurs au survol. Un clic sur « Processeur », « Mémoire » ou « Carte graphique »
/// affiche la courbe seule avec ses statistiques ; « Tout » remet les trois courbes.
/// </summary>
public sealed class LiveChart
{
    private sealed class Series
    {
        public required string Name, Color;
        public readonly List<double> Data = new();
        public Path Line = null!, Fill = null!;
        public Ellipse Dot = null!, Halo = null!;
        public Border Chip = null!;
    }

    private readonly Canvas _cv, _axis;
    private readonly StackPanel _chips;
    private readonly TextBlock _stats;
    private readonly int _slots;
    private readonly List<Series> _series = new();
    private Series? _selected;
    private Border _allChip = null!;
    private readonly Line _cursor;
    private readonly Border _tip;
    private readonly StackPanel _tipBody;
    private double? _hoverX;
    private readonly Func<double, string> _fmt;
    private readonly bool _auto;
    private readonly double _minScale;
    private double _scale = 100;
    public string AllLabel { get; init; } = L.T("les trois courbes");

    private static readonly BrushConverter Bc = new();
    private static Brush Br(string hex) => (Brush)Bc.ConvertFromString(hex)!;
    private static Color Col(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    /// <param name="fmt">Affichage d'une valeur (par défaut « 12 % »).</param>
    /// <param name="autoScale">Échelle automatique (débit réseau) au lieu de 0 à 100 %.</param>
    public LiveChart(Canvas canvas, Canvas axis, StackPanel chips, TextBlock stats, int slots, Func<double, string>? fmt = null, bool autoScale = false, double minScale = 100)
    {
        _cv = canvas; _axis = axis; _chips = chips; _stats = stats; _slots = slots;
        _fmt = fmt ?? (v => $"{v:0} %"); _auto = autoScale; _minScale = minScale;
        _cursor = new Line { Stroke = Br("#6B7590"), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 }, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _tipBody = new StackPanel();
        _tip = new Border
        {
            Background = Br("#EE0E1116"), BorderBrush = Br("#2E3647"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7), Child = _tipBody, Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.5, Color = Colors.Black },
        };
        _allChip = Chip(L.T("Tout"), null);
        _chips.Children.Add(_allChip);
        _cv.SizeChanged += (_, _) => Render();
        _cv.MouseMove += (_, e) => { _hoverX = e.GetPosition(_cv).X; Render(); };
        _cv.MouseLeave += (_, _) => { _hoverX = null; Render(); };
        _cv.MouseLeftButtonUp += (_, _) => Select(null);
    }

    public void Add(string name, string color)
    {
        var s = new Series { Name = name, Color = color };
        s.Chip = Chip(name, s);
        _chips.Children.Add(s.Chip);
        _series.Add(s);
        Select(_selected);
    }

    public void Push(string name, double value)
    {
        var s = _series.First(x => x.Name == name);
        s.Data.Add(_auto ? Math.Max(0, value) : Math.Clamp(value, 0, 100));
        while (s.Data.Count > _slots) s.Data.RemoveAt(0);
    }

    // ------------------------------------------------------------------ boutons de sélection
    private Border Chip(string text, Series? s)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        if (s != null) sp.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Br(s.Color), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var b = new Border
        {
            Child = sp, CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(6, 0, 0, 0),
            BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = s == null ? L.T("Afficher ") + AllLabel : L.F("Afficher seulement la courbe « {0} »", text),
        };
        b.MouseLeftButtonUp += (_, e) => { Select(s); e.Handled = true; };
        return b;
    }

    private void Select(Series? s)
    {
        _selected = s;
        foreach (var (chip, ser) in _series.Select(x => (x.Chip, (Series?)x)).Append((_allChip, null)))
        {
            bool on = ser == _selected;
            var col = ser?.Color ?? "#7FB0FF";
            chip.Background = on ? new SolidColorBrush(Col(col)) { Opacity = 0.18 } : Br("#1B2130");
            chip.BorderBrush = on ? Br(col) : Br("#2A3242");
            ((TextBlock)((StackPanel)chip.Child).Children[^1]).Foreground = on ? Br("#FFFFFF") : Br("#AEB6C6");
        }
        Render();
    }

    // ------------------------------------------------------------------ dessin
    internal static StreamGeometry Smooth(IReadOnlyList<Point> p, double h, bool close)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(close ? new Point(p[0].X, h) : p[0], close, close);
            if (close) ctx.LineTo(p[0], true, false);
            for (int i = 0; i < p.Count - 1; i++)
            {
                // Catmull-Rom converti en courbes de Bézier, bornées pour ne pas sortir du graphique
                var p0 = p[Math.Max(0, i - 1)]; var p1 = p[i]; var p2 = p[i + 1]; var p3 = p[Math.Min(p.Count - 1, i + 2)];
                var c1 = new Point(p1.X + (p2.X - p0.X) / 6, Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6, 0, h));
                var c2 = new Point(p2.X - (p3.X - p1.X) / 6, Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6, 0, h));
                ctx.BezierTo(c1, c2, p2, true, true);
            }
            if (close) { ctx.LineTo(new Point(p[^1].X, h), true, false); }
        }
        g.Freeze();
        return g;
    }

    public void Render()
    {
        double w = _cv.ActualWidth, h = _cv.ActualHeight;
        if (w <= 0 || h <= 0) return;
        _cv.Children.Clear(); _axis.Children.Clear();

        var visible = _selected == null ? _series : _series.Where(s => s == _selected).ToList();
        if (_auto)
        {
            // échelle « ronde » juste au-dessus de la plus grande valeur affichée
            var max = Math.Max(_minScale, visible.SelectMany(x => x.Data).DefaultIfEmpty(0).Max() * 1.1);
            var mag = Math.Pow(10, Math.Floor(Math.Log10(max)));
            _scale = new[] { 1, 2, 2.5, 5, 10 }.Select(m => m * mag).First(v => v >= max);
        }
        double Y(double v) => h - (h - 2) * Math.Min(v, _scale) / _scale - 1;

        // lignes de repère pointillées et graduations
        foreach (var pct in new[] { 0, 25, 50, 75, 100 })
        {
            var v = _scale * pct / 100;
            var y = h - h * pct / 100.0;
            _cv.Children.Add(new Line { X1 = 0, X2 = w, Y1 = y, Y2 = y, Stroke = Br(pct == 0 ? "#2A3242" : "#1F2633"), StrokeThickness = 1, StrokeDashArray = pct == 0 ? null : new DoubleCollection { 2, 4 } });
            if (pct % 50 != 0 && _axis.ActualWidth < 50 && _auto) continue;
            var t = new TextBlock { Text = _fmt(v), FontSize = 10, Foreground = Br("#6B7590") };
            Canvas.SetLeft(t, 0); Canvas.SetTop(t, y - 7);
            _axis.Children.Add(t);
        }

        double step = w / Math.Max(1, _slots - 1);
        foreach (var s in visible)
        {
            if (s.Data.Count < 2) continue;
            double x0 = w - (s.Data.Count - 1) * step;
            var pts = s.Data.Select((v, i) => new Point(x0 + i * step, Y(v))).ToList();
            var c = Col(s.Color);
            bool single = _selected != null;
            var fill = new Path
            {
                Data = Smooth(pts, h, true), IsHitTestVisible = false,
                Fill = new LinearGradientBrush(Color.FromArgb((byte)(single ? 110 : 55), c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B), 90),
            };
            var line = new Path
            {
                Data = Smooth(pts, h, false), Stroke = new SolidColorBrush(c), StrokeThickness = single ? 2.6 : 2,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false,
                Effect = new DropShadowEffect { Color = c, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.55 },
            };
            _cv.Children.Add(fill); _cv.Children.Add(line);
            var last = pts[^1];
            var halo = new Ellipse { Width = 16, Height = 16, Fill = new SolidColorBrush(Color.FromArgb(60, c.R, c.G, c.B)), IsHitTestVisible = false };
            var dot = new Ellipse { Width = 8, Height = 8, Fill = Br("#0E1116"), Stroke = new SolidColorBrush(c), StrokeThickness = 2.5, IsHitTestVisible = false };
            Canvas.SetLeft(halo, last.X - 8); Canvas.SetTop(halo, last.Y - 8);
            Canvas.SetLeft(dot, last.X - 4); Canvas.SetTop(dot, last.Y - 4);
            _cv.Children.Add(halo); _cv.Children.Add(dot);
        }

        // statistiques
        _stats.Inlines.Clear();
        if (_selected is { } one && one.Data.Count > 0)
        {
            _stats.Inlines.Add(new System.Windows.Documents.Run(one.Name + "   ") { Foreground = Br(one.Color), FontWeight = FontWeights.SemiBold });
            _stats.Inlines.Add(new System.Windows.Documents.Run(L.F("actuel {0}   ·   moyenne {1}   ·   minimum {2}   ·   maximum {3}", _fmt(one.Data[^1]), _fmt(one.Data.Average()), _fmt(one.Data.Min()), _fmt(one.Data.Max()))));
        }
        else
        {
            foreach (var s in _series.Where(x => x.Data.Count > 0))
            {
                _stats.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = Br(s.Color) });
                _stats.Inlines.Add(new System.Windows.Documents.Run($"{s.Name} {_fmt(s.Data[^1])}     "));
            }
            _stats.Inlines.Add(new System.Windows.Documents.Run(L.T("· cliquez sur un bouton pour une courbe seule")) { Foreground = Br("#6B7590") });
        }

        // survol : ligne verticale et valeurs à cet instant
        if (_hoverX is double hx && hx >= 0 && hx <= w)
        {
            var rows = new List<(string Name, string Color, double Value)>();
            int age = 0;
            foreach (var s in visible)
            {
                if (s.Data.Count == 0) continue;
                double x0 = w - (s.Data.Count - 1) * step;
                int i = (int)Math.Round((hx - x0) / step);
                if (i < 0 || i >= s.Data.Count) continue;
                rows.Add((s.Name, s.Color, s.Data[i]));
                age = s.Data.Count - 1 - i;
            }
            if (rows.Count > 0)
            {
                double sx = w - age * step;
                _cursor.X1 = _cursor.X2 = sx; _cursor.Y1 = 0; _cursor.Y2 = h; _cursor.Visibility = Visibility.Visible;
                _cv.Children.Add(_cursor);
                _tipBody.Children.Clear();
                _tipBody.Children.Add(new TextBlock { Text = age == 0 ? L.T("maintenant") : L.F("il y a {0} s", age), FontSize = 11, Foreground = Br("#97A1B3"), Margin = new Thickness(0, 0, 0, 4) });
                foreach (var r in rows)
                {
                    var tb = new TextBlock { FontSize = 12.5, Foreground = Br("#E6E9EF") };
                    tb.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = Br(r.Color) });
                    tb.Inlines.Add(new System.Windows.Documents.Run($"{r.Name}  "));
                    tb.Inlines.Add(new System.Windows.Documents.Run(_fmt(r.Value)) { FontWeight = FontWeights.SemiBold });
                    _tipBody.Children.Add(tb);
                    var cy = Y(r.Value);
                    var mark = new Ellipse { Width = 9, Height = 9, Fill = Br(r.Color), Stroke = Br("#0E1116"), StrokeThickness = 2, IsHitTestVisible = false };
                    Canvas.SetLeft(mark, sx - 4.5); Canvas.SetTop(mark, cy - 4.5);
                    _cv.Children.Add(mark);
                }
                _tip.Visibility = Visibility.Visible;
                _tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var tw = _tip.DesiredSize.Width;
                Canvas.SetLeft(_tip, sx + 12 + tw > w ? sx - 12 - tw : sx + 12);
                Canvas.SetTop(_tip, 4);
                _cv.Children.Add(_tip);
            }
        }
    }
}
