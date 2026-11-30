using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

[assembly: SupportedOSPlatform("windows")]

namespace DashboardPC.Core;

/// <summary>Gravité d'un résultat d'analyse.</summary>
public enum Level { Crit, Warn, Info, Na, Ok }

public sealed record Finding(Level Level, string Detail, string[] Fixes, string[] Data);

public sealed class CheckDef
{
    public required string Id { get; init; }
    public required string Cat { get; init; }
    public required string Title { get; init; }
    public required Func<Finding> Test { get; init; }
}

public sealed class CheckResult
{
    public string Id { get; set; } = "";
    public string Cat { get; set; } = "";
    public string Title { get; set; } = "";
    public Level Level { get; set; }
    public string Detail { get; set; } = "";
    public string[] Fixes { get; set; } = [];
    public string[] Data { get; set; } = [];
}

/// <summary>État partagé d'une opération en arrière-plan (lu par l'interface).</summary>
public sealed class OpContext(string name)
{
    public string Name { get; } = name;
    public volatile string Status = name;
    public volatile string Status2 = "";
    private double _progress = -1;
    public double Progress { get => Interlocked.CompareExchange(ref _progress, 0, 0); set => Interlocked.Exchange(ref _progress, value); }
    public void Set(string status, double progress = -1)
    {
        Status = status; Status2 = "";
        if (progress >= 0) Progress = progress;
    }
    /// <summary>Reçoit aussi chaque ligne (console de l'onglet Terminal CMD).</summary>
    public Action<string>? OnLine;
    /// <summary>Reçoit chaque ligne brute d'un programme lancé (espaces et tableaux conservés).</summary>
    public Action<string>? OnRaw;
    public void Out(string line) { AppLog.Write("   " + line); OnLine?.Invoke(line); }
}

public static class AppLog
{
    public static string DataPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DashboardPC", "app");
    public static event Action<string>? Line;
    private static readonly object Gate = new();

    public static void Init(string? path)
    {
        if (!string.IsNullOrEmpty(path)) DataPath = path;
        Directory.CreateDirectory(DataPath);
    }

    public static void Write(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        lock (Gate)
        {
            try { File.AppendAllText(Path.Combine(DataPath, "journal.log"), line + "\r\n", Encoding.UTF8); } catch { }
        }
        try { Line?.Invoke(line); } catch { }
    }
}

public static class Fmt
{
    /// <summary>Culture de la langue choisie (nombres, dates).</summary>
    public static CultureInfo Fr => L.Culture;
    private static string U(string fr) => L.Code == "fr" ? fr : fr switch { "To" => "TB", "Go" => "GB", "Mo" => "MB", _ => "KB" };
    public static string Size(double bytes)
    {
        if (bytes >= 1L << 40) return string.Format(Fr, "{0:0.0} " + U("To"), bytes / (1L << 40));
        if (bytes >= 1L << 30) return string.Format(Fr, "{0:0.0} " + U("Go"), bytes / (1L << 30));
        if (bytes >= 1L << 20) return string.Format(Fr, "{0:0} " + U("Mo"), bytes / (1L << 20));
        return string.Format(Fr, "{0:0} " + U("Ko"), bytes / 1024);
    }
    public static string Rate(double bytesPerSec)
    {
        var bits = bytesPerSec * 8;
        if (bits >= 1e9) return string.Format(Fr, "{0:0.0} Gbit/s", bits / 1e9);
        if (bits >= 1e6) return string.Format(Fr, "{0:0.0} Mbit/s", bits / 1e6);
        return string.Format(Fr, "{0:0} kbit/s", bits / 1e3);
    }
    public static string Label(Level l) => l switch
    {
        Level.Crit => L.T("Critique"), Level.Warn => L.T("À surveiller"), Level.Info => L.T("Conseil"), Level.Ok => "OK", _ => L.T("Non vérifiable")
    };
}

/// <summary>Résultat d'un outil de Windows lancé par l'application.</summary>
public sealed record RunResult(int Code, List<string> Lines, string Last);

public static class Proc
{
    private static readonly Regex Ansi = new(@"\x1b\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static readonly Regex ProgressBar = new(@"^[\[\]=\-\s\d.,%|/\\]+$", RegexOptions.Compiled);
    private static Encoding? _oem;

    public static string Sys(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    public static Encoding Oem
    {
        get
        {
            if (_oem != null) return _oem;
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch { _oem = Encoding.UTF8; }
            return _oem;
        }
    }

    public static string Clean(string s) => Ansi.Replace(s, "").Replace("\0", "").Trim();

    /// <summary>Lance un programme, recopie sa sortie dans le journal, renvoie le code de sortie.</summary>
    public static RunResult Run(OpContext? ctx, string file, string args, Encoding? enc = null, bool log = true, int timeoutMs = -1)
    {
        if (log) ctx?.Out("> " + Path.GetFileName(file) + " " + args);
        var lines = new List<string>();
        string last = "";
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = enc ?? Oem, StandardErrorEncoding = enc ?? Oem,
        };
        try
        {
            using var p = Process.Start(psi)!;
            void Handle(string? raw)
            {
                if (raw == null) return;
                lock (lines) lines.Add(Ansi.Replace(raw, "").Replace("\0", ""));
                ctx?.OnRaw?.Invoke(Ansi.Replace(raw, "").Replace("\0", "").TrimEnd());
                var l = Clean(raw);
                if (l.Length == 0) return;
                if (ctx != null) ctx.Status2 = l;
                if (ProgressBar.IsMatch(l) || !Regex.IsMatch(l, @"\p{L}{2}")) return;
                last = l;
                if (log) ctx?.Out("  " + l);
            }
            p.OutputDataReceived += (_, e) => Handle(e.Data);
            p.ErrorDataReceived += (_, e) => Handle(e.Data);
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return new RunResult(-2, lines, L.T("délai dépassé")); }
            p.WaitForExit();
            if (log) ctx?.Out(L.T("  code de sortie : ") + p.ExitCode);
            return new RunResult(p.ExitCode, lines, last);
        }
        catch (Exception ex)
        {
            ctx?.Out(L.T("  ERREUR : ") + ex.Message);
            return new RunResult(-1, lines, ex.Message);
        }
    }

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); AppLog.Write(L.T("Ouverture : ") + target); }
        catch { AppLog.Write(L.T("Impossible d'ouvrir : ") + target); }
    }
}

public static class Wmi
{
    public static List<ManagementBaseObject> Query(string ns, string wql)
    {
        using var s = new ManagementObjectSearcher(new ManagementScope(ns), new ObjectQuery(wql));
        s.Options.Timeout = TimeSpan.FromSeconds(30);
        return s.Get().Cast<ManagementBaseObject>().ToList();
    }
    public static ManagementBaseObject? First(string ns, string wql) => Query(ns, wql).FirstOrDefault();
    public static string Str(this ManagementBaseObject o, string p) { try { return Convert.ToString(o[p], CultureInfo.InvariantCulture) ?? ""; } catch { return ""; } }
    public static double Num(this ManagementBaseObject o, string p) { try { return o[p] == null ? 0 : Convert.ToDouble(o[p], CultureInfo.InvariantCulture); } catch { return 0; } }
    public static bool Bool(this ManagementBaseObject o, string p) { try { return o[p] is bool b && b; } catch { return false; } }
}

public static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryStatusEx
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx m);
    public static MemoryStatusEx Memory()
    {
        var m = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref m);
        return m;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct ShQueryRbInfo { public int cbSize; public long i64Size; public long i64NumItems; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? root, ref ShQueryRbInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? root, uint flags);
    public static long RecycleBinSize()
    {
        var i = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
        return SHQueryRecycleBin(null, ref i) == 0 ? i.i64Size : 0;
    }
    public static bool EmptyRecycleBin() => SHEmptyRecycleBin(IntPtr.Zero, null, 0x7) == 0; // sans confirmation, sans progression, sans son

    // API officielle DISM (dismapi.dll) : même vérification que « DISM /Online /Cleanup-Image /CheckHealth ».
    private const string DismOnline = "DISM_{53BFAE52-B167-4E2F-A258-0A37B57FF845}";
    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)] private static extern int DismInitialize(int logLevel, string? logFile, string? scratch);
    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)] private static extern int DismOpenSession(string image, string? winDir, string? sysDrive, out uint session);
    [DllImport("dismapi.dll")] private static extern int DismCheckImageHealth(uint session, [MarshalAs(UnmanagedType.Bool)] bool scanImage, IntPtr cancel, IntPtr progress, IntPtr userData, out int state);
    [DllImport("dismapi.dll")] private static extern int DismCloseSession(uint session);
    [DllImport("dismapi.dll")] private static extern int DismShutdown();
    /// <returns>0 = saine, 1 = réparable, 2 = non réparable</returns>
    public static int CheckImageHealth()
    {
        int hr = DismInitialize(0, null, null);
        if (hr < 0 && hr != unchecked((int)0xC0040001)) throw new InvalidOperationException($"DismInitialize 0x{hr:X8}");
        try
        {
            hr = DismOpenSession(DismOnline, null, null, out var session);
            if (hr < 0) throw new InvalidOperationException($"DismOpenSession 0x{hr:X8}");
            try
            {
                hr = DismCheckImageHealth(session, false, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var state);
                if (hr < 0) throw new InvalidOperationException($"DismCheckImageHealth 0x{hr:X8}");
                return state;
            }
            finally { DismCloseSession(session); }
        }
        finally { DismShutdown(); }
    }
}
