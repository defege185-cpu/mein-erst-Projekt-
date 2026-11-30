using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DashboardPC.Core;

public enum Part { Cpu, Ram, Gpu, Disk, Board }

/// <summary>Description courte d'un composant (affichée sous sa jauge).</summary>
public sealed record PartSummary(string Name, string Sub)
{
    public List<BrandTag> Brands { get; init; } = new();
}

/// <summary>Une rubrique de la fenêtre « Détails » : un titre et des lignes « clé : valeur ».</summary>
public sealed record DetailSection(string Title, List<(string Key, string Value)> Rows);

/// <summary>Informations sur le matériel (lecture seule, WMI et registre).</summary>
public static class Hardware
{
    private static string Clean(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", " ").Trim();
    private static string Ghz(double mhz) => string.Format(Fmt.Fr, "{0:0.00} GHz", mhz / 1000);
    private static List<ManagementBaseObject> Q(string wql, string ns = @"root\cimv2") { try { return Wmi.Query(ns, wql); } catch { return []; } }

    private static string MemType(int t) => t switch { 20 => "DDR", 21 => "DDR2", 24 => "DDR3", 26 => "DDR4", 34 => "DDR5", 30 => "LPDDR4", 35 => "LPDDR5", _ => "" };
    private static string Bus(int b) => b switch { 17 => "NVMe", 11 => "SATA", 7 => "USB", 10 => "SAS", 8 => "RAID", 3 => "ATA", 12 => "SD", _ => "" };
    private static string Media(int m) => m switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "" };

    /// <summary>Numéro du disque physique qui contient Windows (pour sa température).</summary>
    public static string? SystemDiskId()
    {
        var letter = Fixes.SystemDrive[..1];
        var p = Q($"SELECT DiskNumber FROM MSFT_Partition WHERE DriveLetter = '{letter}'", @"root\Microsoft\Windows\Storage").FirstOrDefault();
        return p == null ? null : p.Num("DiskNumber").ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Température du disque par les compteurs de fiabilité associés (MSFT_PhysicalDisk → MSFT_StorageReliabilityCounter).</summary>
    public static int? DiskTemperature(string deviceId)
    {
        using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", $"SELECT * FROM MSFT_PhysicalDisk WHERE DeviceId = '{deviceId}'");
        foreach (ManagementObject d in s.Get())
            foreach (ManagementObject rc in d.GetRelated("MSFT_StorageReliabilityCounter"))
            {
                var t = (int)rc.Num("Temperature");
                if (t is > 0 and < 120) return t;
            }
        return null;
    }

    public static Dictionary<Part, PartSummary> Summaries()
    {
        var d = new Dictionary<Part, PartSummary>();
        var cpu = Q("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor").FirstOrDefault();
        d[Part.Cpu] = cpu == null ? new(L.T("Processeur"), "") :
            new(Clean(cpu.Str("Name")), L.F("{0} cœurs / {1} threads · {2}", cpu.Num("NumberOfCores"), cpu.Num("NumberOfLogicalProcessors"), Ghz(cpu.Num("MaxClockSpeed")))) { Brands = Brands.Cpu(cpu.Str("Name")) };

        var mods = Q("SELECT Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType, Manufacturer, PartNumber FROM Win32_PhysicalMemory");
        var total = mods.Sum(m => m.Num("Capacity"));
        var speed = mods.Select(m => Math.Max(m.Num("ConfiguredClockSpeed"), 0)).DefaultIfEmpty(0).Max();
        if (speed == 0) speed = mods.Select(m => m.Num("Speed")).DefaultIfEmpty(0).Max();
        var type = MemType((int)mods.Select(m => m.Num("SMBIOSMemoryType")).DefaultIfEmpty(0).Max());
        d[Part.Ram] = new($"{Fmt.Size(total > 0 ? total : Native.Memory().ullTotalPhys)} {type}".Trim(),
            L.F("{0} barrette(s){1}", mods.Count, (speed > 0 ? L.F(" · {0:0} MT/s", speed) : "")))
            { Brands = Brands.Ram(mods.Select(m => (m.Str("Manufacturer"), m.Str("PartNumber"))), type) };

        var gpus = Q("SELECT Name, DriverVersion, PNPDeviceID FROM Win32_VideoController").Where(g => !System.Text.RegularExpressions.Regex.IsMatch(g.Str("Name"), "Basic Display|Remote|Mirror|Virtual|Indirect")).ToList();
        var gpu = gpus.OrderByDescending(g => GpuMemory(g.Str("Name"))).FirstOrDefault();
        d[Part.Gpu] = gpu == null ? new(L.T("Carte graphique"), "") :
            new(Clean(gpu.Str("Name")), (GpuMemory(gpu.Str("Name")) is var vram and > 0 ? Fmt.Size(vram) + " · " : "") + L.T("pilote ") + gpu.Str("DriverVersion"))
            { Brands = Brands.Gpu(gpu.Str("Name"), gpu.Str("PNPDeviceID")) };

        var id = SystemDiskId();
        var disk = Q("SELECT DeviceId, FriendlyName, MediaType, BusType, Size FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage")
            .FirstOrDefault(x => x.Str("DeviceId") == id);
        d[Part.Disk] = disk == null ? new(L.T("Disque Windows"), "") :
            new(Clean(disk.Str("FriendlyName")), string.Join(" · ", new[] { Fmt.Size(disk.Num("Size")), Media((int)disk.Num("MediaType")), Bus((int)disk.Num("BusType")) }.Where(s => s != "")))
            { Brands = Brands.Disk(disk.Str("FriendlyName"), Media((int)disk.Num("MediaType")), Bus((int)disk.Num("BusType"))) };

        var bb = Q("SELECT Manufacturer, Product FROM Win32_BaseBoard").FirstOrDefault();
        var bios = Q("SELECT SMBIOSBIOSVersion FROM Win32_BIOS").FirstOrDefault();
        d[Part.Board] = bb == null ? new(L.T("Carte mère"), "") :
            new(Clean($"{bb.Str("Manufacturer")} {bb.Str("Product")}"), bios == null ? "" : "BIOS " + Clean(bios.Str("SMBIOSBIOSVersion")))
            { Brands = Brands.Board(bb.Str("Manufacturer"), bb.Str("Product")) };
        return d;
    }

    /// <summary>Mémoire vidéo réelle (le registre donne la bonne valeur au-delà de 4 Go, contrairement à WMI).</summary>
    public static double GpuMemory(string name)
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return 0;
            foreach (var sub in cls.GetSubKeyNames())
            {
                using var k = cls.OpenSubKey(sub);
                if (k == null || !string.Equals(Convert.ToString(k.GetValue("DriverDesc")), name, StringComparison.OrdinalIgnoreCase)) continue;
                var v = k.GetValue("HardwareInformation.qwMemorySize") ?? k.GetValue("HardwareInformation.MemorySize");
                if (v is long l) return l;
                if (v is int i) return (uint)i;
                if (v is byte[] b && b.Length >= 8) return BitConverter.ToInt64(b, 0);
                if (v is byte[] b4 && b4.Length >= 4) return BitConverter.ToUInt32(b4, 0);
            }
        }
        catch { }
        return 0;
    }

    // ------------------------------------------------------------------ fenêtre « Détails »
    public static List<DetailSection> Details(Part part, LiveMonitor mon)
    {
        var s = new List<DetailSection>();
        switch (part)
        {
            case Part.Cpu:
                foreach (var c in Q("SELECT * FROM Win32_Processor"))
                {
                    var rows = new List<(string, string)>
                    {
                        (L.T("Modèle"), Clean(c.Str("Name"))), (L.T("Fabricant"), c.Str("Manufacturer")),
                        (L.T("Cœurs / threads"), $"{c.Num("NumberOfCores")} / {c.Num("NumberOfLogicalProcessors")}"),
                        (L.T("Fréquence de base"), Ghz(c.Num("MaxClockSpeed"))), (L.T("Fréquence actuelle"), Ghz(c.Num("CurrentClockSpeed"))),
                        (L.T("Cache L2"), Fmt.Size(c.Num("L2CacheSize") * 1024)), (L.T("Cache L3"), Fmt.Size(c.Num("L3CacheSize") * 1024)),
                        ("Socket", c.Str("SocketDesignation")),
                        (L.T("Virtualisation"), c.Bool("VirtualizationFirmwareEnabled") ? L.T("activée dans le BIOS") : L.T("désactivée (ou utilisée par Windows)")),
                        (L.T("Utilisation"), $"{mon.Cpu:0} %"),
                        (L.T("Température"), mon.CpuTemp is int ct ? L.F("{0} °C (source : {1})", ct, mon.Sources.GetValueOrDefault("app", "?")) : L.T("non communiquée par Windows : lancez HWiNFO ou LibreHardwareMonitor (gratuits) pour l'afficher ici")),
                    };
                    s.Add(new(L.T("Processeur"), rows));
                }
                break;

            case Part.Ram:
            {
                var m = Native.Memory();
                var arr = Q("SELECT MemoryDevices, MaxCapacityEx FROM Win32_PhysicalMemoryArray").FirstOrDefault();
                var mods = Q("SELECT * FROM Win32_PhysicalMemory");
                s.Add(new(L.T("Mémoire vive"), new()
                {
                    (L.T("Installée"), Fmt.Size(mods.Sum(x => x.Num("Capacity")))), (L.T("Utilisable par Windows"), Fmt.Size(m.ullTotalPhys)),
                    (L.T("Utilisée"), $"{Fmt.Size(m.ullTotalPhys - m.ullAvailPhys)} ({m.dwMemoryLoad} %)"), (L.T("Disponible"), Fmt.Size(m.ullAvailPhys)),
                    (L.T("Mémoire engagée"), L.F("{0} sur {1}", Fmt.Size(m.ullTotalPageFile - m.ullAvailPageFile), Fmt.Size(m.ullTotalPageFile))),
                    (L.T("Emplacements"), arr == null ? "?" : L.F("{0} utilisé(s) sur {1}", mods.Count, arr.Num("MemoryDevices"))),
                    (L.T("Maximum de la carte mère"), arr == null || arr.Num("MaxCapacityEx") <= 0 ? "?" : Fmt.Size(arr.Num("MaxCapacityEx") * 1024)),
                    (L.T("Température"), mon.RamTemp is int rt ? L.F("{0} °C (source : {1})", rt, mon.Sources.GetValueOrDefault("app", "?")) : L.T("non communiquée par Windows : lancez HWiNFO ou LibreHardwareMonitor (gratuits) pour l'afficher ici")),
                }));
                foreach (var x in mods)
                {
                    var conf = x.Num("ConfiguredClockSpeed"); var max = x.Num("Speed");
                    s.Add(new(L.T("Barrette ") + x.Str("DeviceLocator"), new()
                    {
                        (L.T("Capacité"), Fmt.Size(x.Num("Capacity"))), (L.T("Type"), MemType((int)x.Num("SMBIOSMemoryType"))),
                        (L.T("Vitesse actuelle"), conf > 0 ? $"{conf:0} MT/s" : "?"), (L.T("Vitesse maximale"), max > 0 ? $"{max:0} MT/s" : "?"),
                        (L.T("Fabricant"), Clean(x.Str("Manufacturer"))), (L.T("Référence"), Clean(x.Str("PartNumber"))),
                    }));
                }
                if (mods.Any(x => x.Num("ConfiguredClockSpeed") > 0 && x.Num("Speed") > x.Num("ConfiguredClockSpeed") * 1.1))
                    s.Add(new(L.T("Conseil"), [(L.T("Vitesse"), L.T("La mémoire tourne moins vite qu'elle ne le peut : activez le profil XMP / EXPO dans le BIOS."))]));
                break;
            }

            case Part.Gpu:
                foreach (var g in Q("SELECT * FROM Win32_VideoController"))
                {
                    var name = Clean(g.Str("Name"));
                    DateTime? drvDate = null;
                    try { drvDate = ManagementDateTimeConverter.ToDateTime(g.Str("DriverDate")); } catch { }
                    var rows = new List<(string, string)>
                    {
                        (L.T("Modèle"), name), (L.T("Fabricant"), g.Str("AdapterCompatibility")),
                        (L.T("Mémoire vidéo"), GpuMemory(g.Str("Name")) is var v and > 0 ? Fmt.Size(v) : "?"),
                        (L.T("Pilote"), g.Str("DriverVersion") + (drvDate != null ? L.F(" du {0:dd/MM/yyyy}", drvDate) : "")),
                        (L.T("Affichage"), g.Num("CurrentHorizontalResolution") > 0 ? L.F("{0} × {1} à {2} Hz", g.Num("CurrentHorizontalResolution"), g.Num("CurrentVerticalResolution"), g.Num("CurrentRefreshRate")) : "—"),
                    };
                    s.Add(new(name, rows));
                }
                if (s.Count > 0)
                {
                    var live = s[0].Rows;
                    live.Add((L.T("Utilisation (moteur 3D)"), mon.Gpu is double u ? $"{u:0} %" : "n/d"));
                    live.Add((L.T("Température"), mon.GpuTemp is int t ? L.F("{0} °C (source : {1})", t, mon.Sources.GetValueOrDefault("gpu", "?"))
                        : L.T("non communiquée par le pilote") + " — " + string.Join(" ; ", mon.Sources.Where(x => x.Key.StartsWith("gpu-error")).Select(x => x.Value))));
                    if (mon.GpuFan is int f && f > 0) live.Add((L.T("Ventilateur"), L.F("{0} tr/min", f)));
                    else if (mon.GpuFanPct is int fp) live.Add((L.T("Ventilateur"), $"{fp} %"));
                }
                var smi = LiveMonitor.NvidiaSmi();
                if (smi != null)
                {
                    var r = Proc.Run(null, smi, "--query-gpu=power.draw,power.limit,memory.used,memory.total,fan.speed,clocks.gr,clocks.max.gr --format=csv,noheader,nounits", log: false, timeoutMs: 8000);
                    var p = r.Lines.FirstOrDefault(l => l.Contains(','))?.Split(',').Select(x => x.Trim()).ToArray();
                    if (p is { Length: >= 7 })
                        s.Add(new(L.T("NVIDIA (nvidia-smi)"), new()
                        {
                            (L.T("Consommation"), L.F("{0} W sur {1} W", p[0], p[1])), (L.T("Mémoire vidéo utilisée"), L.F("{0} Mo sur {1} Mo", p[2], p[3])),
                            (L.T("Ventilateur"), $"{p[4]} %"), (L.T("Fréquence"), L.F("{0} MHz (max {1} MHz)", p[5], p[6])),
                        }));
                }
                break;

            case Part.Disk:
            {
                const string ns = @"root\Microsoft\Windows\Storage";
                var rel = Q("SELECT * FROM MSFT_StorageReliabilityCounter", ns).ToDictionary(x => x.Str("DeviceId"), x => x);
                foreach (var d in Q("SELECT * FROM MSFT_PhysicalDisk", ns))
                {
                    var rows = new List<(string, string)>
                    {
                        (L.T("Taille"), Fmt.Size(d.Num("Size"))),
                        (L.T("Type"), string.Join(" · ", new[] { Media((int)d.Num("MediaType")), Bus((int)d.Num("BusType")) }.Where(x => x != ""))),
                        (L.T("État"), (int)d.Num("HealthStatus") switch { 0 => L.T("bon état"), 1 => L.T("avertissement"), 2 => L.T("défaillant"), _ => L.T("inconnu") }),
                        (L.T("Micrologiciel"), d.Str("FirmwareVersion")),
                    };
                    try
                    {
                        if (d is ManagementObject mo && !rel.ContainsKey(d.Str("DeviceId")))
                            foreach (ManagementObject rc in mo.GetRelated("MSFT_StorageReliabilityCounter")) { rel[d.Str("DeviceId")] = rc; break; }
                    }
                    catch { }
                    if (rel.TryGetValue(d.Str("DeviceId"), out var c))
                    {
                        if (c.Num("Temperature") > 0) rows.Add((L.T("Température"), L.F("{0:0} °C (max relevé {1:0} °C)", c.Num("Temperature"), c.Num("TemperatureMax"))));
                        if (c.Num("Wear") > 0) rows.Add((L.T("Usure"), $"{c.Num("Wear"):0} %"));
                        if (c.Num("PowerOnHours") > 0) rows.Add((L.T("Heures de fonctionnement"), $"{c.Num("PowerOnHours"):0} h"));
                        rows.Add((L.T("Erreurs de lecture non corrigées"), $"{c.Num("ReadErrorsUncorrected"):0}"));
                    }
                    s.Add(new(L.F("Disque {0} : {1}", d.Str("DeviceId"), Clean(d.Str("FriendlyName"))), rows));
                }
                var vols = DriveInfo.GetDrives().Where(v => v.IsReady && v.DriveType == DriveType.Fixed)
                    .Select(v => (v.Name.TrimEnd('\\') + " " + v.VolumeLabel, L.F("{0} libres sur {1} ({2})", Fmt.Size(v.AvailableFreeSpace), Fmt.Size(v.TotalSize), v.DriveFormat))).ToList();
                s.Add(new(L.T("Lecteurs"), vols));
                break;
            }

            case Part.Board:
            {
                var bb = Q("SELECT * FROM Win32_BaseBoard").FirstOrDefault();
                var bios = Q("SELECT * FROM Win32_BIOS").FirstOrDefault();
                var cs = Q("SELECT Manufacturer, Model, SystemType FROM Win32_ComputerSystem").FirstOrDefault();
                DateTime? biosDate = null;
                try { if (bios != null) biosDate = ManagementDateTimeConverter.ToDateTime(bios.Str("ReleaseDate")); } catch { }
                object? sb = null;
                try { using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State"); sb = k?.GetValue("UEFISecureBootEnabled"); } catch { }
                var tpm = Q("SELECT SpecVersion, IsEnabled_InitialValue FROM Win32_Tpm", @"root\cimv2\Security\MicrosoftTpm").FirstOrDefault();
                s.Add(new(L.T("Carte mère"), new()
                {
                    (L.T("Fabricant"), Clean(bb?.Str("Manufacturer") ?? "")), (L.T("Modèle"), Clean(bb?.Str("Product") ?? "")), (L.T("Révision"), Clean(bb?.Str("Version") ?? "")),
                    (L.T("Ordinateur"), cs == null ? "" : Clean($"{cs.Str("Manufacturer")} {cs.Str("Model")}")),
                    (L.T("Température"), mon.BoardTemp is int t ? L.F("{0} °C (capteur ACPI)", t) : L.T("non communiquée par le BIOS")),
                }));
                s.Add(new(L.T("BIOS / UEFI"), new()
                {
                    (L.T("Fabricant"), Clean(bios?.Str("Manufacturer") ?? "")), ("Version", Clean(bios?.Str("SMBIOSBIOSVersion") ?? "")),
                    (L.T("Date"), biosDate is DateTime dt ? dt.ToString("dd/MM/yyyy") : "?"),
                    (L.T("Démarrage sécurisé (Secure Boot)"), sb is int v ? (v == 1 ? L.T("activé") : L.T("désactivé")) : L.T("non disponible (BIOS ancien mode)")),
                    (L.T("Puce TPM"), tpm == null ? L.T("non détectée") : "version " + tpm.Str("SpecVersion").Split(',')[0].Trim()),
                }));
                break;
            }
        }
        return s;
    }
}

/// <summary>Température et ventilateur de la carte graphique, comme le Gestionnaire des tâches (API D3DKMT de Windows, toutes marques).</summary>
public static class GpuSensors
{
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterInfo { public uint hAdapter; public uint LuidLow; public int LuidHigh; public uint NumOfSources; public int bPrecise; }
    [StructLayout(LayoutKind.Sequential)]
    private struct EnumAdapters2 { public uint NumAdapters; public IntPtr pAdapters; }
    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo { public uint hAdapter; public int Type; public IntPtr pData; public uint DataSize; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterPerfData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PCIEBandwidth;
        public uint FanRPM, Power;
        public ulong Temperature;   // dixièmes de degré
        public byte PowerStateOverride;
    }
    [StructLayout(LayoutKind.Sequential)] private struct CloseAdapter { public uint hAdapter; }
    [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 e);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo q);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref CloseAdapter c);
    private const int AdapterPerfDataType = 62;   // KMTQAITYPE_ADAPTERPERFDATA

    public static (int? Temp, int? Fan) Read()
    {
        int? best = null, fan = null;
        var e = new EnumAdapters2();
        if (D3DKMTEnumAdapters2(ref e) != 0 || e.NumAdapters == 0) return (null, null);
        int size = Marshal.SizeOf<AdapterInfo>();
        var buf = Marshal.AllocHGlobal(size * (int)e.NumAdapters);
        try
        {
            e.pAdapters = buf;
            if (D3DKMTEnumAdapters2(ref e) != 0) return (null, null);
            for (int i = 0; i < e.NumAdapters; i++)
            {
                var a = Marshal.PtrToStructure<AdapterInfo>(buf + i * size);
                var perf = Marshal.AllocHGlobal(Marshal.SizeOf<AdapterPerfData>());
                try
                {
                    Marshal.StructureToPtr(new AdapterPerfData(), perf, false);
                    var q = new QueryAdapterInfo { hAdapter = a.hAdapter, Type = AdapterPerfDataType, pData = perf, DataSize = (uint)Marshal.SizeOf<AdapterPerfData>() };
                    if (D3DKMTQueryAdapterInfo(ref q) == 0)
                    {
                        var p = Marshal.PtrToStructure<AdapterPerfData>(perf);
                        var t = (int)Math.Round(p.Temperature / 10.0);
                        if (t is > 5 and < 125 && (best == null || t > best)) { best = t; fan = p.FanRPM > 0 && p.FanRPM < 20000 ? (int)p.FanRPM : null; }
                    }
                }
                finally { Marshal.FreeHGlobal(perf); }
                var c = new CloseAdapter { hAdapter = a.hAdapter };
                D3DKMTCloseAdapter(ref c);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return (best, fan);
    }
}
