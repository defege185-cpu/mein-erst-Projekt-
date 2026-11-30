using System.Text.RegularExpressions;

namespace DashboardPC.Core;

/// <summary>Badge de marque affiché sous une jauge (nom de la marque dans sa couleur ; pas de logo officiel).</summary>
public sealed record BrandTag(string Text, string Bg, string Fg = "#FFFFFF");

/// <summary>Reconnaît les marques des composants à partir des noms et identifiants fournis par Windows.</summary>
public static class Brands
{
    private static BrandTag Tech(string t) => new(t, "#2A3242", "#C3CAD6");   // badge neutre (SSD, NVMe, DDR5...)

    private static readonly (string Pattern, BrandTag Tag)[] Makers =
    [
        (@"\bROG\b|Republic of Gamers", new("ROG", "#D10024")),
        (@"\bTUF\b", new("TUF GAMING", "#F5A623", "#111111")),
        (@"\bSTRIX\b", new("STRIX", "#D10024")),
        (@"\bPRIME\b", new("PRIME", "#3A6EA5")),
        (@"\bAORUS\b", new("AORUS", "#F26522")),
        (@"\bMEG\b", new("MEG", "#E60012")), (@"\bMPG\b", new("MPG", "#E60012")), (@"\bMAG\b", new("MAG", "#E60012")),
        (@"ASUS|ASUSTeK", new("ASUS", "#0A3C78")),
        (@"Micro-Star|\bMSI\b", new("MSI", "#E60012")),
        (@"GIGABYTE", new("GIGABYTE", "#1D1D1D", "#F26522")),
        (@"ASRock", new("ASRock", "#0B67B2")),
        (@"\bZOTAC\b", new("ZOTAC", "#FFCC00", "#111111")),
        (@"\bEVGA\b", new("EVGA", "#1D1D1D", "#E8E8E8")),
        (@"\bPNY\b", new("PNY", "#FFD200", "#111111")),
        (@"Palit", new("Palit", "#00A0E9")), (@"Gainward", new("Gainward", "#0A2F6B")),
        (@"\bKFA2\b|GALAX", new("GALAX", "#5B2D8E")),
        (@"Sapphire", new("SAPPHIRE", "#00599C")), (@"PowerColor", new("PowerColor", "#C8102E")), (@"\bXFX\b", new("XFX", "#1D1D1D", "#7AC143")),
        (@"\bDell\b", new("DELL", "#007DB8")), (@"Hewlett|\bHP\b", new("HP", "#0096D6")), (@"Lenovo", new("Lenovo", "#E2231A")),
        (@"\bAcer\b", new("acer", "#83B81A", "#111111")), (@"Alienware", new("ALIENWARE", "#1D1D1D", "#00D2FF")), (@"Razer", new("RAZER", "#111111", "#44D62C")),
        (@"Samsung", new("SAMSUNG", "#1428A0")),
        (@"Kingston", new("Kingston", "#C8102E")),
        (@"Corsair", new("CORSAIR", "#111111", "#FFD100")),
        (@"G\.?\s?SKILL", new("G.SKILL", "#B0121A")),
        (@"Crucial|Ballistix", new("Crucial", "#0072CE")),
        (@"Micron", new("Micron", "#0072CE")),
        (@"\bWDC?\b|Western Digital|WD_BLACK|WD Blue", new("WD", "#1D1D1D", "#FFFFFF")),
        (@"Seagate|FireCuda|BarraCuda", new("SEAGATE", "#6EBE49", "#111111")),
        (@"SanDisk", new("SanDisk", "#E31B23")),
        (@"Toshiba|KIOXIA", new("KIOXIA", "#E60012")),
        (@"SK ?hynix|Hynix", new("SK hynix", "#E2231A")),
        (@"Lexar", new("Lexar", "#003B71")), (@"Sabrent", new("SABRENT", "#1D1D1D", "#E8E8E8")),
        (@"ADATA|\bXPG\b", new("XPG", "#C8102E")), (@"Patriot|Viper", new("PATRIOT", "#C8102E")),
        (@"\bTeam\b|T-FORCE|TEAMGROUP", new("TEAMGROUP", "#D71920")), (@"Netac", new("Netac", "#0063AF")),
        (@"Intel.*SSD|\bOptane\b", new("intel", "#0068B5")),
    ];

    /// <summary>Codes des fabricants de mémoire (JEDEC) que Windows renvoie parfois à la place du nom.</summary>
    private static readonly Dictionary<string, string> JedecRam = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0198"] = "Kingston", ["9801"] = "Kingston", ["029E"] = "Corsair", ["9E02"] = "Corsair", ["04CD"] = "G.Skill", ["CD04"] = "G.Skill",
        ["CE00"] = "Samsung", ["00CE"] = "Samsung", ["859B"] = "Crucial", ["9B85"] = "Crucial", ["AD00"] = "SK hynix", ["00AD"] = "SK hynix",
        ["2C00"] = "Micron", ["002C"] = "Micron", ["04EF"] = "Team", ["EF04"] = "Team", ["0B02"] = "Patriot", ["8551"] = "Qimonda",
        ["04CB"] = "ADATA", ["CB04"] = "ADATA",
    };

    /// <summary>Fabricants de cartes graphiques (identifiant « SUBSYS » du périphérique).</summary>
    private static readonly Dictionary<string, string> GpuVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1043"] = "ASUS", ["1462"] = "MSI", ["19DA"] = "ZOTAC", ["1458"] = "GIGABYTE", ["3842"] = "EVGA", ["196E"] = "PNY", ["1569"] = "Palit",
        ["10B0"] = "Gainward", ["1B4C"] = "GALAX", ["1682"] = "XFX", ["148C"] = "PowerColor", ["1DA2"] = "Sapphire", ["1849"] = "ASRock",
        ["1028"] = "Dell", ["103C"] = "HP", ["17AA"] = "Lenovo", ["1025"] = "Acer",
    };

    private static void AddMakers(List<BrandTag> list, string text)
    {
        foreach (var (pat, tag) in Makers)
            if (Regex.IsMatch(text, pat, RegexOptions.IgnoreCase) && !list.Any(t => t.Text == tag.Text)) list.Add(tag);
    }

    public static List<BrandTag> Cpu(string name)
    {
        var l = new List<BrandTag>();
        if (Regex.IsMatch(name, "Intel", RegexOptions.IgnoreCase))
        {
            l.Add(new("intel", "#0068B5"));
            var m = Regex.Match(name, @"Core\s*\(TM\)\s*(i\d)|Core\s*(Ultra\s*\d)|\b(i[3579])-\d", RegexOptions.IgnoreCase);
            if (m.Success) l.Add(new("CORE " + (m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value).ToUpperInvariant(), "#00285A", "#7FC8FF"));
        }
        else if (Regex.IsMatch(name, "AMD", RegexOptions.IgnoreCase))
        {
            l.Add(new("AMD", "#111111", "#FFFFFF"));
            var m = Regex.Match(name, @"Ryzen\s*(\d+)", RegexOptions.IgnoreCase);
            if (m.Success) l.Add(new("RYZEN " + m.Groups[1].Value, "#ED1C24"));
        }
        else if (Regex.IsMatch(name, "Snapdragon|Qualcomm", RegexOptions.IgnoreCase)) l.Add(new("Snapdragon", "#3253DC"));
        return l;
    }

    public static List<BrandTag> Gpu(string name, string pnpId)
    {
        var l = new List<BrandTag>();
        if (Regex.IsMatch(name, "NVIDIA|GeForce", RegexOptions.IgnoreCase))
        {
            l.Add(new("NVIDIA", "#76B900", "#111111"));
            if (Regex.IsMatch(name, @"\bRTX\b")) l.Add(new("GeForce RTX", "#111111", "#76B900"));
            else if (Regex.IsMatch(name, @"\bGTX\b")) l.Add(new("GeForce GTX", "#111111", "#76B900"));
        }
        else if (Regex.IsMatch(name, "Radeon|AMD", RegexOptions.IgnoreCase)) { l.Add(new("AMD", "#111111")); l.Add(new("Radeon", "#ED1C24")); }
        else if (Regex.IsMatch(name, @"Intel.*Arc", RegexOptions.IgnoreCase)) { l.Add(new("intel", "#0068B5")); l.Add(new("ARC", "#00285A", "#7FC8FF")); }
        else if (Regex.IsMatch(name, "Intel", RegexOptions.IgnoreCase)) l.Add(new("intel", "#0068B5"));
        var sub = Regex.Match(pnpId, @"SUBSYS_[0-9A-F]{4}([0-9A-F]{4})", RegexOptions.IgnoreCase);
        if (sub.Success && GpuVendors.TryGetValue(sub.Groups[1].Value, out var vendor)) AddMakers(l, vendor);
        AddMakers(l, name);
        return l;
    }

    public static List<BrandTag> Ram(IEnumerable<(string Maker, string Part)> modules, string type)
    {
        var l = new List<BrandTag>();
        foreach (var (maker, part) in modules)
        {
            var mk = maker.Trim();
            var code = Regex.Replace(mk, "[^0-9A-Fa-f]", "");
            if (code.Length >= 4 && JedecRam.TryGetValue(code[..4], out var named)) mk = named;
            var p = part.Trim();
            if (Regex.IsMatch(p, @"^KF\d|FURY", RegexOptions.IgnoreCase)) { if (!l.Any(t => t.Text == "Kingston FURY")) l.Add(new("Kingston FURY", "#C8102E")); continue; }
            if (Regex.IsMatch(p, @"^CM[KTHWGDNS]", RegexOptions.IgnoreCase)) mk += " Corsair";
            if (Regex.IsMatch(p, @"^F[345]-", RegexOptions.IgnoreCase)) mk += " G.Skill";
            if (Regex.IsMatch(p, @"^(CT|BL)\d", RegexOptions.IgnoreCase)) mk += " Crucial";
            if (Regex.IsMatch(p, @"^M[34]\d{2}", RegexOptions.IgnoreCase)) mk += " Samsung";
            if (Regex.IsMatch(p, @"^(TF|TD|FF|TED)\w", RegexOptions.IgnoreCase)) mk += " Team";
            AddMakers(l, mk + " " + p);
        }
        if (type != "") l.Add(Tech(type));
        return l;
    }

    public static List<BrandTag> Disk(string name, string media, string bus)
    {
        var l = new List<BrandTag>();
        if (Regex.IsMatch(name, @"FURY|SFYR", RegexOptions.IgnoreCase)) l.Add(new("Kingston FURY", "#C8102E"));
        if (Regex.IsMatch(name, @"\bWD_?BLACK|SN8[0-9]0|SN7[0-9]0", RegexOptions.IgnoreCase)) l.Add(new("WD_BLACK", "#1D1D1D", "#FFFFFF"));
        if (Regex.IsMatch(name, @"\b9[89]0 PRO|EVO", RegexOptions.IgnoreCase) && Regex.IsMatch(name, "Samsung", RegexOptions.IgnoreCase))
            l.Add(new(Regex.IsMatch(name, "PRO") ? "SAMSUNG PRO" : "SAMSUNG EVO", "#1428A0"));
        AddMakers(l, name);
        if (l.Any(t => t.Text.StartsWith("SAMSUNG ", StringComparison.Ordinal))) l.RemoveAll(t => t.Text == "SAMSUNG");
        if (media != "") l.Add(Tech(media));
        if (bus != "") l.Add(Tech(bus));
        return l;
    }

    public static List<BrandTag> Board(string maker, string product)
    {
        var l = new List<BrandTag>();
        AddMakers(l, product);
        AddMakers(l, maker);
        // ROG / TUF / STRIX avant ASUS ; MEG/MPG/MAG avant MSI
        return l.OrderBy(t => t.Text is "ASUS" or "MSI" or "GIGABYTE" or "ASRock" ? 1 : 0).ToList();
    }
}
