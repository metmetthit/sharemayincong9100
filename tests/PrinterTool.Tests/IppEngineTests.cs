using PrinterTool.Core.Ipp;
using PrinterTool.Core.WebPrint;
using static PrinterTool.Tests.IppTestKit;

namespace PrinterTool.Tests;

public class IppEngineTests
{
    // ------------------------------------------------------------------ Get-Printer-Attributes

    private static async Task<IppMessage> GetAttrsAsync(EngineFixture f, params string[] requested)
    {
        var req = Request(IppOperation.GetPrinterAttributes, Uri(f.P), g =>
        {
            if (requested.Length > 0) g.Add(IppAttr.Keyword("requested-attributes", requested));
        });
        return await CallAsync(f.Engine, req, null, Info(f.P.Path));
    }

    [Fact]
    public async Task GetPrinterAttributes_All_AnswersFast_NoDriverCallsPerRequest()
    {
        // Hồ sơ máy in đã nằm trong bộ nhớ (làm mới nền định kỳ) → mỗi yêu cầu chỉ dựng ~130 thuộc tính + mã hoá; không chạm driver.
        await using var f = new EngineFixture();
        await GetAttrsAsync(f); // làm nóng JIT
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int n = 200;
        for (int i = 0; i < n; i++) await GetAttrsAsync(f);
        double avgMs = sw.Elapsed.TotalMilliseconds / n;
        Console.WriteLine($"Get-Printer-Attributes(all) trung bình {avgMs:0.000} ms (n={n}; gồm cả mã hoá+giải mã hai chiều)");
        Assert.True(avgMs < 20, $"Get-Printer-Attributes quá chậm: {avgMs:0.0} ms");
    }

    [Fact]
    public async Task GetPrinterAttributes_All_HasRequiredAirPrintAndEverywhereAttributes()
    {
        await using var f = new EngineFixture();
        var r = await GetAttrsAsync(f);
        Assert.Equal(IppStatus.SuccessfulOk, r.Status);
        Assert.Equal(1, r.RequestId);
        var op = r.Group(IppTag.OperationAttributes)!;
        Assert.Equal("attributes-charset", op.Attributes[0].Name);
        Assert.Equal("attributes-natural-language", op.Attributes[1].Name);
        var pr = r.Group(IppTag.PrinterAttributes)!;
        string[] required =
        {
            "printer-uri-supported", "uri-security-supported", "uri-authentication-supported", "printer-name", "printer-info", "printer-make-and-model",
            "printer-location", "printer-uuid", "printer-state", "printer-state-reasons", "printer-is-accepting-jobs", "queued-job-count", "printer-up-time",
            "printer-current-time", "ipp-versions-supported", "ipp-features-supported", "operations-supported", "charset-configured", "charset-supported",
            "natural-language-configured", "generated-natural-language-supported", "document-format-default", "document-format-supported", "urf-supported",
            "pwg-raster-document-resolution-supported", "pwg-raster-document-sheet-back", "pwg-raster-document-type-supported", "media-default", "media-supported",
            "media-ready", "media-col-default", "media-col-ready", "media-col-database", "media-size-supported", "copies-default", "copies-supported",
            "orientation-requested-default", "orientation-requested-supported", "print-color-mode-default", "print-color-mode-supported", "print-quality-default",
            "print-quality-supported", "sides-default", "sides-supported", "printer-resolution-default", "printer-resolution-supported", "color-supported",
            "compression-supported", "pdf-versions-supported", "job-ids-supported", "multiple-document-jobs-supported", "printer-kind", "printer-device-id",
            "print-scaling-supported", "finishings-supported", "identify-actions-supported", "which-jobs-supported",
        };
        foreach (string n in required) Assert.True(pr.Find(n) is not null, "thiếu thuộc tính " + n);
        Assert.Equal("ipp://192.168.1.5:631/ipp/print/hp-laserjet-m15w", pr.Find("printer-uri-supported")!.First!.AsString);
        Assert.Contains("ipp-everywhere", pr.Find("ipp-features-supported")!.Strings);
        Assert.Equal(new[] { "none" }, pr.Find("compression-supported")!.Strings.ToArray());
        Assert.Contains("image/urf", pr.Find("document-format-supported")!.Strings);
        Assert.Contains("image/pwg-raster", pr.Find("document-format-supported")!.Strings);
        Assert.Contains("application/pdf", pr.Find("document-format-supported")!.Strings);
        Assert.Contains("image/jpeg", pr.Find("document-format-supported")!.Strings);
        Assert.Equal("HP LaserJet M15w (PrinterTool)", pr.Find("printer-name")!.First!.AsString);
        Assert.Contains(0x39, pr.Find("operations-supported")!.Values.Select(v => v.AsInt));
        Assert.Contains(0x0B, pr.Find("operations-supported")!.Values.Select(v => v.AsInt));
        // máy in màu + không duplex
        Assert.True(pr.Find("color-supported")!.First!.AsBool);
        Assert.Equal(new[] { "one-sided" }, pr.Find("sides-supported")!.Strings.ToArray());
        Assert.DoesNotContain("DM1", pr.Find("urf-supported")!.Strings);
        Assert.Equal(new[] { "monochrome", "auto", "color" }, pr.Find("print-color-mode-supported")!.Strings.ToArray());
        Assert.Equal("iso_a4_210x297mm", pr.Find("media-default")!.First!.AsString);
        Assert.Contains("na_letter_8.5x11in", pr.Find("media-supported")!.Strings);
        Assert.Equal("urn:uuid:" + f.P.Uuid.ToString("D"), pr.Find("printer-uuid")!.First!.AsString);
    }

    [Fact]
    public async Task GetPrinterAttributes_UrfSupported_IsAppleStringAndDuplexAddsDm1()
    {
        await using var f = new EngineFixture(OneProfile(color: false, duplex: true));
        var pr = (await GetAttrsAsync(f, "urf-supported", "sides-supported", "print-color-mode-supported")).Group(IppTag.PrinterAttributes)!;
        Assert.Equal(new[] { "V1.4", "W8", "SRGB24", "CP1", "RS300", "IS1", "MT1-2", "OB10", "PQ4-5", "DM1" }, pr.Find("urf-supported")!.Strings.ToArray());
        Assert.Equal(3, pr.Find("sides-supported")!.Values.Count);
        Assert.Equal(new[] { "monochrome", "auto" }, pr.Find("print-color-mode-supported")!.Strings.ToArray());
    }

    [Fact]
    public async Task GetPrinterAttributes_RequestedNames_FilterExactly()
    {
        await using var f = new EngineFixture();
        var pr = (await GetAttrsAsync(f, "printer-name", "printer-state")).Group(IppTag.PrinterAttributes)!;
        Assert.Equal(new[] { "printer-name", "printer-state" }, pr.Attributes.Select(a => a.Name).OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task GetPrinterAttributes_MediaColDatabase_ByName_ReturnsCollectionsWithSizes()
    {
        await using var f = new EngineFixture();
        var pr = (await GetAttrsAsync(f, "media-col-database")).Group(IppTag.PrinterAttributes)!;
        var db = Assert.Single(pr.Attributes);
        Assert.Equal("media-col-database", db.Name);
        Assert.Equal(f.P.Media.Count, db.Values.Count);
        var first = db.Values[0].AsCollection!;
        Assert.Equal(21000, first.Find("media-size")!.First!.AsCollection!.Find("x-dimension")!.First!.AsInt);
        Assert.Equal(29700, first.Find("media-size")!.First!.AsCollection!.Find("y-dimension")!.First!.AsInt);
        Assert.Equal(420, first.Find("media-left-margin")!.First!.AsInt);
        Assert.Equal("stationery", first.Find("media-type")!.First!.AsString);
    }

    [Fact]
    public async Task GetPrinterAttributes_Groups_JobTemplate_And_PrinterDescription_Partition()
    {
        await using var f = new EngineFixture();
        var tpl = (await GetAttrsAsync(f, "job-template")).Group(IppTag.PrinterAttributes)!;
        var desc = (await GetAttrsAsync(f, "printer-description")).Group(IppTag.PrinterAttributes)!;
        var all = (await GetAttrsAsync(f, "all")).Group(IppTag.PrinterAttributes)!;
        Assert.NotNull(tpl.Find("copies-supported"));
        Assert.NotNull(tpl.Find("sides-default"));
        Assert.NotNull(tpl.Find("media-default"));
        Assert.Null(tpl.Find("printer-name"));
        Assert.NotNull(desc.Find("printer-name"));
        Assert.NotNull(desc.Find("document-format-supported"));
        Assert.Null(desc.Find("copies-supported"));
        Assert.Equal(all.Attributes.Count, tpl.Attributes.Count + desc.Attributes.Count); // hai nhóm phủ kín "all", không chồng lấn
        // tên + nhóm kết hợp
        var mix = (await GetAttrsAsync(f, "job-template", "printer-name")).Group(IppTag.PrinterAttributes)!;
        Assert.NotNull(mix.Find("printer-name"));
        Assert.NotNull(mix.Find("sides-supported"));
        Assert.Null(mix.Find("printer-state"));
    }

    [Fact]
    public async Task GetPrinterAttributes_UnknownRequestedName_IsIgnored_StillOk()
    {
        await using var f = new EngineFixture();
        var r = await GetAttrsAsync(f, "no-such-attr", "printer-name");
        Assert.Equal(IppStatus.SuccessfulOk, r.Status);
        Assert.Single(r.Group(IppTag.PrinterAttributes)!.Attributes);
    }

    [Fact]
    public async Task GetPrinterAttributes_UriUsesHostHeader_NotLinkLocal()
    {
        await using var f = new EngineFixture();
        var req = Request(IppOperation.GetPrinterAttributes, Uri(f.P), g => g.Add(IppAttr.Keyword("requested-attributes", "printer-uri-supported")));
        var good = await CallAsync(f.Engine, req, null, new IppRequestInfo("1.2.3.4", "ketoan-pc.local:631", System.Net.IPAddress.Parse("192.168.1.5"), f.P.Path));
        Assert.Equal($"ipp://ketoan-pc.local:631{f.P.Path}", good.Find(IppTag.PrinterAttributes, "printer-uri-supported")!.First!.AsString);
        var ll = await CallAsync(f.Engine, req, null, new IppRequestInfo("1.2.3.4", "169.254.7.7:631", System.Net.IPAddress.Parse("192.168.1.5"), f.P.Path));
        Assert.Equal($"ipp://192.168.1.5:631{f.P.Path}", ll.Find(IppTag.PrinterAttributes, "printer-uri-supported")!.First!.AsString);
        var evil = await CallAsync(f.Engine, req, null, new IppRequestInfo("1.2.3.4", "evil/<script>", System.Net.IPAddress.Parse("192.168.1.5"), f.P.Path));
        Assert.StartsWith("ipp://192.168.1.5:631/", evil.Find(IppTag.PrinterAttributes, "printer-uri-supported")!.First!.AsString);
    }

    // ------------------------------------------------------------------ kiểm tra yêu cầu / mã trạng thái

    [Fact]
    public async Task Validation_StatusCodes()
    {
        await using var f = new EngineFixture();
        string uri = Uri(f.P);

        // version
        var v3 = await CallAsync(f.Engine, Request(IppOperation.GetPrinterAttributes, uri, major: 3));
        Assert.Equal(IppStatus.ServerErrorVersionNotSupported, v3.Status);
        // request-id 0
        var r0 = await CallAsync(f.Engine, Request(IppOperation.GetPrinterAttributes, uri, requestId: 0), info: Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorBadRequest, r0.Status);
        // IPP 1.1 được trả đúng 1.1
        var v11 = await CallAsync(f.Engine, Request(IppOperation.GetPrinterAttributes, uri, major: 1, minor: 1), info: Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, v11.Status);
        Assert.Equal((1, 1), (v11.Major, v11.Minor));
        // thao tác không hỗ trợ
        var badOp = new IppMessage { Code = 0x0001, RequestId = 1 };
        var g = badOp.AddGroup(IppTag.OperationAttributes);
        g.Add(IppAttr.Charset("attributes-charset", "utf-8")); g.Add(IppAttr.Language("attributes-natural-language", "en"));
        var rop = await f.Engine.HandleAsync(badOp, null, Info(), CancellationToken.None);
        Assert.Equal(IppStatus.ServerErrorOperationNotSupported, rop.Status);
        // charset sai
        var cs = Request(IppOperation.GetPrinterAttributes, uri);
        cs.Groups[0].Attributes[0] = IppAttr.Charset("attributes-charset", "iso-8859-1");
        Assert.Equal(IppStatus.ClientErrorCharsetNotSupported, (await CallAsync(f.Engine, cs, info: Info(f.P.Path))).Status);
        // thiếu attributes-natural-language ở vị trí thứ 2
        var nl = Request(IppOperation.GetPrinterAttributes, uri);
        nl.Groups[0].Attributes.RemoveAt(1);
        Assert.Equal(IppStatus.ClientErrorBadRequest, (await f.Engine.HandleAsync(nl, null, Info(f.P.Path), CancellationToken.None)).Status);
        // sai thứ tự (charset không đứng đầu)
        var order = Request(IppOperation.GetPrinterAttributes, uri);
        (order.Groups[0].Attributes[0], order.Groups[0].Attributes[1]) = (order.Groups[0].Attributes[1], order.Groups[0].Attributes[0]);
        Assert.Equal(IppStatus.ClientErrorBadRequest, (await f.Engine.HandleAsync(order, null, Info(f.P.Path), CancellationToken.None)).Status);
        // nhóm đầu không phải operation-attributes
        var grp = new IppMessage { Code = 0x000B, RequestId = 1 };
        grp.AddGroup(IppTag.JobAttributes);
        Assert.Equal(IppStatus.ClientErrorBadRequest, (await f.Engine.HandleAsync(grp, null, Info(), CancellationToken.None)).Status);
        // thiếu printer-uri
        Assert.Equal(IppStatus.ClientErrorBadRequest, (await CallAsync(f.Engine, Request(IppOperation.GetPrinterAttributes, null), info: Info(f.P.Path))).Status);
        // sai scheme
        Assert.Equal(IppStatus.ClientErrorUriSchemeNotSupported, (await CallAsync(f.Engine, Request(IppOperation.GetPrinterAttributes, "ftp://h/ipp/print/hp"), info: Info(f.P.Path))).Status);
        // máy in không tồn tại
        Assert.Equal(IppStatus.ClientErrorNotFound, (await CallAsync(f.Engine, Request(IppOperation.GetPrinterAttributes, "ipp://h/ipp/print/khong-co"), info: Info("/ipp/print/khong-co"))).Status);
        // printer-uri sai kiểu (keyword thay vì uri)
        var wrongTag = Request(IppOperation.GetPrinterAttributes, null, o => o.Add(IppAttr.Keyword("printer-uri", "x")));
        Assert.Equal(IppStatus.ClientErrorBadRequest, (await CallAsync(f.Engine, wrongTag)).Status);
    }

    [Fact]
    public async Task Routing_ByPath_TwoPrinters_AndRootFallbackOnlyWithSinglePrinter()
    {
        await using var two = new EngineFixture(Profiles(("HP LaserJet", Caps()), ("Brother DCP-7055", Caps(false))));
        var p1 = two.Profiles[0]; var p2 = two.Profiles[1];
        Assert.NotEqual(p1.Slug, p2.Slug);
        var r1 = await CallAsync(two.Engine, Request(IppOperation.GetPrinterAttributes, Uri(p2), g => g.Add(IppAttr.Keyword("requested-attributes", "printer-name"))), null, Info(p2.Path));
        Assert.Equal(p2.DisplayName, r1.Find(IppTag.PrinterAttributes, "printer-name")!.First!.AsString);
        var root = await CallAsync(two.Engine, Request(IppOperation.GetPrinterAttributes, "ipp://h/"), null, Info("/"));
        Assert.Equal(IppStatus.ClientErrorNotFound, root.Status);

        await using var one = new EngineFixture();
        var okRoot = await CallAsync(one.Engine, Request(IppOperation.GetPrinterAttributes, "ipp://h/ipp/print"), null, Info("/ipp/print"));
        Assert.Equal(IppStatus.SuccessfulOk, okRoot.Status);
    }

    // ------------------------------------------------------------------ Validate-Job / Print-Job

    [Fact]
    public async Task ValidateJob_OkAndUnsupportedHandling()
    {
        await using var f = new EngineFixture();
        string uri = Uri(f.P);
        var ok = await CallAsync(f.Engine, Request(IppOperation.ValidateJob, uri, null, j => j.Add(IppAttr.Integer("copies", 2))), info: Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, ok.Status);
        Assert.Empty(f.Processor.Jobs);

        // sides hai mặt trên máy không duplex, không fidelity → 0x0001 + nhóm unsupported
        var sub = await CallAsync(f.Engine, Request(IppOperation.ValidateJob, uri, null, j => j.Add(IppAttr.Keyword("sides", "two-sided-long-edge"))), info: Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOkIgnoredOrSubstitutedAttributes, sub.Status);
        Assert.Equal("two-sided-long-edge", sub.Find(IppTag.UnsupportedAttributes, "sides")!.First!.AsString);

        // có fidelity → 0x040B
        var strict = await CallAsync(f.Engine, Request(IppOperation.ValidateJob, uri, o => o.Add(IppAttr.Boolean("ipp-attribute-fidelity", true)),
            j => j.Add(IppAttr.Keyword("sides", "two-sided-long-edge"))), info: Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorAttributesOrValuesNotSupported, strict.Status);
        Assert.NotNull(strict.Find(IppTag.UnsupportedAttributes, "sides"));

        // copies ngoài dải
        var big = await CallAsync(f.Engine, Request(IppOperation.ValidateJob, uri, null, j => j.Add(IppAttr.Integer("copies", 500))), info: Info(f.P.Path));
        Assert.NotNull(big.Find(IppTag.UnsupportedAttributes, "copies"));

        // định dạng / nén
        var fmt = await CallAsync(f.Engine, Request(IppOperation.ValidateJob, uri, o => o.Add(IppAttr.Mime("document-format", "image/tiff"))), info: Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorDocumentFormatNotSupported, fmt.Status);
        Assert.NotNull(fmt.Find(IppTag.UnsupportedAttributes, "document-format"));
        var gz = await CallAsync(f.Engine, Request(IppOperation.ValidateJob, uri, o => o.Add(IppAttr.Keyword("compression", "gzip"))), info: Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorCompressionNotSupported, gz.Status);
        var none = await CallAsync(f.Engine, Request(IppOperation.ValidateJob, uri, o => o.Add(IppAttr.Keyword("compression", "none"))), info: Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, none.Status);
    }

    [Fact]
    public async Task PrintJob_Jpeg_ReachesProcessorWithOptions_AndCompletes()
    {
        await using var f = new EngineFixture(OneProfile(color: true, duplex: true));
        var r = await f.PrintJobAsync(Jpeg,
            o => { o.Add(IppAttr.Name("requesting-user-name", "Lan")); o.Add(IppAttr.Name("job-name", "Ảnh cưới")); o.Add(IppAttr.Mime("document-format", "image/jpeg")); },
            j =>
            {
                j.Add(IppAttr.Integer("copies", 3));
                j.Add(IppAttr.Keyword("sides", "two-sided-short-edge"));
                j.Add(IppAttr.Keyword("print-color-mode", "monochrome"));
                j.Add(IppAttr.Enum("orientation-requested", 4));
                j.Add(IppAttr.Enum("print-quality", 5));
                j.Add(IppAttr.Keyword("media", "na_letter_8.5x11in"));
            });
        Assert.Equal(IppStatus.SuccessfulOk, r.Status);
        var jg = r.Group(IppTag.JobAttributes)!;
        int id = jg.Find("job-id")!.First!.AsInt;
        Assert.Equal(1, id);
        Assert.Equal($"ipp://192.168.1.5:631{f.P.Path}/1", jg.Find("job-uri")!.First!.AsString);
        Assert.Contains(jg.Find("job-state")!.First!.AsInt, new[] { IppJobStates.Pending, IppJobStates.Processing, IppJobStates.Completed });
        Assert.True(await f.WaitStateAsync(id, IppJobStates.Completed));
        var job = Assert.Single(f.Processor.Jobs);
        Assert.Equal(WebFileKind.Jpeg, job.Kind);
        Assert.Equal(3, job.Copies);
        Assert.Equal("Ảnh cưới", job.FileName);
        Assert.Equal("192.168.1.77", job.ClientIp);
        Assert.Equal("HP LaserJet M15w", job.Printer.PrinterName);
        Assert.True(job.Options!.Monochrome);
        Assert.Equal(2, job.Options.Duplex);
        Assert.Equal(21590, job.Options.MediaWidthHundredthsMm);
        Assert.Equal(27940, job.Options.MediaHeightHundredthsMm);
        Assert.Equal(Jpeg, f.Processor.Contents[0]);
        Assert.False(File.Exists(job.TempPath)); // hàng đợi đã xoá file tạm
        var jobs = f.Engine.SnapshotJobs();
        Assert.Equal("Lan", jobs[0].User);
        Assert.Equal(3, jobs[0].Impressions); // 1 trang × 3 bản (FakeProcessor)
    }

    [Fact]
    public async Task PrintJob_SniffsContent_OctetStreamPdf_AndRasterKinds()
    {
        await using var f = new EngineFixture();
        await f.PrintJobAsync(Pdf, o => o.Add(IppAttr.Mime("document-format", "application/octet-stream")));
        byte[] urf = System.Text.Encoding.ASCII.GetBytes("UNIRAST\0").Concat(new byte[100]).ToArray();
        await f.PrintJobAsync(urf, o => o.Add(IppAttr.Mime("document-format", "image/urf")));
        byte[] pwg = System.Text.Encoding.ASCII.GetBytes("RaS2").Concat(new byte[100]).ToArray();
        await f.PrintJobAsync(pwg);
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Processor.Jobs.Count == 3));
        Assert.Equal(new[] { WebFileKind.Pdf, WebFileKind.Urf, WebFileKind.PwgRaster }, f.Processor.Jobs.Select(j => j.Kind).ToArray());
    }

    [Fact]
    public async Task PrintJob_GarbageAndEmpty_AreRejected_AndLeaveNoTempFiles()
    {
        await using var f = new EngineFixture();
        var garbage = await f.PrintJobAsync(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
        Assert.Equal(IppStatus.ClientErrorDocumentFormatError, garbage.Status);
        var empty = await f.PrintJobAsync(Array.Empty<byte>());
        Assert.Equal(IppStatus.ClientErrorBadRequest, empty.Status);
        Assert.Empty(f.Processor.Jobs);
        Assert.Empty(Directory.Exists(f.TempDir) ? Directory.GetFiles(f.TempDir) : Array.Empty<string>());
        Assert.Empty(f.Engine.SnapshotJobs());
    }

    [Fact]
    public async Task PrintJob_TooLarge_Is0408()
    {
        await using var f = new EngineFixture(null, o => o.MaxDocumentBytes = 1000);
        var big = Jpeg.Concat(new byte[2000]).ToArray();
        var r = await f.PrintJobAsync(big);
        Assert.Equal(IppStatus.ClientErrorRequestEntityTooLarge, r.Status);
        Assert.Empty(Directory.GetFiles(f.TempDir));
    }

    [Fact]
    public async Task PrintJob_ProcessorFailure_AbortsJob_WithReason()
    {
        await using var f = new EngineFixture();
        f.Processor.Handler = _ => Task.FromResult(WebPrintResult.PrintFailed("hết giấy"));
        var r = await f.PrintJobAsync();
        int id = r.Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt;
        Assert.True(await f.WaitStateAsync(id, IppJobStates.Aborted));
        var ja = await CallAsync(f.Engine, Request(IppOperation.GetJobAttributes, Uri(f.P), o => o.Add(IppAttr.Integer("job-id", id))), null, Info(f.P.Path));
        Assert.Equal(new[] { "aborted-by-system" }, ja.Find(IppTag.JobAttributes, "job-state-reasons")!.Strings.ToArray());
    }

    [Fact]
    public async Task PrintJob_BadFile_AbortsWithDocumentFormatError()
    {
        await using var f = new EngineFixture();
        f.Processor.Handler = _ => Task.FromResult(WebPrintResult.BadFile("PDF hỏng"));
        int id = (await f.PrintJobAsync(Pdf)).Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt;
        Assert.True(await f.WaitStateAsync(id, IppJobStates.Aborted));
        Assert.Equal(new[] { "document-format-error" }, f.Engine.SnapshotJobs().Single(j => j.Id == id).Reasons.ToArray());
    }

    [Fact]
    public async Task PrintJob_JobsRunSequentially_NeverInParallel()
    {
        await using var f = new EngineFixture();
        for (int i = 0; i < 5; i++) await f.PrintJobAsync();
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Engine.SnapshotJobs().All(j => j.State == IppJobStates.Completed)));
        Assert.Equal(1, f.Processor.MaxConcurrent);
    }

    // ------------------------------------------------------------------ Create-Job / Send-Document / Close-Job

    [Fact]
    public async Task CreateJob_SendDocument_FullFlow_WithFakeProcessor()
    {
        await using var f = new EngineFixture();
        string uri = Uri(f.P);
        var created = await CallAsync(f.Engine, Request(IppOperation.CreateJob, uri, o => o.Add(IppAttr.Name("job-name", "Hợp đồng")), j => j.Add(IppAttr.Integer("copies", 2))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, created.Status);
        var jg = created.Group(IppTag.JobAttributes)!;
        int id = jg.Find("job-id")!.First!.AsInt;
        Assert.Equal(IppJobStates.PendingHeld, jg.Find("job-state")!.First!.AsInt);
        Assert.Equal(new[] { "job-incoming" }, jg.Find("job-state-reasons")!.Strings.ToArray());
        Assert.Empty(f.Processor.Jobs);

        // Get-Jobs not-completed thấy job đang giữ
        var gj = await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri), null, Info(f.P.Path));
        Assert.Equal(id, gj.Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt);

        var sent = await CallAsync(f.Engine, Request(IppOperation.SendDocument, uri,
            o => { o.Add(IppAttr.Integer("job-id", id)); o.Add(IppAttr.Boolean("last-document", true)); o.Add(IppAttr.Mime("document-format", "application/pdf")); }),
            Pdf, Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, sent.Status);
        Assert.True(await f.WaitStateAsync(id, IppJobStates.Completed));
        var pj = Assert.Single(f.Processor.Jobs);
        Assert.Equal(WebFileKind.Pdf, pj.Kind);
        Assert.Equal(2, pj.Copies);
        Assert.Equal("Hợp đồng", pj.FileName);

        // Send-Document lần hai vào job đã xong → not-possible
        var again = await CallAsync(f.Engine, Request(IppOperation.SendDocument, uri,
            o => { o.Add(IppAttr.Integer("job-id", id)); o.Add(IppAttr.Boolean("last-document", true)); }), Pdf, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorNotPossible, again.Status);
    }

    [Fact]
    public async Task SendDocument_Errors_LastDocumentFalse_Missing_UnknownJob_BadFormat()
    {
        await using var f = new EngineFixture();
        string uri = Uri(f.P);
        int id = (await CallAsync(f.Engine, Request(IppOperation.CreateJob, uri), null, Info(f.P.Path))).Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt;
        var notLast = await CallAsync(f.Engine, Request(IppOperation.SendDocument, uri, o => { o.Add(IppAttr.Integer("job-id", id)); o.Add(IppAttr.Boolean("last-document", false)); }), Pdf, Info(f.P.Path));
        Assert.Equal(IppStatus.ServerErrorMultipleDocumentJobsNotSupported, notLast.Status);
        var noLast = await CallAsync(f.Engine, Request(IppOperation.SendDocument, uri, o => o.Add(IppAttr.Integer("job-id", id))), Pdf, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorBadRequest, noLast.Status);
        var unknown = await CallAsync(f.Engine, Request(IppOperation.SendDocument, uri, o => { o.Add(IppAttr.Integer("job-id", 999)); o.Add(IppAttr.Boolean("last-document", true)); }), Pdf, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorNotFound, unknown.Status);
        var junk = await CallAsync(f.Engine, Request(IppOperation.SendDocument, uri, o => { o.Add(IppAttr.Integer("job-id", id)); o.Add(IppAttr.Boolean("last-document", true)); }), new byte[20], Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorDocumentFormatError, junk.Status);
        Assert.Equal(IppJobStates.PendingHeld, f.Engine.GetJobState(id)); // vẫn chờ tài liệu đúng
        // job-uri thay cho job-id
        var viaUri = await CallAsync(f.Engine, Request(IppOperation.SendDocument, null, o => { o.Add(IppAttr.Uri("job-uri", $"{uri}/{id}")); o.Add(IppAttr.Boolean("last-document", true)); }), Pdf, Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, viaUri.Status);
    }

    [Fact]
    public async Task CloseJob_OnEmptyHeldJob_CancelsIt_AndHoldTimeoutAbortsAbandonedJobs()
    {
        await using var f = new EngineFixture();
        string uri = Uri(f.P);
        int a = (await CallAsync(f.Engine, Request(IppOperation.CreateJob, uri), null, Info(f.P.Path))).Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt;
        var close = await CallAsync(f.Engine, Request(IppOperation.CloseJob, uri, o => o.Add(IppAttr.Integer("job-id", a))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, close.Status);
        Assert.Equal(IppJobStates.Canceled, f.Engine.GetJobState(a));
        var close2 = await CallAsync(f.Engine, Request(IppOperation.CloseJob, uri, o => o.Add(IppAttr.Integer("job-id", a))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorNotPossible, close2.Status);

        int b = (await CallAsync(f.Engine, Request(IppOperation.CreateJob, uri), null, Info(f.P.Path))).Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt;
        f.Now += TimeSpan.FromSeconds(121);
        await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri), null, Info(f.P.Path)); // mọi yêu cầu kích hoạt dọn job bỏ dở
        Assert.Equal(IppJobStates.Aborted, f.Engine.GetJobState(b));
    }

    // ------------------------------------------------------------------ Get-Jobs / Get-Job-Attributes / Cancel

    [Fact]
    public async Task GetJobs_WhichJobsLimitMyJobsAndRequestedAttributes()
    {
        await using var f = new EngineFixture();
        string uri = Uri(f.P);
        var gate = new TaskCompletionSource();
        f.Processor.Handler = async _ => { await gate.Task; return WebPrintResult.Success(1, 1); };
        await f.PrintJobAsync(Jpeg, o => o.Add(IppAttr.Name("requesting-user-name", "an")));
        await f.PrintJobAsync(Jpeg, o => o.Add(IppAttr.Name("requesting-user-name", "binh")));
        await f.PrintJobAsync(Jpeg, o => o.Add(IppAttr.Name("requesting-user-name", "an")));
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Engine.GetJobState(1) == IppJobStates.Processing));

        var nc = await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri), null, Info(f.P.Path));
        Assert.Equal(new[] { 1, 2, 3 }, nc.Groups.Where(g => g.Tag == IppTag.JobAttributes).Select(g => g.Find("job-id")!.First!.AsInt).ToArray());
        // mặc định chỉ job-id + job-uri
        Assert.Equal(2, nc.Groups.First(g => g.Tag == IppTag.JobAttributes).Attributes.Count);
        var mine = await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri, o => { o.Add(IppAttr.Boolean("my-jobs", true)); o.Add(IppAttr.Name("requesting-user-name", "an")); }), null, Info(f.P.Path));
        Assert.Equal(2, mine.Groups.Count(g => g.Tag == IppTag.JobAttributes));
        var lim = await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri, o => o.Add(IppAttr.Integer("limit", 1))), null, Info(f.P.Path));
        Assert.Equal(1, lim.Groups.Count(g => g.Tag == IppTag.JobAttributes));
        var states = await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri, o => o.Add(IppAttr.Keyword("requested-attributes", "job-state", "job-name"))), null, Info(f.P.Path));
        Assert.Equal(new[] { "job-name", "job-state" }, states.Groups.First(g => g.Tag == IppTag.JobAttributes).Attributes.Select(a => a.Name).OrderBy(x => x).ToArray());
        var comp0 = await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri, o => o.Add(IppAttr.Keyword("which-jobs", "completed"))), null, Info(f.P.Path));
        Assert.Empty(comp0.Groups.Where(g => g.Tag == IppTag.JobAttributes));
        var badWhich = await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri, o => o.Add(IppAttr.Keyword("which-jobs", "bogus"))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorAttributesOrValuesNotSupported, badWhich.Status);

        gate.SetResult();
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Engine.SnapshotJobs().All(j => j.State == IppJobStates.Completed)));
        var done = await CallAsync(f.Engine, Request(IppOperation.GetJobs, uri, o => o.Add(IppAttr.Keyword("which-jobs", "completed"))), null, Info(f.P.Path));
        Assert.Equal(new[] { 3, 2, 1 }, done.Groups.Where(g => g.Tag == IppTag.JobAttributes).Select(g => g.Find("job-id")!.First!.AsInt).ToArray()); // mới nhất trước
    }

    [Fact]
    public async Task GetJobAttributes_ReturnsDescriptionAttributes_AndNotFound()
    {
        await using var f = new EngineFixture();
        string uri = Uri(f.P);
        int id = (await f.PrintJobAsync()).Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt;
        Assert.True(await f.WaitStateAsync(id, IppJobStates.Completed));
        var r = await CallAsync(f.Engine, Request(IppOperation.GetJobAttributes, uri, o => o.Add(IppAttr.Integer("job-id", id))), null, Info(f.P.Path));
        var g = r.Group(IppTag.JobAttributes)!;
        foreach (string n in new[] { "job-id", "job-uri", "job-printer-uri", "job-state", "job-state-reasons", "job-name", "job-originating-user-name", "time-at-creation",
                     "time-at-processing", "time-at-completed", "job-impressions-completed", "job-uuid", "date-time-at-creation" })
            Assert.NotNull(g.Find(n));
        Assert.Equal(IppJobStates.Completed, g.Find("job-state")!.First!.AsInt);
        Assert.Equal(new[] { "job-completed-successfully" }, g.Find("job-state-reasons")!.Strings.ToArray());
        Assert.NotEqual(IppTag.NoValue, g.Find("time-at-completed")!.Tag);
        var nf = await CallAsync(f.Engine, Request(IppOperation.GetJobAttributes, uri, o => o.Add(IppAttr.Integer("job-id", 42))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorNotFound, nf.Status);
        var noId = await CallAsync(f.Engine, Request(IppOperation.GetJobAttributes, uri), null, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorBadRequest, noId.Status);
    }

    [Fact]
    public async Task CancelJob_Pending_Processing_Completed_AndCancelMyJobs()
    {
        await using var f = new EngineFixture();
        string uri = Uri(f.P);
        var gate = new TaskCompletionSource();
        f.Processor.Handler = async _ => { await gate.Task; return WebPrintResult.Success(1, 1); };
        await f.PrintJobAsync(Jpeg, o => o.Add(IppAttr.Name("requesting-user-name", "an")));   // 1: đang in
        await f.PrintJobAsync(Jpeg, o => o.Add(IppAttr.Name("requesting-user-name", "an")));   // 2: chờ
        await f.PrintJobAsync(Jpeg, o => o.Add(IppAttr.Name("requesting-user-name", "binh"))); // 3: chờ
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Engine.GetJobState(1) == IppJobStates.Processing));

        var c2 = await CallAsync(f.Engine, Request(IppOperation.CancelJob, uri, o => o.Add(IppAttr.Integer("job-id", 2))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, c2.Status);
        Assert.Equal(IppJobStates.Canceled, f.Engine.GetJobState(2));
        var again = await CallAsync(f.Engine, Request(IppOperation.CancelJob, uri, o => o.Add(IppAttr.Integer("job-id", 2))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorNotPossible, again.Status);

        var cm = await CallAsync(f.Engine, Request(IppOperation.CancelMyJobs, uri, o => o.Add(IppAttr.Name("requesting-user-name", "an"))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, cm.Status);
        Assert.Equal(IppJobStates.Canceled, f.Engine.GetJobState(1)); // đang in của "an" cũng bị huỷ
        Assert.NotEqual(IppJobStates.Canceled, f.Engine.GetJobState(3)); // của "binh" giữ nguyên
        Assert.True(f.Engine.SnapshotJobs().Single(j => j.Id == 1).CancelRequested);

        gate.SetResult();
        Assert.True(await f.WaitStateAsync(3, IppJobStates.Completed));
        Assert.Equal(IppJobStates.Canceled, f.Engine.GetJobState(1)); // kết quả của processor không đè trạng thái "canceled"
        Assert.Single(f.Processor.Jobs.Where(j => j.FileName == "Untitled").ToList().Take(1)); // job 2 bị huỷ trước khi tới processor
        Assert.Equal(2, f.Processor.Jobs.Count); // job 1 (đã bắt đầu) + job 3
        var done = await CallAsync(f.Engine, Request(IppOperation.CancelJob, uri, o => o.Add(IppAttr.Integer("job-id", 3))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.ClientErrorNotPossible, done.Status);
    }

    [Fact]
    public async Task IdentifyPrinter_IsAcceptedAsNoOp()
    {
        await using var f = new EngineFixture();
        var r = await CallAsync(f.Engine, Request(IppOperation.IdentifyPrinter, Uri(f.P), o => o.Add(IppAttr.Keyword("identify-actions", "sound"))), null, Info(f.P.Path));
        Assert.Equal(IppStatus.SuccessfulOk, r.Status);
    }

    [Fact]
    public async Task JobHistory_KeepsOnlyLast50Finished()
    {
        await using var f = new EngineFixture();
        for (int i = 0; i < 60; i++)
        {
            int id = (await f.PrintJobAsync()).Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt;
            Assert.True(await f.WaitStateAsync(id, IppJobStates.Completed));
        }
        var jobs = f.Engine.SnapshotJobs();
        Assert.Equal(50, jobs.Count);
        Assert.Equal(11, jobs.Min(j => j.Id));
        Assert.Equal(60, jobs.Max(j => j.Id));
    }

    [Fact]
    public async Task QueueFull_ReturnsBusy_AndDoesNotLeakTempFiles()
    {
        await using var f = new EngineFixture();
        var gate = new TaskCompletionSource();
        f.Processor.Handler = async _ => { await gate.Task; return WebPrintResult.Success(1, 1); };
        for (int i = 0; i < WebPrintQueue.Capacity; i++) Assert.Equal(IppStatus.SuccessfulOk, (await f.PrintJobAsync()).Status);
        var busy = await f.PrintJobAsync();
        Assert.Equal(IppStatus.ServerErrorBusy, busy.Status);
        Assert.Equal(WebPrintQueue.Capacity, Directory.GetFiles(f.TempDir).Length);
        gate.SetResult();
        Assert.True(await TestSupport.WaitUntilAsync(() => Directory.GetFiles(f.TempDir).Length == 0, 10000));
    }

    [Fact]
    public async Task PrinterState_IsProcessingWhileJobsActive()
    {
        await using var f = new EngineFixture();
        var gate = new TaskCompletionSource();
        f.Processor.Handler = async _ => { await gate.Task; return WebPrintResult.Success(1, 1); };
        await f.PrintJobAsync();
        var busy = (await GetAttrsAsync(f, "printer-state", "queued-job-count")).Group(IppTag.PrinterAttributes)!;
        Assert.Equal(IppEnums.PrinterProcessing, busy.Find("printer-state")!.First!.AsInt);
        Assert.Equal(1, busy.Find("queued-job-count")!.First!.AsInt);
        gate.SetResult();
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Engine.GetJobState(1) == IppJobStates.Completed));
        var idle = (await GetAttrsAsync(f, "printer-state")).Group(IppTag.PrinterAttributes)!;
        Assert.Equal(IppEnums.PrinterIdle, idle.Find("printer-state")!.First!.AsInt);
    }
}
