using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;

namespace DashboardPC.Core;

/// <summary>
/// Températures publiées par un logiciel de capteurs déjà ouvert sur le PC : Windows ne donne pas seul la température
/// du processeur ni de la mémoire. L'application ne fait que lire les valeurs que ces logiciels partagent :
///  - HWiNFO (option « Shared Memory Support ») ;
///  - LibreHardwareMonitor (WMI, ou « Remote Web Server » sur le port 8085) ;
///  - OpenHardwareMonitor (WMI).
/// </summary>
public static class SensorApps
{
    private sealed record Reading(string Hardware, string Label, double Value);
    private static string? _source;            // dernière source qui a fonctionné
    private static DateTime _nextProbe = DateTime.MinValue;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(1.5) };

    /// <returns>Clés : cpu, gpu, ram, disk, board (°C) ; null si aucun logiciel de capteurs ne partage ses valeurs.</returns>
    public static Dictionary<string, int>? Read(out string app)
    {
        app = "";
        if (_source == null && DateTime.Now < _nextProbe) return null;
        var order = _source != null ? new[] { _source } : new[] { "hwinfo", "lhm", "ohm", "lhmweb" };
        foreach (var src in order)
        {
            List<Reading>? r = null;
            try
            {
                r = src switch
                {
                    "hwinfo" => HwInfo(),
                    "lhm" => Wmi(@"root\LibreHardwareMonitor"),
                    "ohm" => Wmi(@"root\OpenHardwareMonitor"),
                    _ => LhmWeb(),
                };
            }
            catch { r = null; }
            if (r is { Count: > 0 })
            {
                _source = src;
                app = src switch { "hwinfo" => "HWiNFO", "ohm" => "OpenHardwareMonitor", _ => "LibreHardwareMonitor" };
                return Classify(r);
            }
        }
        _source = null;
        _nextProbe = DateTime.Now.AddSeconds(20);
        return null;
    }

    /// <summary>Range les capteurs : processeur, carte graphique, mémoire, disque, carte mère.</summary>
    private static Dictionary<string, int> Classify(List<Reading> all)
    {
        var res = new Dictionary<string, int>();
        var l = all.Where(r => r.Value is > 5 and < 125).ToList();
        bool Has(string s, params string[] words) => words.Any(w => s.Contains(w, StringComparison.OrdinalIgnoreCase));
        void Put(string key, Func<Reading, bool> where, params string[] prefer)
        {
            var c = l.Where(where).ToList();
            if (c.Count == 0) return;
            var best = prefer.Select(p => c.FirstOrDefault(x => Has(x.Label, p))).FirstOrDefault(x => x != null);
            res[key] = (int)Math.Round(best?.Value ?? c.Max(x => x.Value));
        }
        Put("cpu", r => (Has(r.Hardware, "CPU", "intelcpu", "amdcpu", "Core i", "Core Ultra", "Ryzen", "Intel", "AMD") && !Has(r.Hardware, "GPU", "Radeon", "Arc", "DIMM", "Memory"))
                        || Has(r.Label, "CPU Package", "Tctl", "Tdie"),
            "CPU Package", "Package", "Tctl", "Tdie", "Core Max", "CPU (Tctl", "CPU");
        Put("gpu", r => Has(r.Hardware, "GPU", "NVIDIA", "GeForce", "Radeon", "gpu-", "Arc") && !Has(r.Label, "Memory Junction"),
            "GPU Temperature", "GPU Core", "Core", "GPU");
        Put("ram", r => Has(r.Hardware, "DIMM", "Memory", "SPD", "/ram", "/memory") || Has(r.Label, "SPD Hub", "DIMM", "SPD"),
            "SPD Hub", "DIMM");
        Put("disk", r => Has(r.Hardware, "S.M.A.R.T", "SSD", "NVMe", "/nvme", "/hdd", "Samsung", "Drive") || Has(r.Label, "Drive Temperature", "Composite"),
            "Drive Temperature", "Composite", "Temperature");
        Put("board", r => Has(r.Hardware, "Motherboard", "Mainboard", "/lpc", "ASUS", "Nuvoton", "ITE", "MSI", "GIGABYTE", "ASRock") && !Has(r.Label, "CPU"),
            "Motherboard", "System", "Mainboard", "Chipset");
        return res;
    }

    // ------------------------------------------------------------------ HWiNFO (mémoire partagée)
    private static string Ascii(MemoryMappedViewAccessor a, long pos, int len)
    {
        var b = new byte[len];
        a.ReadArray(pos, b, 0, len);
        int z = Array.IndexOf(b, (byte)0);
        return Encoding.Latin1.GetString(b, 0, z < 0 ? len : z).Trim();
    }

    private static List<Reading>? HwInfo()
    {
        MemoryMappedFile mmf;
        try { mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read); }
        catch { return null; }
        using (mmf)
        using (var a = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
        {
            if (a.ReadUInt32(0) != 0x53695748) return null;   // « HWiS »
            uint offS = a.ReadUInt32(20), sizeS = a.ReadUInt32(24), numS = a.ReadUInt32(28);
            uint offR = a.ReadUInt32(32), sizeR = a.ReadUInt32(36), numR = a.ReadUInt32(40);
            var sensors = new List<string>();
            for (uint i = 0; i < numS; i++)
            {
                long b = offS + i * sizeS;
                var user = Ascii(a, b + 136, 128);
                sensors.Add(user != "" ? user : Ascii(a, b + 8, 128));
            }
            var res = new List<Reading>();
            for (uint i = 0; i < numR; i++)
            {
                long b = offR + i * sizeR;
                if (a.ReadInt32(b) != 1) continue;                    // 1 = température
                var idx = (int)a.ReadUInt32(b + 4);
                var label = Ascii(a, b + 12, 128);
                var value = a.ReadDouble(b + 284);
                res.Add(new(idx < sensors.Count ? sensors[idx] : "", label, value));
            }
            return res;
        }
    }

    // ------------------------------------------------------------------ LibreHardwareMonitor / OpenHardwareMonitor (WMI)
    private static List<Reading>? Wmi(string ns)
    {
        var hw = Core.Wmi.Query(ns, "SELECT Identifier, Name FROM Hardware").ToDictionary(h => h.Str("Identifier"), h => h.Str("Name"));
        if (hw.Count == 0) return null;
        return Core.Wmi.Query(ns, "SELECT Name, Value, Parent FROM Sensor WHERE SensorType = 'Temperature'")
            .Select(s => new Reading(s.Str("Parent") + " " + hw.GetValueOrDefault(s.Str("Parent"), ""), s.Str("Name"), s.Num("Value"))).ToList();
    }

    // ------------------------------------------------------------------ LibreHardwareMonitor (serveur web local)
    private static List<Reading>? LhmWeb()
    {
        var json = Http.GetStringAsync("http://localhost:8085/data.json").GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(json);
        var res = new List<Reading>();
        void Walk(JsonElement n, string hardware, int depth)
        {
            var text = n.TryGetProperty("Text", out var t) ? t.GetString() ?? "" : "";
            var id = n.TryGetProperty("SensorId", out var sid) ? sid.GetString() ?? "" : "";
            var hwName = depth == 2 ? text : hardware;   // niveau 2 = composant (sous le nom du PC)
            if (n.TryGetProperty("Value", out var v) && v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString() ?? "";
                if (s.Contains("°C") && double.TryParse(s.Replace("°C", "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                    res.Add(new(id + " " + hwName, text, val));
            }
            if (n.TryGetProperty("Children", out var ch) && ch.ValueKind == JsonValueKind.Array)
                foreach (var c in ch.EnumerateArray()) Walk(c, hwName, depth + 1);
        }
        Walk(doc.RootElement, "", 0);
        return res;
    }
}
