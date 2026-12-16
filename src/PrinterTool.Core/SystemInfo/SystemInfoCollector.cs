using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.SystemInfo;

/// <summary>
/// Đọc cấu hình máy (chỉ đọc). Các mục chạy SONG SONG trên luồng nền; mỗi mục xong là báo ngay (<c>onSection</c>) để giao diện hiện dần.
/// Mọi lỗi WMI → "Không đọc được" cho trường đó, không bao giờ ném ra ngoài.
/// </summary>
public static class SystemInfoCollector
{
    public static readonly (string Id, string Title)[] SectionOrder =
    {
        ("machine", "Máy"), ("board", "Bo mạch chủ"), ("bios", "BIOS/UEFI"), ("cpu", "CPU"), ("ram", "RAM"), ("gpu", "Card đồ hoạ (GPU)"),
        ("disk", "Ổ cứng"), ("net", "Mạng"), ("os", "Hệ điều hành"), ("display", "Màn hình"),
    };

    /// <summary>MaxClockSpeed (MHz) của CPU đầu tiên, đặt khi quét xong mục CPU — dùng tính xung hiện tại cho đồng hồ.</summary>
    public static double CpuMaxMhz { get; private set; }

    public static string TitleOf(string id) => SectionOrder.First(s => s.Id == id).Title;

    public static async Task<SystemReport> ScanAsync(Action<ReportSection>? onSection = null, CancellationToken ct = default)
    {
        var total = Stopwatch.StartNew();
        var disks = new SimpleTable { Headers = { "Loại", "Tên / Ổ", "Dung lượng", "Còn trống", "Kiểu", "Bus / Hệ tệp", "Serial" } };
        var ram = new SimpleTable { Headers = { "Khe", "Dung lượng", "Loại", "Bus (MHz)", "Hãng", "Mã linh kiện" } };

        var work = new Dictionary<string, Func<ReportSection, Task>>
        {
            ["machine"] = FillMachine, ["board"] = FillBoard, ["bios"] = FillBios, ["cpu"] = FillCpu,
            ["ram"] = s => FillRam(s, ram), ["gpu"] = FillGpu, ["disk"] = s => FillDisk(s, disks),
            ["net"] = FillNet, ["os"] = FillOs, ["display"] = FillDisplay,
        };

        var tasks = SectionOrder.Select(o => Task.Run(async () =>
        {
            var sec = new ReportSection { Id = o.Id, Title = o.Title };
            var sw = Stopwatch.StartNew();
            try { await work[o.Id](sec).ConfigureAwait(false); }
            catch (Exception ex)
            {
                Logger.Instance.Warn($"SystemInfo: mục {o.Id} lỗi: {ex.GetType().Name}: {ex.Message}");
                if (sec.Rows.Count == 0) sec.Add("Trạng thái", null);
            }
            sec.ElapsedMs = sw.ElapsedMilliseconds;
            if (!ct.IsCancellationRequested) { try { onSection?.Invoke(sec); } catch (Exception ex) { Logger.Instance.Warn("SystemInfo: onSection lỗi: " + ex.Message); } }
            return sec;
        }, ct)).ToArray();

        var secs = await Task.WhenAll(tasks).ConfigureAwait(false);
        var report = new SystemReport { Disks = disks, Ram = ram };
        report.Sections.AddRange(secs);
        Logger.Instance.Info("SystemInfo: quét xong " + total.ElapsedMilliseconds + " ms — " + string.Join(", ", secs.Select(s => $"{s.Id}={s.ElapsedMs}ms")));
        return report;
    }

    // ------------------------------------------------------------------ từng mục

    private static async Task FillMachine(ReportSection s)
    {
        var tCs = Wmi.QueryAsync("SELECT Name, Manufacturer, Model, PCSystemType FROM Win32_ComputerSystem");
        var tProd = Wmi.QueryAsync("SELECT UUID, IdentifyingNumber FROM Win32_ComputerSystemProduct");
        var tEnc = Wmi.QueryAsync("SELECT ChassisTypes, SerialNumber FROM Win32_SystemEnclosure");
        await Task.WhenAll(tCs, tProd, tEnc).ConfigureAwait(false);
        var cs = tCs.Result?.FirstOrDefault(); var prod = tProd.Result?.FirstOrDefault(); var enc = tEnc.Result?.FirstOrDefault();
        string kind = enc is null ? SysText.Unreadable : SysFormat.ChassisKind(Wmi.IntArray(enc, "ChassisTypes"));
        if ((kind == "Khác" || kind == SysText.Unreadable) && cs is not null && Wmi.Int(cs, "PCSystemType") == 2) kind = "Laptop";
        s.Add("Tên máy", Environment.MachineName)
         .Add("Loại máy", kind)
         .Add("Hãng", cs is null ? null : Wmi.Str(cs, "Manufacturer"))
         .Add("Model", cs is null ? null : Wmi.Str(cs, "Model"))
         .Add("UUID", prod is null ? null : Wmi.Str(prod, "UUID"))
         .Add("Số serial", Wmi.Str(prod ?? new(), "IdentifyingNumber") is { Length: > 0 } sn ? sn : (enc is null ? null : Wmi.Str(enc, "SerialNumber")));
    }

    private static async Task FillBoard(ReportSection s)
    {
        var b = (await Wmi.QueryAsync("SELECT Manufacturer, Product, SerialNumber, Version FROM Win32_BaseBoard").ConfigureAwait(false))?.FirstOrDefault();
        s.Add("Hãng", b is null ? null : Wmi.Str(b, "Manufacturer"))
         .Add("Model", b is null ? null : Wmi.Str(b, "Product"))
         .Add("Số serial", b is null ? null : Wmi.Str(b, "SerialNumber"))
         .Add("Phiên bản", b is null ? null : Wmi.Str(b, "Version"));
    }

    [DllImport("kernel32.dll")] private static extern bool GetFirmwareType(out uint firmwareType);

    public static string FirmwareMode()
    {
        try { if (GetFirmwareType(out uint t)) return t == 2 ? "UEFI" : t == 1 ? "Legacy BIOS" : SysText.Unreadable; }
        catch { }
        return SysText.Unreadable;
    }

    public static string SecureBootState(bool uefi)
    {
        if (!uefi) return "Không áp dụng (Legacy)";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            if (k?.GetValue("UEFISecureBootEnabled") is int v) return v == 1 ? "Bật" : "Tắt";
        }
        catch { }
        return SysText.Unreadable;
    }

    private static async Task FillBios(ReportSection s)
    {
        var b = (await Wmi.QueryAsync("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate, Version FROM Win32_BIOS").ConfigureAwait(false))?.FirstOrDefault();
        string mode = FirmwareMode();
        s.Add("Hãng", b is null ? null : Wmi.Str(b, "Manufacturer"))
         .Add("Phiên bản", b is null ? null : (Wmi.Str(b, "SMBIOSBIOSVersion") ?? Wmi.Str(b, "Version")))
         .Add("Ngày phát hành", b is null ? null : Wmi.Date(b, "ReleaseDate")?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture))
         .Add("Chế độ khởi động", mode)
         .Add("Secure Boot", SecureBootState(mode == "UEFI"));
    }

    private static async Task FillCpu(ReportSection s)
    {
        var list = await Wmi.QueryAsync("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, SocketDesignation FROM Win32_Processor").ConfigureAwait(false);
        var c = list?.FirstOrDefault();
        long cores = list?.Sum(x => Wmi.Long(x, "NumberOfCores") ?? 0) ?? 0;
        long threads = list?.Sum(x => Wmi.Long(x, "NumberOfLogicalProcessors") ?? 0) ?? 0;
        long? mhz = c is null ? null : Wmi.Long(c, "MaxClockSpeed");
        if (mhz is > 0) CpuMaxMhz = mhz.Value;
        s.Add("Tên", c is null ? null : SysFormat.Clean(Wmi.Str(c, "Name")))
         .Add("Nhân / Luồng", cores > 0 ? $"{cores} nhân / {(threads > 0 ? threads : Environment.ProcessorCount)} luồng" : $"{Environment.ProcessorCount} luồng")
         .Add("Xung định mức", mhz is > 0 ? $"{(mhz.Value / 1000.0).ToString("0.00", CultureInfo.InvariantCulture)} GHz" : null)
         .Add("Socket", c is null ? null : Wmi.Str(c, "SocketDesignation"));
        if (list is { Count: > 1 }) s.Add("Số CPU vật lý", list.Count.ToString());
    }

    private static async Task FillRam(ReportSection s, SimpleTable table)
    {
        var tMods = Wmi.QueryAsync("SELECT Capacity, Speed, ConfiguredClockSpeed, Manufacturer, DeviceLocator, BankLabel, PartNumber, SMBIOSMemoryType FROM Win32_PhysicalMemory");
        var mods = await tMods.ConfigureAwait(false);
        long total = TotalPhysicalMemory();
        s.Add("Tổng dung lượng", total > 0 ? SysFormat.Gb(total) : null);
        if (mods is null) { s.Add("Chi tiết các thanh", null); return; }
        s.Add("Số thanh RAM", mods.Count.ToString());
        int n = 0;
        foreach (var m in mods)
        {
            n++;
            string slot = SysFormat.Clean(Wmi.Str(m, "DeviceLocator") ?? $"Khe {n}");
            long cap = Wmi.Long(m, "Capacity") ?? -1;
            string type = SysFormat.MemoryType(Wmi.Int(m, "SMBIOSMemoryType"));
            long bus = Wmi.Long(m, "ConfiguredClockSpeed") is > 0 ? Wmi.Long(m, "ConfiguredClockSpeed")!.Value : (Wmi.Long(m, "Speed") ?? 0);
            string vendor = Wmi.Str(m, "Manufacturer") is { Length: > 0 } v ? v : SysText.Unreadable;
            string part = Wmi.Str(m, "PartNumber") ?? "";
            string desc = $"{SysFormat.Gb(cap)}{(type.Length > 0 ? " " + type : "")}{(bus > 0 ? $" {bus} MHz" : "")} — {vendor}{(part.Length > 0 ? " — " + part : "")}";
            s.Add($"{slot}", desc);
            table.Rows.Add(new[] { slot, SysFormat.Gb(cap), type, bus > 0 ? bus.ToString() : "", vendor, part });
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    public static long TotalPhysicalMemory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? (long)m.ullTotalPhys : -1;
    }

    public static (long Total, long Used) MemoryUsage()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return (-1, -1);
        return ((long)m.ullTotalPhys, (long)(m.ullTotalPhys - m.ullAvailPhys));
    }

    private static Dictionary<string, long> ReadRegistryVram()
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return map;
            foreach (string name in cls.GetSubKeyNames())
            {
                if (name.Length != 4 || !name.All(char.IsDigit)) continue;
                try
                {
                    using var k = cls.OpenSubKey(name);
                    if (k?.GetValue("DriverDesc") is not string desc) continue;
                    object? v = k.GetValue("HardwareInformation.qwMemorySize");
                    long q = v switch { long l => l, byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0), byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0), int i => (uint)i, _ => 0 };
                    if (q > 0) map[desc] = q;
                }
                catch { }
            }
        }
        catch { }
        return map;
    }

    private static async Task FillGpu(ReportSection s)
    {
        var tList = Wmi.QueryAsync("SELECT Name, AdapterRAM, DriverVersion FROM Win32_VideoController");
        var tReg = Task.Run(ReadRegistryVram);
        await Task.WhenAll(tList, tReg).ConfigureAwait(false);
        var list = tList.Result; var reg = tReg.Result;
        if (list is null || list.Count == 0) { s.Add("Card đồ hoạ", null); return; }
        int n = 0;
        foreach (var g in list)
        {
            n++;
            string name = SysFormat.Clean(Wmi.Str(g, "Name"));
            string prefix = list.Count > 1 ? $"GPU {n}: " : "";
            reg.TryGetValue(Wmi.Str(g, "Name") ?? "", out long qw);
            long vram = SysFormat.SelectVram(Wmi.Long(g, "AdapterRAM"), qw > 0 ? qw : null);
            s.Add(prefix + "Tên", name).Add(prefix + "VRAM", vram > 0 ? SysFormat.Gb(vram) : null).Add(prefix + "Phiên bản driver", Wmi.Str(g, "DriverVersion"));
        }
    }

    private static async Task FillDisk(ReportSection s, SimpleTable table)
    {
        var tPhys = Wmi.QueryAsync("SELECT DeviceId, FriendlyName, Size, MediaType, BusType, SerialNumber FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage");
        var tLegacy = Wmi.QueryAsync("SELECT Index, Model, Size, SerialNumber, InterfaceType FROM Win32_DiskDrive");
        await Task.WhenAll(tPhys, tLegacy).ConfigureAwait(false);
        var phys = tPhys.Result; var legacy = tLegacy.Result;
        if (phys is { Count: > 0 })
        {
            foreach (var d in phys.OrderBy(x => int.TryParse(Wmi.Str(x, "DeviceId"), out int i) ? i : 99))
            {
                string name = SysFormat.Clean(Wmi.Str(d, "FriendlyName"));
                long size = Wmi.Long(d, "Size") ?? -1;
                string kind = SysFormat.DiskKind(Wmi.Int(d, "MediaType"), Wmi.Int(d, "BusType"), name);
                string bus = SysFormat.BusName(Wmi.Int(d, "BusType"));
                string serial = Wmi.Str(d, "SerialNumber") ?? "";
                string id = Wmi.Str(d, "DeviceId") ?? "?";
                s.Add($"Ổ {id}", $"{name} — {SysFormat.Gb(size)} — {kind} — {bus}");
                if (serial.Length > 0) s.Add($"   Serial ổ {id}", serial);
                table.Rows.Add(new[] { "Ổ vật lý", name, SysFormat.Gb(size), "", kind, bus, serial });
            }
        }
        else if (legacy is { Count: > 0 })
        {
            foreach (var d in legacy)
            {
                string name = SysFormat.Clean(Wmi.Str(d, "Model"));
                long size = Wmi.Long(d, "Size") ?? -1;
                string kind = SysFormat.DiskKind(null, null, name);
                string bus = Wmi.Str(d, "InterfaceType") ?? "";
                string serial = Wmi.Str(d, "SerialNumber") ?? "";
                s.Add($"Ổ {Wmi.Str(d, "Index")}", $"{name} — {SysFormat.Gb(size)} — {kind} — {bus}");
                if (serial.Length > 0) s.Add($"   Serial ổ {Wmi.Str(d, "Index")}", serial);
                table.Rows.Add(new[] { "Ổ vật lý", name, SysFormat.Gb(size), "", kind, bus, serial });
            }
        }
        else s.Add("Ổ vật lý", null);

        try
        {
            foreach (var di in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed || x.DriveType == DriveType.Removable))
            {
                if (!di.IsReady) continue;
                string letter = di.Name.TrimEnd('\\');
                string label = string.IsNullOrWhiteSpace(di.VolumeLabel) ? "" : $" ({di.VolumeLabel})";
                double pct = di.TotalSize > 0 ? 100.0 * di.AvailableFreeSpace / di.TotalSize : 0;
                s.Add($"Phân vùng {letter}", $"{SysFormat.Gb(di.TotalSize)}, còn trống {SysFormat.Gb(di.AvailableFreeSpace)} ({pct.ToString("0", CultureInfo.InvariantCulture)}%) — {di.DriveFormat}{label}");
                table.Rows.Add(new[] { "Phân vùng", letter + label, SysFormat.Gb(di.TotalSize), SysFormat.Gb(di.AvailableFreeSpace), "", di.DriveFormat, "" });
            }
        }
        catch (Exception ex) { Logger.Instance.Warn("SystemInfo: đọc phân vùng lỗi: " + ex.Message); s.Add("Phân vùng", null); }
    }

    /// <summary>Card mạng đang dùng: Up, không loopback/tunnel, ưu tiên có gateway IPv4.</summary>
    public static NetworkInterface? ActiveAdapter()
    {
        try
        {
            var all = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .ToList();
            bool HasGw(NetworkInterface n) => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any));
            return all.FirstOrDefault(HasGw) ?? all.FirstOrDefault(n => n.GetIPProperties().UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork));
        }
        catch { return null; }
    }

    private static Task FillNet(ReportSection s)
    {
        var nic = ActiveAdapter();
        if (nic is null) { s.Add("Adapter đang dùng", "Không có kết nối mạng"); return Task.CompletedTask; }
        var ip = nic.GetIPProperties();
        string mac = string.Join("-", nic.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
        s.Add("Adapter đang dùng", $"{nic.Name} — {nic.Description}")
         .Add("Loại", nic.NetworkInterfaceType switch { NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => "Cáp mạng (Ethernet)", NetworkInterfaceType.Wireless80211 => "Wi-Fi", var t => t.ToString() })
         .Add("Địa chỉ MAC", mac.Length > 0 ? mac : null)
         .Add("IPv4", string.Join(", ", ip.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).Select(u => u.Address.ToString())))
         .Add("Gateway", string.Join(", ", ip.GatewayAddresses.Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)).Select(g => g.Address.ToString())))
         .Add("DNS", string.Join(", ", ip.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).Select(d => d.ToString())));
        try { if (nic.Speed > 0) s.Add("Tốc độ liên kết", nic.Speed >= 1_000_000_000 ? $"{nic.Speed / 1_000_000_000.0:0.#} Gbps" : $"{nic.Speed / 1_000_000} Mbps"); } catch { }
        return Task.CompletedTask;
    }

    private static async Task FillOs(ReportSection s)
    {
        var tOs = Wmi.QueryAsync("SELECT Caption, Version, BuildNumber, OSArchitecture, InstallDate, LastBootUpTime FROM Win32_OperatingSystem");
        var tLic = Wmi.QueryAsync("SELECT Name, Description, LicenseStatus FROM SoftwareLicensingProduct WHERE PartialProductKey IS NOT NULL AND ApplicationID = '55c92734-d682-4d71-983e-d6ec3f16059f'");
        await Task.WhenAll(tOs, tLic).ConfigureAwait(false);
        var o = tOs.Result?.FirstOrDefault();
        string? ubr = null, display = null;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            ubr = k?.GetValue("UBR")?.ToString();
            display = (k?.GetValue("DisplayVersion") ?? k?.GetValue("ReleaseId"))?.ToString();
        }
        catch { }
        string? build = o is null ? null : Wmi.Str(o, "BuildNumber");
        DateTime? boot = o is null ? null : Wmi.Date(o, "LastBootUpTime");
        TimeSpan up = boot is DateTime b ? DateTime.Now - b : TimeSpan.FromMilliseconds(Environment.TickCount64);
        s.Add("Tên", o is null ? null : SysFormat.Clean(Wmi.Str(o, "Caption")))
         .Add("Phiên bản", display is null ? (o is null ? null : Wmi.Str(o, "Version")) : $"{display}")
         .Add("Build", build is null ? null : (ubr is null ? build : $"{build}.{ubr}"))
         .Add("Kiến trúc", o is null ? (Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit") : Wmi.Str(o, "OSArchitecture"))
         .Add("Ngày cài", o is null ? null : Wmi.Date(o, "InstallDate")?.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture))
         .Add("Thời gian chạy (uptime)", SysFormat.Duration(up));
        var lic = tLic.Result;
        if (lic is null) s.Add("Kích hoạt Windows", null);
        else if (lic.Count == 0) s.Add("Kích hoạt Windows", "Không tìm thấy giấy phép Windows đang dùng");
        else
        {
            var l = lic.FirstOrDefault(x => Wmi.Int(x, "LicenseStatus") == 1) ?? lic[0];
            s.Add("Kích hoạt Windows", SysFormat.ActivationText(Wmi.Int(l, "LicenseStatus")));
            if (Wmi.Str(l, "Description") is { Length: > 0 } d) s.Add("Loại giấy phép", d);
        }
    }

    // ---- màn hình (user32) ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency, dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevices(string? device, uint index, ref DISPLAY_DEVICE dd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);

    private static Task FillDisplay(ReportSection s)
    {
        int n = 0;
        try
        {
            for (uint i = 0; i < 16; i++)
            {
                var adapter = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevices(null, i, ref adapter, 0)) break;
                if ((adapter.StateFlags & 1) == 0) continue; // ATTACHED_TO_DESKTOP
                var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (!EnumDisplaySettings(adapter.DeviceName, -1, ref dm)) continue;
                var mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                string monName = EnumDisplayDevices(adapter.DeviceName, 0, ref mon, 0) ? mon.DeviceString : "Màn hình";
                n++;
                bool primary = (adapter.StateFlags & 4) != 0;
                s.Add($"Màn hình {n}{(primary ? " (chính)" : "")}", $"{monName} — {dm.dmPelsWidth}×{dm.dmPelsHeight} — {dm.dmDisplayFrequency} Hz");
            }
        }
        catch (Exception ex) { Logger.Instance.Warn("SystemInfo: đọc màn hình lỗi: " + ex.Message); }
        if (n == 0) s.Add("Màn hình", null);
        return Task.CompletedTask;
    }
}
