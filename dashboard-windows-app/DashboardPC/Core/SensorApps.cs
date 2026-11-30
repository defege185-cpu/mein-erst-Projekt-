using System.Globalization;

namespace DashboardPC.Core;

/// <summary>
/// Températures publiées par un logiciel de capteurs déjà ouvert sur le PC (LibreHardwareMonitor ou OpenHardwareMonitor) :
/// Windows ne donne pas seul la température du processeur ni de la mémoire. L'application ne fait que lire leurs valeurs.
/// </summary>
public static class SensorApps
{
    private static readonly (string Ns, string Name)[] Apps = [(@"root\LibreHardwareMonitor", "LibreHardwareMonitor"), (@"root\OpenHardwareMonitor", "OpenHardwareMonitor")];
    private static DateTime _nextProbe = DateTime.MinValue;
    private static (string Ns, string Name)? _found;

    /// <returns>Clés : cpu, gpu, ram, disk, board (°C) ; null si aucun logiciel de capteurs ne tourne.</returns>
    public static Dictionary<string, int>? Read(out string app)
    {
        app = "";
        if (_found == null)
        {
            if (DateTime.Now < _nextProbe) return null;
            _nextProbe = DateTime.Now.AddSeconds(30);
            foreach (var a in Apps)
            {
                try { if (Wmi.Query(a.Ns, "SELECT Identifier FROM Hardware").Count > 0) { _found = a; break; } } catch { }
            }
            if (_found == null) return null;
        }
        var (ns, name) = _found.Value;
        app = name;
        List<System.Management.ManagementBaseObject> sensors;
        try { sensors = Wmi.Query(ns, "SELECT Name, Value, Parent FROM Sensor WHERE SensorType = 'Temperature'"); }
        catch { _found = null; return null; }
        var res = new Dictionary<string, int>();
        void Put(string key, IEnumerable<(string Name, double Value)> list, params string[] prefer)
        {
            var l = list.Where(x => x.Value is > 5 and < 125).ToList();
            if (l.Count == 0) return;
            var best = prefer.Select(p => l.FirstOrDefault(x => x.Name.Contains(p, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(x => x.Name != null);
            res[key] = (int)Math.Round(best.Name != null ? best.Value : l.Max(x => x.Value));
        }
        IEnumerable<(string, double)> Of(params string[] parents) => sensors
            .Where(s => parents.Any(p => s.Str("Parent").StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Select(s => (s.Str("Name"), s.Num("Value")));
        Put("cpu", Of("/intelcpu", "/amdcpu", "/cpu"), "Package", "Tctl", "Tdie", "Core Max", "CPU");
        Put("gpu", Of("/gpu-nvidia", "/gpu-amd", "/gpu-intel", "/nvidiagpu", "/atigpu"), "GPU Core", "Core", "Hot Spot");
        Put("ram", Of("/memory", "/ram", "/dimm"), "DIMM", "Memory");
        Put("disk", Of("/nvme", "/hdd", "/ssd", "/storage"), "Composite", "Temperature");
        Put("board", Of("/lpc", "/motherboard", "/mainboard"), "Motherboard", "System", "Mainboard");
        return res;
    }
}
