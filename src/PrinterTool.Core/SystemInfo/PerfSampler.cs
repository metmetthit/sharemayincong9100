using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.SystemInfo;

public sealed record PerfSnapshot(double CpuPercent, double? CpuMhz, long RamUsed, long RamTotal, double? GpuPercent, double NetBytesPerSec, long NetLinkBitsPerSec, double DiskPercent);

/// <summary>Bọc PDH (Performance Data Helper) — nhanh hơn System.Diagnostics.PerformanceCounter nhiều lần (khởi tạo vài ms thay vì ~800 ms). Tên bộ đếm luôn là tiếng Anh (PdhAddEnglishCounter).</summary>
internal sealed class PdhQuery : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x200;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)] private struct FmtValue { public uint CStatus; public double Value; }
    [StructLayout(LayoutKind.Sequential)] private struct FmtItem { public IntPtr Name; public FmtValue Value; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out FmtValue value);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufSize, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);

    private IntPtr _q;

    public PdhQuery() { if (PdhOpenQueryW(null, IntPtr.Zero, out _q) != 0) _q = IntPtr.Zero; }

    public IntPtr Add(string path)
    {
        if (_q == IntPtr.Zero) return IntPtr.Zero;
        return PdhAddEnglishCounterW(_q, path, IntPtr.Zero, out var c) == 0 ? c : IntPtr.Zero;
    }

    public bool Collect() => _q != IntPtr.Zero && PdhCollectQueryData(_q) == 0;

    public double? Value(IntPtr counter)
    {
        if (counter == IntPtr.Zero) return null;
        uint st = PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE, out _, out var v);
        return st == 0 && v.CStatus is 0 or 1 ? v.Value : null;
    }

    public List<(string Name, double Value)>? Array(IntPtr counter)
    {
        if (counter == IntPtr.Zero) return null;
        uint size = 0, count = 0;
        uint r = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE, ref size, out count, IntPtr.Zero);
        if (r != PDH_MORE_DATA || size == 0) return r == 0 ? new() : null;
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            r = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE, ref size, out count, buf);
            if (r != 0) return null;
            var list = new List<(string, double)>((int)count);
            int stride = Marshal.SizeOf<FmtItem>();
            for (int i = 0; i < count; i++)
            {
                var it = Marshal.PtrToStructure<FmtItem>(buf + i * stride);
                if (it.Value.CStatus is 0 or 1) list.Add((Marshal.PtrToStringUni(it.Name) ?? "", it.Value.Value));
            }
            return list;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void Dispose() { if (_q != IntPtr.Zero) { PdhCloseQuery(_q); _q = IntPtr.Zero; } }
}

/// <summary>
/// Lấy mẫu hiệu năng cho đồng hồ. Gọi <see cref="Init"/> + <see cref="Sample"/> trên luồng nền (không UI).
/// Lỗi bộ đếm nào → giá trị đó không có (GPU null → "—"), không ném.
/// </summary>
public sealed class PerfSampler : IDisposable
{
    private PdhQuery? _pdh;
    private IntPtr _cCpu, _cPerf, _cDisk, _cGpu;
    private bool _diskIsIdle = true;
    private NetworkInterface? _nic;
    private long _netPrevBytes = -1, _netPrevTicks;
    private readonly object _gate = new();
    public double BaseMhz { get; set; }

    public void Init()
    {
        lock (_gate)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                _pdh = new PdhQuery();
                _cCpu = _pdh.Add(@"\Processor Information(_Total)\% Processor Utility");
                if (_cCpu == IntPtr.Zero) _cCpu = _pdh.Add(@"\Processor(_Total)\% Processor Time");
                _cPerf = _pdh.Add(@"\Processor Information(_Total)\% Processor Performance");
                _cDisk = _pdh.Add(@"\PhysicalDisk(_Total)\% Idle Time");
                if (_cDisk == IntPtr.Zero) { _cDisk = _pdh.Add(@"\PhysicalDisk(_Total)\% Disk Time"); _diskIsIdle = false; }
                _cGpu = _pdh.Add(@"\GPU Engine(*)\Utilization Percentage");
                _pdh.Collect();   // mẫu nền; giá trị hợp lệ từ lần Collect thứ hai
            }
            catch (Exception ex) { Logger.Instance.Warn("SystemInfo: PDH lỗi: " + ex.Message); }
            long pdhMs = sw.ElapsedMilliseconds;
            _nic = SystemInfoCollector.ActiveAdapter();
            ReadNet(out _);
            Logger.Instance.Info($"SystemInfo: khởi tạo bộ đếm hiệu năng {sw.ElapsedMilliseconds} ms (PDH {pdhMs} ms; CPU {(_cCpu != IntPtr.Zero ? "có" : "không")}, ổ đĩa {(_cDisk != IntPtr.Zero ? "có" : "không")}, GPU {(_cGpu != IntPtr.Zero ? "có" : "không")})");
        }
    }

    /// <summary>Tên engine (bỏ phần pid_...) → dùng để cộng theo từng engine 3D.</summary>
    public static string EngineKey(string instance)
    {
        int i = instance.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
        return i >= 0 ? instance[(i + 1)..] : instance;
    }

    /// <summary>GPU % = engine 3D bận nhất (cộng mọi tiến trình trên cùng engine). Không có engine 3D → 0; không có bộ đếm → null.</summary>
    public static double? GpuPercent(IEnumerable<(string Name, double Value)>? items)
    {
        if (items is null) return null;
        var per = new Dictionary<string, double>();
        foreach (var (name, v) in items)
        {
            if (!name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)) continue;
            string k = EngineKey(name);
            per[k] = per.GetValueOrDefault(k) + v;
        }
        return per.Count == 0 ? 0 : Math.Clamp(per.Values.Max(), 0, 100);
    }

    private double ReadNet(out long linkBits)
    {
        linkBits = 0;
        try
        {
            if (_nic is null) { _nic = SystemInfoCollector.ActiveAdapter(); if (_nic is null) return 0; }
            var st = _nic.GetIPv4Statistics();
            long bytes = st.BytesReceived + st.BytesSent;
            long now = Stopwatch.GetTimestamp();
            try { linkBits = _nic.Speed; } catch { }
            double rate = 0;
            if (_netPrevBytes >= 0 && now > _netPrevTicks && bytes >= _netPrevBytes)
                rate = (bytes - _netPrevBytes) / ((now - _netPrevTicks) / (double)Stopwatch.Frequency);
            _netPrevBytes = bytes; _netPrevTicks = now;
            return rate;
        }
        catch { _nic = null; _netPrevBytes = -1; return 0; }
    }

    public PerfSnapshot Sample()
    {
        lock (_gate)
        {
            double cpu = 0, disk = 0; double? mhz = null, gpu = null;
            try
            {
                if (_pdh is not null && _pdh.Collect())
                {
                    cpu = Math.Clamp(_pdh.Value(_cCpu) ?? 0, 0, 100);
                    if (_pdh.Value(_cPerf) is { } perf && BaseMhz > 0) mhz = BaseMhz * perf / 100.0;
                    if (_pdh.Value(_cDisk) is { } d) disk = Math.Clamp(_diskIsIdle ? 100 - d : d, 0, 100);
                    gpu = GpuPercent(_pdh.Array(_cGpu));
                }
            }
            catch (Exception ex) { Logger.Instance.Warn("SystemInfo: lấy mẫu PDH lỗi: " + ex.Message); }
            var (total, used) = SystemInfoCollector.MemoryUsage();
            double net = ReadNet(out long link);
            return new PerfSnapshot(cpu, mhz, used, total, gpu, net, link, disk);
        }
    }

    public void Dispose() { lock (_gate) { _pdh?.Dispose(); _pdh = null; } }
}
