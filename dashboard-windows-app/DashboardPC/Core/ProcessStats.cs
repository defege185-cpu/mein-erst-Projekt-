using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DashboardPC.Core;

/// <summary>Un programme et ce qu'il consomme (pourcentage ou octets).</summary>
public sealed record ProcUse(string Name, double Value, int Count);

/// <summary>Programmes qui consomment le plus : processeur, mémoire, carte graphique, disque (mesure sur une seconde).</summary>
public static class ProcessStats
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    private static string Friendly(Process p)
    {
        try { var d = p.MainModule?.FileVersionInfo.FileDescription; if (!string.IsNullOrWhiteSpace(d) && d.Length < 40) return d.Trim(); } catch { }
        return p.ProcessName;
    }

    /// <summary>Regroupe par programme (Chrome, Edge... ont plusieurs processus) et garde les plus gros.</summary>
    private static List<ProcUse> Top(IEnumerable<(string Name, double Value)> items, int count) => items
        .GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        .Select(g => new ProcUse(g.Key, g.Sum(x => x.Value), g.Count()))
        .Where(x => x.Value > 0).OrderByDescending(x => x.Value).Take(count).ToList();

    /// <summary>Processeur : % du processeur entier sur une seconde.</summary>
    public static List<ProcUse> Cpu(int count = 8)
    {
        var first = new Dictionary<int, (Process P, TimeSpan T)>();
        foreach (var p in Process.GetProcesses()) { try { first[p.Id] = (p, p.TotalProcessorTime); } catch { } }
        var sw = Stopwatch.StartNew();
        Thread.Sleep(1000);
        var elapsed = sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount;
        var res = new List<(string, double)>();
        foreach (var (id, (p, t0)) in first)
        {
            try { p.Refresh(); res.Add((Friendly(p), 100 * (p.TotalProcessorTime - t0).TotalMilliseconds / elapsed)); } catch { }
        }
        return Top(res, count);
    }

    /// <summary>Mémoire : mémoire vive utilisée (octets).</summary>
    public static List<ProcUse> Ram(int count = 8) =>
        Top(Process.GetProcesses().Select(p => { try { return (Friendly(p), (double)p.WorkingSet64); } catch { return ("", 0.0); } }).Where(x => x.Item1 != ""), count);

    /// <summary>Disque (et autres entrées/sorties) : octets lus et écrits par seconde.</summary>
    public static List<ProcUse> Disk(int count = 8)
    {
        var first = new Dictionary<int, (Process P, ulong B)>();
        foreach (var p in Process.GetProcesses())
        {
            try { if (GetProcessIoCounters(p.Handle, out var c)) first[p.Id] = (p, c.ReadBytes + c.WriteBytes); } catch { }
        }
        Thread.Sleep(1000);
        var res = new List<(string, double)>();
        foreach (var (id, (p, b0)) in first)
        {
            try { if (GetProcessIoCounters(p.Handle, out var c)) res.Add((Friendly(p), c.ReadBytes + c.WriteBytes - b0)); } catch { }
        }
        return Top(res, count);
    }

    /// <summary>Carte graphique : % du moteur 3D par programme (compteurs de Windows, comme le Gestionnaire des tâches).</summary>
    public static List<ProcUse> Gpu(int count = 8)
    {
        Dictionary<string, (double U, double T)> Sample() => Wmi.Query(@"root\cimv2", "SELECT Name, UtilizationPercentage, Timestamp_Sys100NS FROM Win32_PerfRawData_GPUPerformanceCounters_GPUEngine")
            .Where(e => e.Str("Name").Contains("engtype_3D")).ToDictionary(e => e.Str("Name"), e => (e.Num("UtilizationPercentage"), e.Num("Timestamp_Sys100NS")));
        var a = Sample();
        Thread.Sleep(1000);
        var b = Sample();
        var perPid = new Dictionary<int, double>();
        foreach (var (name, v) in b)
        {
            if (!a.TryGetValue(name, out var o) || v.T <= o.T) continue;
            var m = Regex.Match(name, @"pid_(\d+)");
            if (!m.Success) continue;
            var pid = int.Parse(m.Groups[1].Value);
            perPid[pid] = perPid.GetValueOrDefault(pid) + 100 * (v.U - o.U) / (v.T - o.T);
        }
        var res = new List<(string, double)>();
        foreach (var (pid, u) in perPid)
        {
            try { using var p = Process.GetProcessById(pid); res.Add((Friendly(p), Math.Min(100, u))); } catch { }
        }
        return Top(res, count);
    }
}

/// <summary>Bibliothèque officielle de NVIDIA (nvml.dll, installée avec le pilote) : température, ventilateur, consommation.</summary>
public static class Nvml
{
    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint percent);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    private static IntPtr _dev;
    private static bool _tried;
    public static string Error { get; private set; } = "";

    private static bool Ready()
    {
        if (_dev != IntPtr.Zero) return true;
        if (_tried) return false;
        _tried = true;
        try
        {
            int r = nvmlInit_v2();
            if (r != 0) { Error = $"nvmlInit {r}"; return false; }
            if (nvmlDeviceGetCount_v2(out var n) != 0 || n == 0) { Error = "nvml : aucune carte"; return false; }
            if (nvmlDeviceGetHandleByIndex_v2(0, out _dev) != 0) { _dev = IntPtr.Zero; Error = "nvml : carte inaccessible"; return false; }
            return true;
        }
        catch (DllNotFoundException) { Error = "nvml.dll absent (pas de carte NVIDIA ou pilote ancien)"; return false; }
        catch (Exception ex) { Error = "nvml : " + ex.Message; return false; }
    }

    public static int? Temperature() => Ready() && nvmlDeviceGetTemperature(_dev, 0, out var t) == 0 && t is > 5 and < 125 ? (int)t : null;
    public static int? Fan() => Ready() && nvmlDeviceGetFanSpeed(_dev, out var f) == 0 ? (int)f : null;
    public static double? PowerWatts() => Ready() && nvmlDeviceGetPowerUsage(_dev, out var w) == 0 ? w / 1000.0 : null;
}
