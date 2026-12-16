using System.Text.Json;
using ClosedXML.Excel;
using PrinterTool.Core.SystemInfo;

namespace PrinterTool.Tests;

public class SystemInfoTests
{
    private static SystemReport Fake()
    {
        var r = new SystemReport { MachineName = "PC TEST/1", CreatedAt = new DateTime(2026, 12, 17, 9, 5, 0) };
        r.Sections.Add(new ReportSection { Id = "machine", Title = "Máy" }.Add("Tên máy", "PC TEST").Add("Loại máy", "Laptop").Add("Số serial", "00123456"));
        r.Sections.Add(new ReportSection { Id = "cpu", Title = "CPU" }.Add("Tên", "Intel Core i5").Add("Socket", null));
        r.Disks.Headers.AddRange(new[] { "Loại", "Tên", "Dung lượng" });
        r.Disks.Rows.Add(new[] { "Ổ vật lý", "Samsung SSD", "476.9 GB" });
        r.Disks.Rows.Add(new[] { "Phân vùng", "C:", "476 GB" });
        r.Ram.Headers.AddRange(new[] { "Khe", "Dung lượng" });
        r.Ram.Rows.Add(new[] { "DIMM1", "8 GB" });
        return r;
    }

    [Theory]
    [InlineData(new[] { 3 }, "Desktop")]
    [InlineData(new[] { 9 }, "Laptop")]
    [InlineData(new[] { 10 }, "Laptop")]
    [InlineData(new[] { 13 }, "All-in-One")]
    [InlineData(new[] { 23 }, "Máy chủ")]
    [InlineData(new[] { 30 }, "Máy tính bảng")]
    [InlineData(new[] { 2 }, "Khác")]
    public void ChassisKind_maps(int[] types, string expected) => Assert.Equal(expected, SysFormat.ChassisKind(types));

    [Fact]
    public void ChassisKind_null_is_unreadable() => Assert.Equal(SysText.Unreadable, SysFormat.ChassisKind(null));

    [Fact]
    public void SelectVram_prefers_registry_when_adapterram_overflows()
    {
        Assert.Equal(8L << 30, SysFormat.SelectVram(4293918720L, 8L << 30));
        Assert.Equal(8L << 30, SysFormat.SelectVram(0xFFFFFFFFL, 8L << 30));
        Assert.Equal(2L << 30, SysFormat.SelectVram(2L << 30, null));
        Assert.Equal(2L << 30, SysFormat.SelectVram(2L << 30, 0));
        Assert.Equal(-1, SysFormat.SelectVram(null, null));
        Assert.Equal(2L << 30, SysFormat.SelectVram(null, 2L << 30));
    }

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(1073741824L, "1 GB")]
    [InlineData(-5L, "—")]
    public void Bytes_format(long b, string expected) => Assert.Equal(expected, SysFormat.Bytes(b));

    [Fact]
    public void Gb_and_Rate_format()
    {
        Assert.Equal("931.5 GB", SysFormat.Gb(1000204886016));
        Assert.Equal("512 KB/s", SysFormat.Rate(512 * 1024));
        Assert.Equal("1.5 MB/s", SysFormat.Rate(1.5 * 1048576));
        Assert.Equal("10 B/s", SysFormat.Rate(10));
    }

    [Fact]
    public void Duration_format()
    {
        Assert.Equal("2 ngày 3 giờ 4 phút", SysFormat.Duration(new TimeSpan(2, 3, 4, 0)));
        Assert.Equal("5 giờ 6 phút", SysFormat.Duration(new TimeSpan(5, 6, 0)));
    }

    [Theory]
    [InlineData(1, "Đã kích hoạt (Licensed)")]
    [InlineData(0, "Chưa cấp phép (Unlicensed)")]
    [InlineData(5, "Chưa kích hoạt — thông báo (Notification)")]
    public void ActivationText_maps(int status, string expected) => Assert.Equal(expected, SysFormat.ActivationText(status));

    [Fact]
    public void ActivationText_null_and_unknown()
    {
        Assert.Equal(SysText.Unreadable, SysFormat.ActivationText(null));
        Assert.Contains("99", SysFormat.ActivationText(99));
    }

    [Fact]
    public void MaskKey_never_returns_full_key()
    {
        string masked = SysFormat.MaskKey("AAAAA-BBBBB-CCCCC-DDDDD-EEEEE");
        Assert.EndsWith("EEEEE", masked);
        Assert.DoesNotContain("AAAAA", masked);
    }

    [Fact]
    public void DiskKind_and_bus()
    {
        Assert.Equal("SSD NVMe", SysFormat.DiskKind(4, 17));
        Assert.Equal("HDD", SysFormat.DiskKind(3, 11));
        Assert.Equal("SSD", SysFormat.DiskKind(4, 11));
        Assert.Equal("NVMe", SysFormat.BusName(17));
        Assert.Equal("SATA", SysFormat.BusName(11));
        Assert.Equal("DDR4", SysFormat.MemoryType(26));
    }

    [Fact]
    public void FileName_default_pattern()
    {
        var r = Fake();
        Assert.Equal("CauHinh_PC_TEST_1_20261217_0905", r.DefaultFileName());
    }

    [Fact]
    public void Text_report_contains_sections_and_unreadable()
    {
        string t = ReportWriters.ToText(Fake());
        Assert.Contains("[Máy]", t);
        Assert.Contains("Loại máy", t);
        Assert.Contains("Laptop", t);
        Assert.Contains("Socket", t);
        Assert.Contains(SysText.Unreadable, t);
    }

    [Fact]
    public void Json_report_is_valid_and_has_rows()
    {
        using var doc = JsonDocument.Parse(ReportWriters.ToJson(Fake()));
        var secs = doc.RootElement.GetProperty("sections");
        Assert.Equal(2, secs.GetArrayLength());
        Assert.Equal("machine", secs[0].GetProperty("id").GetString());
        Assert.Equal("Laptop", secs[0].GetProperty("rows")[1].GetProperty("value").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("disks").GetProperty("rows").GetArrayLength());
    }

    [Fact]
    public void Excel_export_creates_valid_workbook()
    {
        string path = Path.Combine(Path.GetTempPath(), "pt_sysinfo_" + Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            ReportWriters.ToExcel(Fake(), path);
            using var wb = new XLWorkbook(path);
            Assert.Equal(new[] { "Cấu hình", "Ổ đĩa", "RAM" }, wb.Worksheets.Select(w => w.Name).ToArray());
            var ws = wb.Worksheet("Cấu hình");
            Assert.Equal("Mục", ws.Cell(1, 1).GetString());
            Assert.Equal("Giá trị", ws.Cell(1, 2).GetString());
            Assert.Equal("Máy", ws.Cell(2, 1).GetString());
            Assert.Equal("Tên máy", ws.Cell(3, 1).GetString().Trim());
            Assert.Equal("PC TEST", ws.Cell(3, 2).GetString());
            Assert.Equal("00123456", ws.Cell(5, 2).GetString());   // số serial giữ nguyên số 0 đầu
            Assert.Equal("Samsung SSD", wb.Worksheet("Ổ đĩa").Cell(2, 2).GetString());
            Assert.Equal("DIMM1", wb.Worksheet("RAM").Cell(2, 1).GetString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Pdf_lines_include_title_and_rows()
    {
        var lines = PdfExport.BuildLines(Fake());
        Assert.Equal(2, lines[0].Kind);
        Assert.Contains(lines, l => l.Kind == 1 && l.Text == "CPU");
        Assert.Contains(lines, l => l.Text.StartsWith("Tên máy\t"));
    }

    [Fact]
    public void GpuEngineKey_strips_pid()
    {
        Assert.Equal("luid_0x00000000_0x0000D3F4_phys_0_eng_0_engtype_3D", PerfSampler.EngineKey("pid_1234_luid_0x00000000_0x0000D3F4_phys_0_eng_0_engtype_3D"));
    }

    [Fact]
    public void GpuPercent_sums_per_engine_and_takes_busiest_3d()
    {
        var items = new List<(string, double)>
        {
            ("pid_1_luid_0x0_0x1_phys_0_eng_0_engtype_3D", 20), ("pid_2_luid_0x0_0x1_phys_0_eng_0_engtype_3D", 15),
            ("pid_1_luid_0x0_0x1_phys_0_eng_1_engtype_3D", 10), ("pid_1_luid_0x0_0x1_phys_0_eng_2_engtype_VideoDecode", 90),
        };
        Assert.Equal(35, PerfSampler.GpuPercent(items));
        Assert.Equal(0, PerfSampler.GpuPercent(new List<(string, double)>()));
        Assert.Null(PerfSampler.GpuPercent(null));
        Assert.Equal(100, PerfSampler.GpuPercent(new List<(string, double)> { ("pid_1_luid_a_eng_0_engtype_3D", 70), ("pid_2_luid_a_eng_0_engtype_3D", 70) }));
    }

    [Fact]
    public void PerfSampler_returns_sane_snapshot()
    {
        using var s = new PerfSampler();
        s.Init();
        Thread.Sleep(300);
        var p = s.Sample();
        Assert.InRange(p.CpuPercent, 0, 100);
        Assert.InRange(p.DiskPercent, 0, 100);
        Assert.True(p.RamTotal > 0 && p.RamUsed > 0 && p.RamUsed <= p.RamTotal);
        if (p.GpuPercent is { } g) Assert.InRange(g, 0, 100);
    }

    [Theory]
    [InlineData("cau hinh", "Cấu hình máy", true)]
    [InlineData("CẤU HÌNH", "Cấu hình máy", true)]
    [InlineData("don dep", "Dọn dẹp", true)]
    [InlineData("driver", "Driver máy tính", true)]
    [InlineData("may tinh", "Driver máy tính", true)]
    [InlineData("xyz", "Dọn dẹp", false)]
    [InlineData("", "Dọn dẹp", true)]
    [InlineData("  ", "Dọn dẹp", true)]
    [InlineData("duong", "Đường", true)]
    public void NavSearch_accent_insensitive(string query, string title, bool expected) =>
        Assert.Equal(expected, PrinterTool.NavSearch.Matches(query, title));

    [Fact]
    public void NavSearch_uses_keywords_and_all_tokens()
    {
        Assert.True(PrinterTool.NavSearch.Matches("serial cpu", "Cấu hình máy", "thong tin cpu ram serial"));
        Assert.False(PrinterTool.NavSearch.Matches("serial gpuxx", "Cấu hình máy", "thong tin cpu ram serial"));
    }

    [Fact]
    public async Task Collector_scan_returns_all_sections_without_throwing()
    {
        var seen = new System.Collections.Concurrent.ConcurrentBag<string>();
        var rep = await SystemInfoCollector.ScanAsync(s => seen.Add(s.Id));
        Assert.Equal(SystemInfoCollector.SectionOrder.Length, rep.Sections.Count);
        Assert.Equal(SystemInfoCollector.SectionOrder.Length, seen.Count);
        Assert.All(rep.Sections, s => Assert.NotEmpty(s.Rows));
    }
}
