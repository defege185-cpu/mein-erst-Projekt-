using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DashboardPC.UI;

/// <summary>Réglages d'apparence (enregistrés dans parametres.json).</summary>
public sealed class Appearance
{
    public string Theme { get; set; } = "dark";        // dark, navy, graphite, black, light
    public string Accent { get; set; } = "blue";       // blue, violet, green, orange, pink, cyan
    public string Backdrop { get; set; } = "none";     // none, mica, acrylic (Windows 11)
    public int Opacity { get; set; } = 85;             // opacité des cartes avec l'effet verre (%)
    public double BarThick { get; set; } = 6;          // barres (disques, catégories, en-tête)
    public bool BarRound { get; set; } = true;
    public string CurveStyle { get; set; } = "smooth"; // smooth, straight, step
    public double CurveThick { get; set; } = 2.2;
    public bool CurveFill { get; set; } = true;
    public bool CurveGlow { get; set; } = true;
    public double RingThick { get; set; } = 5;         // anneaux des jauges
    public string BarStyle { get; set; } = "solid";    // solid, gradient, segments
    public bool RingDash { get; set; }                  // anneaux en pointillés
    public bool RingRoundCap { get; set; } = true;
    public int FillLevel { get; set; } = 1;             // dégradé sous les courbes : 0 aucun, 1 léger, 2 fort
    public bool CurvePoints { get; set; }               // points sur les courbes
    public string HeadStyle { get; set; } = "bar";      // santé du PC dans l'en-tête : bar, ring
}

/// <summary>
/// Thèmes : toutes les couleurs de l'interface sont écrites dans la palette sombre d'origine ;
/// Look.Map les remplace par celles du thème, de l'accent et de la transparence choisis.
/// </summary>
public static class Look
{
    public static Appearance A { get; private set; } = new();
    private static Dictionary<string, string> _map = new();

    public static readonly (string Id, string Hex)[] Accents =
        [("blue", "#2F6FED"), ("indigo", "#4F46E5"), ("violet", "#7C3AED"), ("magenta", "#C026D3"), ("pink", "#DB2777"), ("red", "#DC2626"),
         ("orange", "#EA580C"), ("amber", "#D97706"), ("lime", "#65A30D"), ("green", "#16A34A"), ("teal", "#0D9488"), ("cyan", "#0891B2")];

    // Clés : palette d'origine. Ordre des valeurs : dark, navy, graphite, black, light
    private static readonly Dictionary<string, string[]> Palettes = new()
    {
        ["#0E1116"] = ["#0E1116", "#0B1220", "#1C1F26", "#000000", "#EEF1F6"],   // fond de la fenêtre
        ["#161A22"] = ["#161A22", "#111B2E", "#252932", "#0B0B0D", "#FFFFFF"],   // cartes
        ["#242B39"] = ["#242B39", "#1E2B45", "#333845", "#1C1C21", "#DCE1EA"],   // bord des cartes
        ["#1B2130"] = ["#1B2130", "#16223A", "#2C313C", "#141418", "#EEF1F6"],   // pastilles
        ["#232A38"] = ["#232A38", "#1D2A44", "#343A47", "#1A1A20", "#E2E6EE"],   // fond des barres et anneaux
        ["#12161D"] = ["#12161D", "#0E182A", "#20242C", "#070708", "#F6F8FB"],
        ["#0A0C10"] = ["#0A0C10", "#08101E", "#181B21", "#000000", "#FFFFFF"],   // champs, journal
        ["#0B0E13"] = ["#0B0E13", "#091020", "#181B21", "#000000", "#E6EAF1"],   // barre d'état
        ["#1F2633"] = ["#1F2633", "#1A2640", "#2E333E", "#17171C", "#E8ECF2"],
        ["#2A3242"] = ["#2A3242", "#263450", "#3A404D", "#24242B", "#D3D9E3"],
        ["#2E3647"] = ["#2E3647", "#2B3A58", "#404757", "#2A2A32", "#CDD4DF"],
        ["#252C3B"] = ["#252C3B", "#1E2C48", "#353B49", "#1C1C22", "#DCE3EE"],   // boutons
        ["#3A4356"] = ["#3A4356", "#34466A", "#4A5263", "#34343D", "#B8C1CF"],
        ["#566078"] = ["#566078", "#4A5E86", "#5E687C", "#4A4A55", "#9AA5B6"],
        ["#E6E9EF"] = ["#E6E9EF", "#E6EAF2", "#EEF0F4", "#ECECEF", "#141922"],   // texte
        ["#C3CAD6"] = ["#C3CAD6", "#C3CCDC", "#CDD2DB", "#C6C6CC", "#2E3645"],
        ["#AEB6C6"] = ["#AEB6C6", "#AEB9CE", "#B9BFCB", "#B0B0B8", "#3E4757"],
        ["#97A1B3"] = ["#97A1B3", "#93A0B8", "#A3AAB7", "#96969F", "#5D6779"],   // texte secondaire
        ["#6B7590"] = ["#6B7590", "#66749A", "#7A8293", "#6A6A75", "#7A8496"],
        ["#8FA0B8"] = ["#8FA0B8", "#8FA2C2", "#A0AABB", "#909099", "#3E4757"],
        ["#3A1618"] = ["#3A1618", "#3A1620", "#4A2326", "#2A0E10", "#FDE4E4"],   // fonds des pastilles d'état
        ["#33290F"] = ["#33290F", "#332A14", "#43381C", "#241C08", "#FDF2D5"],
        ["#172440"] = ["#172440", "#16264A", "#26344F", "#0E1830", "#E2ECFF"],
        ["#14301F"] = ["#14301F", "#123024", "#22402E", "#0A2014", "#DDF4E6"],
        ["#E00E1116"] = ["#E00E1116", "#E00B1220", "#E01C1F26", "#E0000000", "#E0EEF1F6"],
        ["#EE0E1116"] = ["#EE0E1116", "#EE0B1220", "#EE1C1F26", "#EE000000", "#F5FFFFFF"],
    };
    // Couleurs d'état plus foncées sur fond clair (lisibles)
    private static readonly Dictionary<string, string> LightStatus = new()
    {
        ["#5BD48A"] = "#15803D", ["#FBBF24"] = "#B45309", ["#F87171"] = "#DC2626", ["#97A1B3"] = "#5D6779",
    };
    public static readonly string[] Themes = ["dark", "navy", "graphite", "black", "aubergine", "forest", "ocean", "wine", "light", "sand"];

    /// <summary>Thèmes calculés à partir de trois couleurs : fond, cartes, bordures (null = thème écrit ci-dessus).</summary>
    private static readonly Dictionary<string, (string Bg, string Card, string Hi, bool Light)> Generated = new()
    {
        ["aubergine"] = ("#130E1C", "#1C1529", "#33274A", false),
        ["forest"] = ("#0B1410", "#121F18", "#22382B", false),
        ["ocean"] = ("#071519", "#0D2026", "#1A3A43", false),
        ["wine"] = ("#170B0F", "#221218", "#40222D", false),
        ["sand"] = ("#F3EEE6", "#FFFDF9", "#E2D8C8", true),
    };

    /// <summary>L'effet verre (Mica / Acrylique) existe à partir de Windows 11 22H2.</summary>
    public static bool BackdropSupported => Environment.OSVersion.Version.Build >= 22621;
    public static bool Glass => A.Backdrop != "none" && BackdropSupported;
    public static bool IsLight => A.Theme is "light" or "sand";

    public static void Init(Appearance? a)
    {
        A = a ?? new Appearance();
        _map = new(StringComparer.OrdinalIgnoreCase);
        if (Generated.TryGetValue(A.Theme, out var gen))
        {
            foreach (var (k, v) in Palettes) _map[k] = v[gen.Light ? 4 : 0];
            Color C(string h) => (Color)ColorConverter.ConvertFromString(h);
            Color gbg = C(gen.Bg), card = C(gen.Card), hi = C(gen.Hi);
            void Set(string key, Color c) => _map[key] = Hex(c);
            Set("#0E1116", gbg); Set("#161A22", card); Set("#242B39", hi);
            Set("#1B2130", Blend(hi, card, 0.45)); Set("#232A38", Blend(hi, card, 0.65)); Set("#12161D", Blend(card, gbg, 0.5));
            Set("#0A0C10", gen.Light ? Colors.White : Blend(gbg, Colors.Black, 0.7)); Set("#0B0E13", Blend(gbg, gen.Light ? hi : Colors.Black, 0.85));
            Set("#1F2633", Blend(hi, card, 0.5)); Set("#2A3242", Blend(hi, gen.Light ? card : Colors.White, 0.9)); Set("#2E3647", Blend(hi, gen.Light ? card : Colors.White, 0.85));
            Set("#252C3B", Blend(hi, card, 0.75)); Set("#3A4356", Blend(hi, gen.Light ? Colors.Black : Colors.White, 0.8)); Set("#566078", Blend(hi, gen.Light ? Colors.Black : Colors.White, 0.65));
            _map["#E00E1116"] = "#E0" + gen.Bg[1..]; _map["#EE0E1116"] = gen.Light ? "#F5FFFFFF" : "#EE" + gen.Bg[1..];
        }
        else
        {
            string[] written = ["dark", "navy", "graphite", "black", "light"];   // ordre des colonnes de Palettes
            int ti = Math.Max(0, Array.IndexOf(written, A.Theme));
            foreach (var (k, v) in Palettes) _map[k] = v[ti];
        }
        if (IsLight) foreach (var (k, v) in LightStatus) _map[k] = v;

        var accent = Accents.FirstOrDefault(x => x.Id == A.Accent).Hex ?? Accents[0].Hex;
        var bg = (Color)ColorConverter.ConvertFromString(_map["#0E1116"]);
        var ac = (Color)ColorConverter.ConvertFromString(accent);
        _map["#2F6FED"] = accent;                                                     // boutons principaux, logo
        _map["#22345A"] = IsLight ? accent : Hex(Blend(ac, bg, 0.38));                // onglet et pastille sélectionnés
        _map["#7FB0FF"] = IsLight ? Hex(Blend(ac, Colors.Black, 0.85)) : Hex(Blend(ac, Colors.White, 0.55)); // liens

        if (Glass)
        {
            // fond très transparent (l'effet de Windows apparaît), cartes selon le réglage
            byte card = (byte)(255 * Math.Clamp(A.Opacity, 30, 100) / 100);
            byte back = (byte)(card * 0.45);
            foreach (var key in new[] { "#0E1116", "#0B0E13" }) _map[key] = WithAlpha(_map[key], back);
            foreach (var key in new[] { "#161A22", "#12161D" }) _map[key] = WithAlpha(_map[key], card);
        }
    }

    private static Color Blend(Color a, Color b, double t) =>
        Color.FromRgb((byte)(a.R * t + b.R * (1 - t)), (byte)(a.G * t + b.G * (1 - t)), (byte)(a.B * t + b.B * (1 - t)));
    private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    private static string WithAlpha(string hex, byte a) { var c = (Color)ColorConverter.ConvertFromString(hex); return $"#{a:X2}{c.R:X2}{c.G:X2}{c.B:X2}"; }

    public static string Map(string hex) => _map.TryGetValue(hex, out var v) ? v : hex;

    /// <summary>Applique le thème à l'interface XAML (couleurs écrites en dur).</summary>
    public static string MapXaml(string xaml)
    {
        xaml = Regex.Replace(xaml, "#[0-9A-Fa-f]{8}\\b|#[0-9A-Fa-f]{6}\\b", m => Map(m.Value));
        if (IsLight)
            xaml = xaml.Replace("<Setter Property=\"Foreground\" Value=\"White\"/>\n      <Setter Property=\"Background\" Value=\"" + Map("#252C3B") + "\"/>",
                                "<Setter Property=\"Foreground\" Value=\"#141922\"/>\n      <Setter Property=\"Background\" Value=\"" + Map("#252C3B") + "\"/>");
        return xaml;
    }

    // ------------------------------------------------------------------ effet verre de Windows 11
    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int L, R, T, B; }
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins m);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Barre de titre sombre ou claire, et effet Mica / Acrylique si choisi.</summary>
    public static void ApplyWindowEffects(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            int dark = IsLight ? 0 : 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));                 // DWMWA_USE_IMMERSIVE_DARK_MODE
            if (!Glass) return;
            HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor = Colors.Transparent;
            var m = new Margins { L = -1, R = -1, T = -1, B = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref m);
            int type = A.Backdrop switch { "acrylic" => 3, "tabbed" => 4, _ => 2 };      // Acrylique / Mica Alt / Mica
            DwmSetWindowAttribute(hwnd, 38, ref type, sizeof(int));                   // DWMWA_SYSTEMBACKDROP_TYPE
        }
        catch { }
    }

    // ------------------------------------------------------------------ courbes
    /// <summary>Tracé d'une courbe selon le style choisi : lissée, droite ou en escalier.</summary>
    public static StreamGeometry Curve(IReadOnlyList<Point> p, double h, bool close)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(close ? new Point(p[0].X, h) : p[0], close, close);
            if (close) ctx.LineTo(p[0], true, false);
            for (int i = 0; i < p.Count - 1; i++)
            {
                var p0 = p[Math.Max(0, i - 1)]; var p1 = p[i]; var p2 = p[i + 1]; var p3 = p[Math.Min(p.Count - 1, i + 2)];
                switch (A.CurveStyle)
                {
                    case "straight": ctx.LineTo(p2, true, true); break;
                    case "step": ctx.LineTo(new Point(p2.X, p1.Y), true, false); ctx.LineTo(p2, true, false); break;
                    default:
                        var c1 = new Point(p1.X + (p2.X - p0.X) / 6, Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6, 0, h));
                        var c2 = new Point(p2.X - (p3.X - p1.X) / 6, Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6, 0, h));
                        ctx.BezierTo(c1, c2, p2, true, true);
                        break;
                }
            }
            if (close) ctx.LineTo(new Point(p[^1].X, h), true, false);
        }
        g.Freeze();
        return g;
    }

    public static CornerRadius BarRadius(double h) => new(A.BarRound ? h / 2 : Math.Min(1.5, h / 4));
}
