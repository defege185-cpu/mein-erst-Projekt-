using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DashboardPC.Core;

public sealed record WingetPackage(string Name, string Id, string Version, string Available, string Source, bool Truncated);
public sealed record WinUpdate(string Id, string Title, string Kb, double Size, bool Driver, bool Optional);
public sealed record UpdateOutcome(string Id, string Title, bool Ok, int Code, bool Reboot);

/// <summary>Mises à jour : Windows Update (API officielle COM) et logiciels (winget).</summary>
public static class Updates
{
    // ------------------------------------------------------------------ Windows Update
    private static dynamic NewSession()
    {
        dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session")!)!;
        s.ClientApplicationID = "Dashboard PC";
        return s;
    }

    public static List<WinUpdate> FindWindowsUpdates(OpContext ctx)
    {
        ctx.Set(L.T("Windows Update : recherche des mises à jour (une à plusieurs minutes)..."));
        var session = NewSession();
        dynamic result = session.CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0");
        var list = new List<WinUpdate>();
        foreach (dynamic u in result.Updates)
        {
            var kbs = new List<string>();
            foreach (dynamic k in u.KBArticleIDs) kbs.Add("KB" + (string)k);
            list.Add(new WinUpdate((string)u.Identity.UpdateID, (string)u.Title, string.Join(", ", kbs),
                Convert.ToDouble(u.MaxDownloadSize), (int)u.Type == 2, (bool)u.BrowseOnly));
        }
        return list;
    }

    public static List<UpdateOutcome> InstallWindowsUpdates(OpContext ctx, IReadOnlyCollection<string> ids)
    {
        var session = NewSession();
        ctx.Set(L.T("Windows Update : préparation..."));
        dynamic result = session.CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0");
        var todo = new List<dynamic>();
        foreach (dynamic u in result.Updates) if (ids.Contains((string)u.Identity.UpdateID)) todo.Add(u);
        var outcomes = new List<UpdateOutcome>();
        for (int i = 0; i < todo.Count; i++)
        {
            dynamic u = todo[i];
            string title = u.Title;
            int code = 4; bool reboot = false;
            try
            {
                dynamic coll = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!)!;
                if (!(bool)u.EulaAccepted) u.AcceptEula();
                coll.Add(u);
                ctx.Set(L.F("Téléchargement ({0}/{1}) : {2}", i + 1, todo.Count, title), (double)i / todo.Count);
                dynamic dl = session.CreateUpdateDownloader(); dl.Updates = coll; dl.Download();
                ctx.Set(L.F("Installation ({0}/{1}) : {2}", i + 1, todo.Count, title), (i + 0.5) / todo.Count);
                dynamic inst = session.CreateUpdateInstaller(); inst.Updates = coll;
                dynamic r = inst.Install();
                code = (int)r.GetUpdateResult(0).ResultCode;
                reboot = (bool)r.RebootRequired;
            }
            catch (Exception ex) { ctx.Out($"  {title} : {ex.Message}"); }
            ctx.Out($"  {title} : {code switch { 2 => L.T("installée"), 3 => L.T("installée avec des erreurs"), 5 => L.T("annulée"), _ => L.T("échec") }}");
            outcomes.Add(new UpdateOutcome((string)u.Identity.UpdateID, title, code is 2 or 3, code, reboot));
        }
        return outcomes;
    }

    // ------------------------------------------------------------------ winget
    // Sécurité : l'application tourne en administrateur. On ne lance donc winget.exe que depuis
    // « Program Files\WindowsApps » (protégé, modifiable seulement par Windows), jamais depuis
    // %LOCALAPPDATA%\Microsoft\WindowsApps ni le PATH, que n'importe quel programme de l'utilisateur
    // peut modifier sans droits administrateur.
    private const string WingetFamily = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
    private const int ErrorInsufficientBuffer = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackagesByPackageFamily(string familyName, ref uint count, [Out] IntPtr[]? fullNames, ref uint bufferLength, IntPtr buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackagePathByFullName(string fullName, ref uint pathLength, [Out] char[]? path);

    private static string WindowsAppsDir() =>
        Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps")) + Path.DirectorySeparatorChar;

    /// <summary>Chemin de winget.exe dans le dossier protégé, ou null si ce n'est pas le cas.</summary>
    private static string? ProtectedWinget(string? packageDir)
    {
        if (string.IsNullOrEmpty(packageDir)) return null;
        var exe = Path.GetFullPath(Path.Combine(packageDir, "winget.exe"));
        return exe.StartsWith(WindowsAppsDir(), StringComparison.OrdinalIgnoreCase) && File.Exists(exe) ? exe : null;
    }

    /// <summary>Dossiers d'installation du paquet App Installer, d'après le registre des paquets de Windows.</summary>
    private static List<string> AppInstallerDirs()
    {
        var dirs = new List<string>();
        uint count = 0, len = 0;
        if (GetPackagesByPackageFamily(WingetFamily, ref count, null, ref len, IntPtr.Zero) != ErrorInsufficientBuffer || count == 0) return dirs;
        var names = new IntPtr[count];
        var buffer = Marshal.AllocHGlobal((int)len * 2);
        try
        {
            if (GetPackagesByPackageFamily(WingetFamily, ref count, names, ref len, buffer) != 0) return dirs;
            for (var i = 0; i < count; i++)
            {
                var full = Marshal.PtrToStringUni(names[i]);
                if (string.IsNullOrEmpty(full)) continue;
                uint plen = 0;
                if (GetPackagePathByFullName(full, ref plen, null) != ErrorInsufficientBuffer || plen == 0) continue;
                var path = new char[plen];
                if (GetPackagePathByFullName(full, ref plen, path) == 0) dirs.Add(new string(path, 0, (int)plen).TrimEnd('\0'));
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return dirs;
    }

    public static string? WingetPath()
    {
        try
        {
            var found = AppInstallerDirs().Select(ProtectedWinget).Where(p => p != null)
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (found != null) return found;
        }
        catch { /* API indisponible : on essaie la liste du dossier */ }
        try
        {
            return Directory.GetDirectories(WindowsAppsDir(), "Microsoft.DesktopAppInstaller_*_x64__8wekyb3d8bbwe")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(ProtectedWinget).FirstOrDefault(p => p != null);
        }
        catch { return null; }
    }

    public static List<string> FindWingetUpdates(OpContext ctx, string winget)
    {
        ctx.Set(L.T("winget : recherche des mises à jour des logiciels..."));
        return Proc.Run(ctx, winget, "upgrade --accept-source-agreements --disable-interactivity", Encoding.UTF8, log: false, timeoutMs: 600000).Lines;
    }

    public static List<UpdateOutcome> InstallWinget(OpContext ctx, string winget, IReadOnlyList<WingetPackage> packages)
    {
        var res = new List<UpdateOutcome>();
        for (int i = 0; i < packages.Count; i++)
        {
            var p = packages[i];
            ctx.Set(L.F("Mise à jour ({0}/{1}) : {2}", i + 1, packages.Count, p.Name), (double)i / packages.Count);
            var r = Proc.Run(ctx, winget, $"upgrade --id \"{p.Id}\" --exact --silent --accept-package-agreements --accept-source-agreements --disable-interactivity", Encoding.UTF8);
            res.Add(new UpdateOutcome(p.Id, p.Name, r.Code == 0, r.Code, false));
        }
        return res;
    }

    /// <summary>Lit le tableau affiché par « winget upgrade » (Nom, Id, Version, Disponible, Source), quelle que soit la langue.
    /// Renvoie null s'il n'y a pas de tableau.</summary>
    public static List<WingetPackage>? ParseWingetTable(IEnumerable<string> raw)
    {
        var lines = raw.SelectMany(l => l.Split('\n')).Select(l => l.TrimEnd('\r').Split('\r').Last().TrimEnd()).ToList();
        int sep = -1;
        for (int i = 1; i < lines.Count; i++) if (Regex.IsMatch(lines[i], @"^\s*-{10,}\s*$")) { sep = i; break; }
        if (sep < 1) return null;
        var head = lines[sep - 1].TrimEnd();
        var starts = new List<int> { 0 };
        starts.AddRange(Regex.Matches(head, @"(?<=\s)\S").Select(m => m.Index));
        if (starts.Count < 4) return null;
        var res = new List<WingetPackage>();
        for (int i = sep + 1; i < lines.Count; i++)
        {
            var l = lines[i];
            if (string.IsNullOrWhiteSpace(l) || l.Length <= starts[2]) break;
            var col = new List<string>();
            for (int k = 0; k < starts.Count; k++)
            {
                int a = starts[k];
                if (a >= l.Length) { col.Add(""); continue; }
                int len = k + 1 < starts.Count ? Math.Min(starts[k + 1], l.Length) - a : l.Length - a;
                col.Add(l.Substring(a, len).Trim());
            }
            if (col[1] == "" || col[3] == "") continue;
            res.Add(new WingetPackage(col[0], col[1], col[2], col[3], col.Count > 4 ? col[4] : "", col[1].Contains('…') || col[1].EndsWith("...")));
        }
        return res;
    }
}

/// <summary>Mesures en direct (processeur, mémoire, carte graphique, réseau, températures), une fois par seconde.</summary>
public sealed class LiveMonitor : IDisposable
{
    public volatile bool Ready;
    public double Cpu, Ram, RamUsed, RamTotal, NetDown, NetUp;
    public double? Gpu;
    public int? GpuTemp, GpuFan, GpuFanPct, BoardTemp, DiskTemp, CpuTemp, RamTemp;
    /// <summary>D'où vient chaque température (affiché dans les détails et le journal).</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Sources = new();
    public long Stamp;
    private readonly Thread _thread;
    private volatile bool _stop;

    public LiveMonitor()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Surveillance" };
        _thread.Start();
        // Températures dans un fil séparé : les logiciels de capteurs, nvidia-smi ou SMART ne ralentissent jamais les jauges
        new Thread(TempLoop) { IsBackground = true, Name = "Températures" }.Start();
    }

    private void TempLoop()
    {
        var smi = NvidiaSmi();
        string? diskId = null;
        try { diskId = Hardware.SystemDiskId(); } catch { }
        bool d3dOk = true, thermalOk = true;
        int tick = 0;
        while (!_stop)
        {
            try
            {
            // Logiciel de capteurs (LibreHardwareMonitor / OpenHardwareMonitor) : processeur, mémoire, carte graphique, disque, carte mère
                Dictionary<string, int>? hw = null;
                { try { hw = SensorApps.Read(out var app); if (hw != null) Sources["app"] = app; else Sources.TryRemove("app", out _); } catch { } }
                
                {
                    CpuTemp = hw != null && hw.TryGetValue("cpu", out var hc) ? hc : null;
                    RamTemp = hw != null && hw.TryGetValue("ram", out var hr) ? hr : null;
                }
    
                // Carte graphique : logiciel de capteurs, nvidia-smi, puis API de Windows (comme le Gestionnaire des tâches)
                {
                    int? gt = null; string src = "";
                    if (hw != null && hw.TryGetValue("gpu", out var hg)) { gt = hg; src = Sources.GetValueOrDefault("app", "") ; }
                    if (gt == null)
                    {
                        // bibliothèque officielle de NVIDIA (la plus fiable)
                        try { gt = Nvml.Temperature(); if (gt != null) { src = "NVIDIA (nvml)"; var fan = Nvml.Fan(); if (fan != null) GpuFanPct = fan; } else if (Nvml.Error != "") Sources["gpu-error0"] = Nvml.Error; }
                        catch (Exception ex) { Sources["gpu-error0"] = "nvml : " + ex.Message; }
                    }
                    if (gt == null && smi != null)
                    {
                        var r = Proc.Run(null, smi, "--query-gpu=temperature.gpu --format=csv,noheader,nounits", log: false, timeoutMs: 5000);
                        var all = string.Join(" ", r.Lines);
                        var m = System.Text.RegularExpressions.Regex.Match(all, @"\b(\d{2,3})\b");
                        if (m.Success && int.Parse(m.Groups[1].Value) is > 5 and < 125 and var st) { gt = st; src = "nvidia-smi"; }
                        else Sources["gpu-error"] = $"nvidia-smi ({smi}) : code {r.Code}, « {all.Trim()} »";
                    }
                    if (gt == null && d3dOk)
                    {
                        try
                        {
                            var (t, f) = GpuSensors.Read(); GpuFan = f;
                            if (t != null) { gt = t; src = "Windows (D3DKMT)"; } else Sources["gpu-error2"] = "Windows (D3DKMT) : aucune valeur";
                        }
                        catch (Exception ex) { d3dOk = false; Sources["gpu-error2"] = "Windows (D3DKMT) : " + ex.Message; }
                    }
                    GpuTemp = gt;
                    if (gt != null) Sources["gpu"] = src; else Sources.TryRemove("gpu", out _);
                }
                {
                    int? bt = null;
                    if (hw != null && hw.TryGetValue("board", out var hb)) { bt = hb; Sources["board"] = Sources.GetValueOrDefault("app", ""); }
                    else if (thermalOk)
                    {
                        try
                        {
                            var z = Wmi.First(@"root\wmi", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
                            var c = z == null ? -1 : (int)Math.Round(z.Num("CurrentTemperature") / 10 - 273.15);
                            if (c is > 5 and < 125) { bt = c; Sources["board"] = "ACPI"; } else thermalOk = false;
                        }
                        catch { thermalOk = false; }
                    }
                    BoardTemp = bt;
                }
                if (tick % 5 == 0)
                {
                    int? dt = null;
                    if (diskId != null)
                    {
                        // Méthode officielle : compteurs de fiabilité liés au disque (comme Get-StorageReliabilityCounter)
                        try { dt = Hardware.DiskTemperature(diskId); if (dt != null) Sources["disk"] = "SMART"; }
                        catch (Exception ex) { Sources["disk-error"] = ex.Message; }
                    }
                    if (dt == null && hw != null && hw.TryGetValue("disk", out var hd)) { dt = hd; Sources["disk"] = Sources.GetValueOrDefault("app", ""); }
                    DiskTemp = dt;
                }
    
            }
            catch { }
            tick++;
            for (int i = 0; i < 20 && !_stop; i++) Thread.Sleep(100);
        }
    }

    private void Loop()
    {
        long pIdle = 0, pKernel = 0, pUser = 0;
        Dictionary<string, (double U, double T)>? prevGpu = null;
        double pRx = 0, pTx = 0, pT = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool gpuOk = true;
        int n = 0;
        while (!_stop)
        {
            try
            {
                if (Native.GetSystemTimes(out var idle, out var kernel, out var user) && pKernel != 0)
                {
                    double total = (kernel - pKernel) + (user - pUser);
                    if (total > 0) Cpu = Math.Clamp(100 * (1 - (idle - pIdle) / total), 0, 100);
                }
                pIdle = idle; pKernel = kernel; pUser = user;
            }
            catch { }
            try
            {
                var m = Native.Memory();
                RamTotal = m.ullTotalPhys; RamUsed = m.ullTotalPhys - m.ullAvailPhys;
                Ram = 100.0 * RamUsed / RamTotal;
            }
            catch { }
            if (gpuOk)
            {
                try
                {
                    var cur = new Dictionary<string, (double, double)>();
                    double sum = 0;
                    foreach (var e in Wmi.Query(@"root\cimv2", "SELECT Name, UtilizationPercentage, Timestamp_Sys100NS FROM Win32_PerfRawData_GPUPerformanceCounters_GPUEngine"))
                    {
                        var name = e.Str("Name");
                        if (!name.EndsWith("engtype_3D")) continue;
                        var v = (e.Num("UtilizationPercentage"), e.Num("Timestamp_Sys100NS"));
                        cur[name] = v;
                        if (prevGpu != null && prevGpu.TryGetValue(name, out var pv) && v.Item2 > pv.T) sum += (v.Item1 - pv.U) / (v.Item2 - pv.T) * 100;
                    }
                    if (prevGpu != null) Gpu = Math.Clamp(sum, 0, 100);
                    prevGpu = cur;
                }
                catch { gpuOk = false; Gpu = null; }
            }
            try
            {
                double rx = 0, tx = 0;
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    var st = ni.GetIPStatistics(); rx += st.BytesReceived; tx += st.BytesSent;
                }
                var t = sw.Elapsed.TotalSeconds;
                if (pT > 0 && t > pT) { NetDown = Math.Max(0, (rx - pRx) / (t - pT)); NetUp = Math.Max(0, (tx - pTx) / (t - pT)); }
                pRx = rx; pTx = tx; pT = t;
            }
            catch { }
            Stamp = DateTime.Now.Ticks; Ready = true; n++;
            for (int i = 0; i < 10 && !_stop; i++) Thread.Sleep(100);
        }
    }

    public static string? NvidiaSmi()
    {
        var p = new[] { Proc.Sys("nvidia-smi.exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe") }.FirstOrDefault(File.Exists);
        if (p != null) return p;
        try
        {
            // Pilotes récents : nvidia-smi est rangé dans le magasin de pilotes de Windows
            var repo = Path.Combine(Environment.SystemDirectory, @"DriverStore\FileRepository");
            return Directory.GetDirectories(repo, "nv*").Select(d => Path.Combine(d, "nvidia-smi.exe")).Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
        }
        catch { return null; }
    }

    public void Dispose() { _stop = true; }
}
