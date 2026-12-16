using PrinterTool.Core.Drivers;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.PcDrivers;

namespace PrinterTool.Tests;

public class PcDriverTests
{
    public PcDriverTests() => TestSupport.Init();

    // ---------------------------------------------------------------- mã lỗi

    [Theory]
    [InlineData(28u, "Chưa có driver")]
    [InlineData(22u, "bị tắt")]
    [InlineData(10u, "không khởi động")]
    [InlineData(43u, "báo có sự cố")]
    [InlineData(52u, "chữ ký số")]
    [InlineData(45u, "không được kết nối")]
    public void ErrorCodes_have_vietnamese_text(uint code, string fragment)
    {
        Assert.Contains(fragment, PnpErrorCodes.Describe(code), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith($"Mã {code} — ", PnpErrorCodes.Format(code));
    }

    [Fact]
    public void ErrorCodes_zero_and_unknown()
    {
        Assert.Equal("OK", PnpErrorCodes.Format(0));
        Assert.Equal("Lỗi thiết bị không xác định", PnpErrorCodes.Describe(999));
        for (uint c = 1; c <= 52; c++) Assert.False(string.IsNullOrWhiteSpace(PnpErrorCodes.Describe(c)));
    }

    [Fact]
    public void ErrorCodes_driver_fixable_excludes_disabled_and_disconnected()
    {
        Assert.True(PnpErrorCodes.IsDriverFixable(28));
        Assert.True(PnpErrorCodes.IsDriverFixable(10));
        Assert.False(PnpErrorCodes.IsDriverFixable(22));
        Assert.False(PnpErrorCodes.IsDriverFixable(45));
        Assert.False(PnpErrorCodes.IsDriverFixable(0));
    }

    // ---------------------------------------------------------------- dựng danh sách từ hàng WMI giả

    private static Dictionary<string, object?> Row(string id, string? name, string? cls, object? code, string[]? hw = null, string[]? compat = null, object? present = null) => new()
    {
        ["PNPDeviceID"] = id, ["Name"] = name, ["PNPClass"] = cls, ["ConfigManagerErrorCode"] = code,
        ["HardwareID"] = hw, ["CompatibleID"] = compat, ["Manufacturer"] = "ACME", ["Present"] = present,
    };

    private static List<IReadOnlyDictionary<string, object?>> FakeRows() => new()
    {
        Row(@"PCI\VEN_8086&DEV_1234\3&0", "Ethernet Controller", "Net", 0u, new[] { @"PCI\VEN_8086&DEV_1234&SUBSYS_1" }),
        Row(@"PCI\VEN_10EC&DEV_8168\4&1", "PCI Device", null, 28u, new[] { @"PCI\VEN_10EC&DEV_8168&SUBSYS_2", @"PCI\VEN_10EC&DEV_8168" }, new[] { @"PCI\CC_0200" }),
        Row(@"USB\VID_1234&PID_5678\5", null, "USB", 43u, new[] { @"USB\VID_1234&PID_5678" }),
        Row(@"ROOT\GHOST\0", "Ghost", "System", 28u, new[] { "x" }, null, false),   // không cắm → bỏ
        Row(@"ACPI\PNP0A08\2", "PCI Express Root", "System", 22, null),               // code kiểu int, không có HWID
        Row("", "Không ID", "System", 1u),                                           // thiếu ID → bỏ
    };

    [Fact]
    public void Build_problem_only_filters_sorts_and_keeps_code28_first()
    {
        var list = PcDeviceBuilder.Build(FakeRows(), all: false);
        Assert.Equal(3, list.Count);
        Assert.Equal(28u, list[0].ErrorCode);
        Assert.Equal("PCI Device", list[0].Name);
        Assert.Equal(@"PCI\VEN_10EC&DEV_8168&SUBSYS_2", list[0].PrimaryHardwareId);
        Assert.Equal("(không rõ)", list[0].DisplayClass);
        Assert.Contains(list, d => d.ErrorCode == 43 && d.Name == @"USB\VID_1234&PID_5678\5"); // tên rỗng → dùng ID
        Assert.Contains(list, d => d.ErrorCode == 22 && d.PrimaryHardwareId == "");
        Assert.DoesNotContain(list, d => d.Name == "Ghost");
    }

    [Fact]
    public void Build_all_includes_healthy_devices_after_problem_ones()
    {
        var list = PcDeviceBuilder.Build(FakeRows(), all: true);
        Assert.Equal(4, list.Count);
        Assert.All(list.Take(3), d => Assert.True(d.HasProblem));
        Assert.False(list[3].HasProblem);
        Assert.Equal("Ethernet Controller", list[3].Name);
    }

    [Fact]
    public void Build_accepts_object_array_and_string_hardware_ids()
    {
        var row = Row(@"X\1", "Dev", "Net", 28u);
        row["HardwareID"] = new object[] { "A\\1", "A\\2" };
        row["CompatibleID"] = "C\\1";
        var d = PcDeviceBuilder.FromRow(row)!;
        Assert.Equal(new[] { "A\\1", "A\\2" }, d.HardwareIds);
        Assert.Equal(new[] { "C\\1" }, d.CompatibleIds);
    }

    [Fact]
    public void MergeDriverInfo_attaches_provider_version_date()
    {
        var devs = PcDeviceBuilder.Build(FakeRows(), all: true);
        var signed = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["DeviceID"] = @"pci\ven_8086&dev_1234\3&0", ["DriverProviderName"] = "Intel", ["DriverVersion"] = "12.1.0.5", ["DriverDate"] = "20240315000000.000000-000" },
        };
        var merged = PcDeviceBuilder.MergeDriverInfo(devs, signed);
        var eth = merged.Single(d => d.Name == "Ethernet Controller");
        Assert.Equal("Intel", eth.DriverProvider);
        Assert.Equal("12.1.0.5", eth.DriverVersion);
        Assert.Equal(new DateTime(2024, 3, 15), eth.DriverDate);
        Assert.Null(merged.First(d => d.ErrorCode == 28).DriverProvider);
    }

    [Fact]
    public void ParseWmiDate_handles_garbage()
    {
        Assert.Null(PcDeviceBuilder.ParseWmiDate("abc"));
        Assert.Null(PcDeviceBuilder.ParseWmiDate(null));
        Assert.Null(PcDeviceBuilder.ParseWmiDate("16010101000000.000000+000"));
    }

    [Fact]
    public void DefaultTargets_only_driver_fixable_with_ids()
    {
        var list = PcDeviceBuilder.Build(FakeRows(), all: false);
        var targets = PcDriverService.DefaultTargets(list);
        Assert.Equal(2, targets.Count);                         // 28 và 43; 22 (tắt, không HWID) bị loại
        Assert.DoesNotContain(targets, t => t.ErrorCode == 22);
    }

    // ---------------------------------------------------------------- chọn driver tốt nhất

    private static PcDriverCandidate C(int rank, string? date, string? ver, PcDriverSource src = PcDriverSource.LocalFolder, string title = "t") =>
        new(src, title, ver, date is null ? null : DateTime.Parse(date, System.Globalization.CultureInfo.InvariantCulture), rank, InfPath: $@"C:\{title}.inf");

    [Fact]
    public void Best_prefers_hwid_rank_then_date_then_version()
    {
        var a = C(1, "2024-01-01", "9.0", title: "a");
        var b = C(0, "2020-01-01", "1.0", title: "b");   // khớp cụ thể hơn dù cũ
        var c = C(0, "2022-06-01", "1.0", title: "c");   // mới hơn b
        var d = C(0, "2022-06-01", "1.5", title: "d");   // cùng ngày, version cao hơn
        Assert.Equal("d", PcDriverChooser.Best(new[] { a, b, c, d })!.Title);
        Assert.Equal("c", PcDriverChooser.Best(new[] { a, b, c })!.Title);
        Assert.Equal("b", PcDriverChooser.Best(new[] { a, b })!.Title);
        Assert.Null(PcDriverChooser.Best(Array.Empty<PcDriverCandidate>()));
    }

    [Fact]
    public void Best_version_compares_numerically_not_textually()
    {
        var lo = C(0, "2024-01-01", "9.0.0.1", title: "lo");
        var hi = C(0, "2024-01-01", "10.0.0.1", title: "hi");
        Assert.Equal("hi", PcDriverChooser.Best(new[] { lo, hi })!.Title);
    }

    [Fact]
    public void Best_tie_goes_to_local_source()
    {
        var wu = C(0, "2024-01-01", "1.0", PcDriverSource.WindowsUpdate, "wu");
        var loc = C(0, "2024-01-01", "1.0", PcDriverSource.LocalFolder, "loc");
        Assert.Equal("loc", PcDriverChooser.Best(new[] { wu, loc })!.Title);
    }

    [Fact]
    public void RankOf_hardware_before_compatible()
    {
        var d = PcDeviceBuilder.FromRow(Row(@"PCI\X", "n", "c", 28u, new[] { "A", "B" }, new[] { "C" }))!;
        Assert.Equal(0, PcDriverChooser.RankOf(new[] { "a" }, d, true));
        Assert.Equal(1, PcDriverChooser.RankOf(new[] { "x", "B" }, d, true));
        Assert.Equal(100, PcDriverChooser.RankOf(new[] { "C" }, d, true));
        Assert.Null(PcDriverChooser.RankOf(new[] { "C" }, d, false));
        Assert.Null(PcDriverChooser.RankOf(new[] { "Z" }, d, true));
    }

    [Fact]
    public void ParseInfDriverVer_variants()
    {
        var (d1, v1) = PcDriverChooser.ParseInfDriverVer("[Version]\r\nSignature=\"$Windows NT$\"\r\nDriverVer=03/15/2024,12.1.0.5\r\n");
        Assert.Equal(new DateTime(2024, 3, 15), d1); Assert.Equal("12.1.0.5", v1);
        var (d2, v2) = PcDriverChooser.ParseInfDriverVer("DriverVer.ntamd64 = 1/2/2019 , 1.2.3.4");
        Assert.Equal(new DateTime(2019, 1, 2), d2); Assert.Equal("1.2.3.4", v2);
        var (d3, v3) = PcDriverChooser.ParseInfDriverVer("DriverVer=06/21/2006");
        Assert.Equal(new DateTime(2006, 6, 21), d3); Assert.Null(v3);
        Assert.Equal((null, null), PcDriverChooser.ParseInfDriverVer("[Version]\nSignature=x"));
    }

    private static CatalogUpdate Cat(string id, string title, string cls, string? date, string products = "Windows 10 and later drivers") =>
        new(id, title, products, cls, date is null ? null : DateTime.Parse(date, System.Globalization.CultureInfo.InvariantCulture), "1.0", "1 MB");

    [Fact]
    public void RankCatalog_filters_class_arch_and_sorts_newest()
    {
        var rows = new[]
        {
            Cat("1", "Realtek - Net - 10.1.0.0", "Drivers (Networking)", "2023-01-01"),
            Cat("2", "Realtek - Net - 10.2.0.0", "Drivers (Networking)", "2024-05-01"),
            Cat("3", "Security Update KB1", "Security Updates", "2025-01-01"),
            Cat("4", "Realtek x86 - Net - 9.0", "Drivers (Networking)", "2025-01-01", "Windows 10 x86"),
            Cat("5", "Realtek - Net - 8.0", "Drivers (Networking)", "2025-02-01", "Windows 7"),
        };
        var r = PcDriverChooser.RankCatalog(rows, "amd64", 19045);
        Assert.Equal(new[] { "2", "1", "5" }, r.Select(x => x.UpdateId).ToArray());
        Assert.DoesNotContain(r, x => x.UpdateId is "3" or "4");
    }

    [Fact]
    public void RankCatalog_windows11_only_title_rejected_on_win10()
    {
        var rows = new[] { Cat("1", "Dev", "Drivers (Other)", "2024-01-01", "Windows 11") };
        Assert.Empty(PcDriverChooser.RankCatalog(rows, "amd64", 19045));
        Assert.Single(PcDriverChooser.RankCatalog(rows, "amd64", 22631));
    }

    // ---------------------------------------------------------------- pnputil output (Anh + Việt)

    private const string EnAdd = """
        Microsoft PnP Utility

        Adding driver package:  netrtl.inf
        Driver package added successfully.
        Published Name:         oem12.inf

        Adding driver package:  bad.inf
        Failed to add driver package: The hash for the file is not present in the specified catalog file.

        Total attempted:              2
        Number successfully imported: 1
        """;

    private const string EnAddNew = """
        Microsoft PnP Utility

        Adding driver package:  a.inf
        Driver package added successfully.
        Published Name:         oem3.inf

        Adding driver package:  b.inf
        Driver package added successfully.
        Published Name:         oem4.inf

        Total driver packages:  2
        Added driver packages:  2
        """;

    private const string ViAdd = """
        Tiện ích PnP của Microsoft

        Đang thêm gói trình điều khiển:  netrtl.inf
        Đã thêm gói trình điều khiển thành công.
        Tên đã xuất bản:         oem12.inf

        Đang thêm gói trình điều khiển:  hong.inf
        Không thể thêm gói trình điều khiển: Mã băm của tệp không có trong tệp danh mục.

        Tổng số đã thử:                      2
        Số lượng đã nhập thành công:         1
        """;

    private const string ViNoSummary = """
        Đang thêm gói trình điều khiển:  a.inf
        Đã thêm gói trình điều khiển thành công.
        Tên đã xuất bản:         oem7.inf

        Đang thêm gói trình điều khiển:  b.inf
        Thất bại khi thêm gói trình điều khiển: Truy cập bị từ chối.
        """;

    [Fact]
    public void Pnputil_english_summary_block()
    {
        var s = PnputilOutput.Parse(EnAdd);
        Assert.Equal((2, 1, 1, true), (s.Attempted, s.Succeeded, s.Failed, s.FromSummaryBlock));
        var n = PnputilOutput.Parse(EnAddNew);
        Assert.Equal((2, 2, 0), (n.Attempted, n.Succeeded, n.Failed));
        Assert.Equal(2, n.PublishedCount);
    }

    [Fact]
    public void Pnputil_vietnamese_summary_block()
    {
        var s = PnputilOutput.Parse(ViAdd);
        Assert.Equal((2, 1, 1, true), (s.Attempted, s.Succeeded, s.Failed, s.FromSummaryBlock));
    }

    [Fact]
    public void Pnputil_without_summary_counts_published_and_failure_words()
    {
        var s = PnputilOutput.Parse(ViNoSummary);
        Assert.False(s.FromSummaryBlock);
        Assert.Equal((1, 1), (s.Succeeded, s.Failed));
        var e = PnputilOutput.Parse("Failed to add driver package: Access is denied.");
        Assert.Equal((0, 1), (e.Succeeded, e.Failed));
        var empty = PnputilOutput.Parse(null);
        Assert.Equal((0, 0), (empty.Succeeded, empty.Failed));
    }

    [Theory]
    [InlineData(0, true)] [InlineData(3010, true)] [InlineData(259, true)] [InlineData(1, false)] [InlineData(5, false)]
    public void Pnputil_exit_codes(int exit, bool ok) => Assert.Equal(ok, PnputilOutput.IsSuccessExit(exit));

    // ---------------------------------------------------------------- tên thư mục sao lưu

    [Fact]
    public void Backup_default_folder_naming()
    {
        var date = new DateTime(2026, 12, 17);
        Assert.Equal("DriverBackup_PC-01_20261217", BackupNaming.FolderName("PC-01", date));
        Assert.Equal("DriverBackup_A_B_20261217", BackupNaming.FolderName("A/B", date));
        Assert.Equal("DriverBackup_PC_20261217", BackupNaming.FolderName("  ", date));
        Assert.Equal(@"D:\DriverBackup_PC-01_20261217", BackupNaming.DefaultFolder("PC-01", date, true, @"C:\Users\x\Desktop"));
        Assert.Equal(@"C:\Users\x\Desktop\DriverBackup_PC-01_20261217", BackupNaming.DefaultFolder("PC-01", date, false, @"C:\Users\x\Desktop"));
    }

    // ---------------------------------------------------------------- sao lưu / khôi phục với runner giả

    private static string TempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "pcdrv_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    private static void FakePackage(string root, string name)
    {
        Directory.CreateDirectory(Path.Combine(root, name));
        File.WriteAllText(Path.Combine(root, name, name + ".inf"), "[Version]");
        File.WriteAllBytes(Path.Combine(root, name, name + ".sys"), new byte[2048]);
    }

    [Fact]
    public async Task Export_uses_pnputil_and_counts_folder()
    {
        string dir = TempDir();
        try
        {
            var calls = new List<string>();
            var svc = new PcDriverBackupService((f, a, t, ct) =>
            {
                calls.Add(f + " " + a);
                FakePackage(dir, "oem1.inf_amd64_x"); FakePackage(dir, "oem2.inf_amd64_y");
                return Task.FromResult(new ProcessResult(0, "Exported", "", false));
            }) { ProgressInterval = TimeSpan.FromMilliseconds(10) };
            var r = await svc.ExportAsync(dir);
            Assert.True(r.Success);
            Assert.Equal(2, r.InfCount);
            Assert.Equal(2, r.DriverFolders);
            Assert.True(r.Bytes >= 4096);
            Assert.Single(calls);
            Assert.StartsWith("pnputil.exe /export-driver * \"", calls[0]);
            Assert.Contains("pnputil /export-driver", r.Method);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Export_falls_back_to_dism_when_pnputil_fails()
    {
        string dir = TempDir();
        try
        {
            var calls = new List<string>();
            var svc = new PcDriverBackupService((f, a, t, ct) =>
            {
                calls.Add(f);
                if (f.StartsWith("pnputil")) return Task.FromResult(new ProcessResult(1, "Unrecognized command", "", false));
                FakePackage(dir, "oem9.inf_x");
                return Task.FromResult(new ProcessResult(0, "The operation completed successfully.", "", false));
            }) { ProgressInterval = TimeSpan.FromMilliseconds(10) };
            var r = await svc.ExportAsync(dir);
            Assert.True(r.Success);
            Assert.Equal(new[] { "pnputil.exe", "dism.exe" }, calls);
            Assert.Contains("dism", r.Method);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Export_fails_when_nothing_exported()
    {
        string dir = TempDir();
        try
        {
            var svc = new PcDriverBackupService((f, a, t, ct) => Task.FromResult(new ProcessResult(5, "", "Access denied", false)))
            { ProgressInterval = TimeSpan.FromMilliseconds(10) };
            var r = await svc.ExportAsync(dir);
            Assert.False(r.Success);
            Assert.Equal(0, r.InfCount);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Restore_runs_add_driver_subdirs_and_parses_counts()
    {
        string dir = TempDir();
        try
        {
            FakePackage(dir, "a"); FakePackage(dir, "b");
            string? args = null;
            var svc = new PcDriverBackupService((f, a, t, ct) => { args = f + " " + a; return Task.FromResult(new ProcessResult(1, ViAdd, "", false)); });
            var r = await svc.RestoreAsync(dir);
            Assert.StartsWith("pnputil.exe /add-driver \"", args);
            Assert.EndsWith("*.inf\" /subdirs /install", args);
            Assert.Equal((1, 1), (r.Added, r.Failed));
            Assert.False(r.Success);   // có gói lỗi → báo một phần, không "OK"
            Assert.Equal(2, r.InfCount);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Restore_success_with_reboot_exit_code()
    {
        string dir = TempDir();
        try
        {
            FakePackage(dir, "a");
            var svc = new PcDriverBackupService((f, a, t, ct) => Task.FromResult(new ProcessResult(3010, EnAddNew, "", false)));
            var r = await svc.RestoreAsync(dir);
            Assert.True(r.Success);
            Assert.True(r.RebootRequired);
            Assert.Equal(2, r.Added);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Restore_refuses_folder_without_inf()
    {
        string dir = TempDir();
        try
        {
            bool called = false;
            var svc = new PcDriverBackupService((f, a, t, ct) => { called = true; return Task.FromResult(new ProcessResult(0, "", "", false)); });
            var r = await svc.RestoreAsync(dir);
            Assert.False(r.Success);
            Assert.False(called);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- tìm & cài với ops giả

    private sealed class FakeOps : IPcDriverOps
    {
        public Dictionary<string, PcDriverCandidate[]> Local = new(), Store = new(), Wu = new(), Cat = new();
        public List<string> Calls = new(), Installed = new();
        public HashSet<string> FailInf = new();
        public List<PcDevice> StillBad = new();
        public string[] CatalogInfs = Array.Empty<string>();

        private static IReadOnlyList<PcDriverCandidate> Get(Dictionary<string, PcDriverCandidate[]> m, PcDevice d) =>
            m.TryGetValue(d.PnpDeviceId, out var v) ? v : Array.Empty<PcDriverCandidate>();
        public Task<IReadOnlyList<PcDriverCandidate>> FindLocalAsync(PcDevice d, CancellationToken ct) { Calls.Add("local"); return Task.FromResult(Get(Local, d)); }
        public Task<IReadOnlyList<PcDriverCandidate>> FindStoreAsync(PcDevice d, CancellationToken ct) { Calls.Add("store"); return Task.FromResult(Get(Store, d)); }
        public Task<IReadOnlyList<PcDriverCandidate>> FindWindowsUpdateAsync(PcDevice d, CancellationToken ct) { Calls.Add("wu"); return Task.FromResult(Get(Wu, d)); }
        public Task<IReadOnlyList<PcDriverCandidate>> FindCatalogAsync(PcDevice d, CancellationToken ct) { Calls.Add("catalog"); return Task.FromResult(Get(Cat, d)); }
        public Task<InstallResult> InstallInfAsync(string inf, CancellationToken ct)
        {
            Installed.Add(inf);
            bool ok = !FailInf.Contains(inf);
            return Task.FromResult(new InstallResult(ok, false, false, ok ? 0 : 1, null, ok ? "OK " + inf : "lỗi " + inf));
        }
        public Task<WuInstallResult> InstallWindowsUpdateAsync(WuDriverInfo wu, CancellationToken ct)
        {
            Installed.Add("wu:" + wu.Title);
            return Task.FromResult(new WuInstallResult(true, true, "wu ok"));
        }
        public Task<IReadOnlyList<string>> ResolveCatalogInfsAsync(CatalogUpdate u, PcDevice d, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(CatalogInfs);
        public Task<IReadOnlyList<PcDevice>> RescanProblemsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PcDevice>>(StillBad);
    }

    private static PcDevice Dev(string id, uint code = 28) =>
        PcDeviceBuilder.FromRow(Row(id, id, "Net", code, new[] { id + "_HW" }))!;

    [Fact]
    public async Task Plan_stops_at_first_source_with_results_in_order()
    {
        var d1 = Dev("D1"); var d2 = Dev("D2"); var d3 = Dev("D3"); var d4 = Dev("D4");
        var ops = new FakeOps();
        ops.Local[d1.PnpDeviceId] = new[] { C(0, "2024-01-01", "1.0", PcDriverSource.LocalFolder, "loc1") };
        ops.Wu[d2.PnpDeviceId] = new[] { C(0, "2024-01-01", "2.0", PcDriverSource.WindowsUpdate, "wu2") };
        ops.Cat[d3.PnpDeviceId] = new[] { C(1, "2023-01-01", "3.0", PcDriverSource.UpdateCatalog, "cat3a"), C(0, "2020-01-01", "3.0", PcDriverSource.UpdateCatalog, "cat3b") };
        var plan = await new PcDriverService(ops).PlanAsync(new[] { d1, d2, d3, d4 });
        Assert.Equal(new[] { "loc1", "wu2", "cat3b", null }, plan.Select(p => p.Candidate?.Title).ToArray());
        Assert.Equal(PcDriverSource.LocalFolder, plan[0].Candidate!.Source);
        // D1: chỉ gọi local rồi dừng
        Assert.Equal("local", ops.Calls[0]);
        Assert.Equal("local", ops.Calls[1]);   // D2 bắt đầu bằng local
        Assert.Contains("store", ops.Calls);
        Assert.Equal(4, ops.Calls.Count(c => c == "local"));
    }

    [Fact]
    public async Task Plan_skips_device_without_hardware_ids_and_survives_source_errors()
    {
        var noId = PcDeviceBuilder.FromRow(Row("N1", "n", "c", 28u))!;
        var d = Dev("D1");
        var ops = new ThrowingOps();
        ops.Cat[d.PnpDeviceId] = new[] { C(0, "2024-01-01", "1.0", PcDriverSource.UpdateCatalog, "cat") };
        var plan = await new PcDriverService(ops).PlanAsync(new[] { noId, d });
        Assert.Null(plan[0].Candidate);
        Assert.Equal("cat", plan[1].Candidate!.Title);   // local ném lỗi → vẫn đi tiếp tới catalog
    }

    private sealed class ThrowingOps : IPcDriverOps
    {
        public Dictionary<string, PcDriverCandidate[]> Cat = new();
        public Task<IReadOnlyList<PcDriverCandidate>> FindLocalAsync(PcDevice d, CancellationToken ct) => throw new IOException("boom");
        public Task<IReadOnlyList<PcDriverCandidate>> FindStoreAsync(PcDevice d, CancellationToken ct) => Task.FromResult<IReadOnlyList<PcDriverCandidate>>(Array.Empty<PcDriverCandidate>());
        public Task<IReadOnlyList<PcDriverCandidate>> FindWindowsUpdateAsync(PcDevice d, CancellationToken ct) => Task.FromResult<IReadOnlyList<PcDriverCandidate>>(Array.Empty<PcDriverCandidate>());
        public Task<IReadOnlyList<PcDriverCandidate>> FindCatalogAsync(PcDevice d, CancellationToken ct) => Task.FromResult<IReadOnlyList<PcDriverCandidate>>(Cat.TryGetValue(d.PnpDeviceId, out var v) ? v : Array.Empty<PcDriverCandidate>());
        public Task<InstallResult> InstallInfAsync(string infPath, CancellationToken ct) => throw new NotSupportedException();
        public Task<WuInstallResult> InstallWindowsUpdateAsync(WuDriverInfo wu, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ResolveCatalogInfsAsync(CatalogUpdate update, PcDevice d, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<PcDevice>> RescanProblemsAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Plan_honours_cancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => new PcDriverService(new FakeOps()).PlanAsync(new[] { Dev("D1") }, null, cts.Token));
    }

    [Fact]
    public async Task Install_installs_shared_package_once_and_reports_each_device_after_rescan()
    {
        var d1 = Dev("D1"); var d2 = Dev("D2"); var d3 = Dev("D3");
        var shared = C(0, "2024-01-01", "1.0", PcDriverSource.LocalFolder, "shared");
        var bad = C(0, "2024-01-01", "1.0", PcDriverSource.DriverStore, "bad");
        var ops = new FakeOps { StillBad = { d2 } };
        ops.FailInf.Add(bad.InfPath!);
        var items = new[]
        {
            new PcDriverPlanItem(d1, shared, ""), new PcDriverPlanItem(d2, shared, ""), new PcDriverPlanItem(d3, bad, ""),
            new PcDriverPlanItem(Dev("D4"), null, "Không tìm thấy"),
        };
        var res = await new PcDriverService(ops).InstallAsync(items);
        Assert.Equal(2, ops.Installed.Count);                         // shared 1 lần + bad 1 lần
        Assert.True(res[0].Fixed);                                    // hết lỗi sau quét lại
        Assert.True(res[1].InstallOk); Assert.False(res[1].Fixed);    // đã cài nhưng vẫn lỗi
        Assert.Contains("vẫn báo lỗi", res[1].Message);
        Assert.False(res[2].InstallOk);                               // pnputil lỗi
        Assert.Null(res[3].Candidate); Assert.Equal("Không tìm thấy", res[3].Message);
    }

    [Fact]
    public async Task Install_catalog_tries_next_inf_and_windows_update_flags_reboot()
    {
        var d1 = Dev("D1"); var d2 = Dev("D2");
        var cat = new PcDriverCandidate(PcDriverSource.UpdateCatalog, "c", "1", null, 0, Catalog: new CatalogUpdate("id-1", "t", "p", "Drivers", null, "1", "1 MB"));
        var wu = new PcDriverCandidate(PcDriverSource.WindowsUpdate, "w", null, null, 0, Wu: new WuDriverInfo("w", "HW", "Net", "m", "mf", ""));
        var ops = new FakeOps { CatalogInfs = new[] { @"C:\x\first.inf", @"C:\x\second.inf" } };
        ops.FailInf.Add(@"C:\x\first.inf");
        var res = await new PcDriverService(ops).InstallAsync(new[] { new PcDriverPlanItem(d1, cat, ""), new PcDriverPlanItem(d2, wu, "") });
        Assert.Equal(new[] { @"C:\x\first.inf", @"C:\x\second.inf", "wu:w" }, ops.Installed.ToArray());
        Assert.True(res[0].Fixed);
        Assert.True(res[1].Fixed); Assert.True(res[1].RebootRequired);
        Assert.Contains("khởi động lại", res[1].Message);
    }

    [Fact]
    public async Task Install_catalog_without_matching_inf_fails_cleanly()
    {
        var cat = new PcDriverCandidate(PcDriverSource.UpdateCatalog, "c", "1", null, 0, Catalog: new CatalogUpdate("id-2", "t", "p", "Drivers", null, "1", "1 MB"));
        var res = await new PcDriverService(new FakeOps()).InstallAsync(new[] { new PcDriverPlanItem(Dev("D1"), cat, "") });
        Assert.False(res[0].InstallOk);
        Assert.Contains("không chứa INF", res[0].Message);
    }
}
