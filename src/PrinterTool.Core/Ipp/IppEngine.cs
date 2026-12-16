using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Core.Ipp;

/// <summary>Thông tin kết nối HTTP của một yêu cầu IPP (do server cung cấp).</summary>
public sealed record IppRequestInfo(string ClientIp, string? HostHeader, IPAddress? LocalAddress, string HttpPath);

public sealed class IppEngineOptions
{
    public Func<IReadOnlyList<IppPrinterProfile>> GetProfiles { get; set; } = () => Array.Empty<IppPrinterProfile>();
    public IWebPrintProcessor Processor { get; set; } = null!;
    public string TempDirectory { get; set; } = AppPaths.AirPrintTempDirectory;
    public Func<DateTimeOffset>? Clock { get; set; }
    /// <summary>Số job đã kết thúc được giữ lại để Get-Jobs / Get-Job-Attributes.</summary>
    public int MaxJobHistory { get; set; } = 50;
    public long MaxDocumentBytes { get; set; } = 100L * 1024 * 1024;
    /// <summary>Create-Job mà không có Send-Document sau chừng này thì bị huỷ (multiple-operation-time-out).</summary>
    public TimeSpan HoldTimeout { get; set; } = TimeSpan.FromSeconds(120);
    /// <summary>Cổng dùng để dựng URI khi không có Host header.</summary>
    public int AdvertisedPort { get; set; } = IppConstants.Port;
}

/// <summary>Công việc IPP trong bộ nhớ. Mọi thay đổi do <see cref="IppEngine"/> làm dưới khoá của nó.</summary>
public sealed class IppJob
{
    public int Id { get; init; }
    public Guid Uuid { get; } = Guid.NewGuid();
    public required IppPrinterProfile Printer { get; init; }
    public string Name { get; init; } = "";
    public string User { get; init; } = "anonymous";
    public string ClientIp { get; init; } = "";
    public required IppJobOptions Options { get; init; }
    public int State { get; internal set; } = IppJobStates.Pending;
    public List<string> Reasons { get; internal set; } = new() { "none" };
    public string Message { get; internal set; } = "";
    public DateTimeOffset Created { get; init; }
    public DateTimeOffset? Processing { get; internal set; }
    public DateTimeOffset? Completed { get; internal set; }
    public int Impressions { get; internal set; }
    public long Octets { get; internal set; }
    public bool HasDocument { get; internal set; }
    public string? Format { get; internal set; }
    public bool Closed { get; internal set; }
    public volatile bool CancelRequested;
}

/// <summary>
/// Lõi giao thức IPP (RFC 8011 + PWG 5100.x): kiểm tra yêu cầu, định tuyến máy in theo printer-uri, các thao tác,
/// bảng công việc trong bộ nhớ. KHÔNG biết gì về HTTP/socket: nhận <see cref="IppMessage"/> + luồng tài liệu, trả <see cref="IppMessage"/>.
/// In thật đi qua <see cref="WebPrintQueue"/> (tuần tự) bằng <see cref="IWebPrintProcessor"/>.
/// </summary>
public sealed class IppEngine : IAsyncDisposable
{
    private readonly IppEngineOptions _o;
    private readonly WebPrintQueue _queue;
    private readonly object _gate = new();
    private readonly List<IppJob> _jobs = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly DateTimeOffset _start;
    private int _nextJobId;

    private static readonly Regex HostRx = new(@"^(?:[A-Za-z0-9._-]+|\[[0-9A-Fa-f:.]+\])(?::[0-9]{1,5})?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public IppEngine(IppEngineOptions options)
    {
        _o = options;
        if (_o.Processor is null) throw new ArgumentException("Thiếu Processor.", nameof(options));
        _clock = _o.Clock ?? (() => DateTimeOffset.UtcNow);
        _start = _clock();
        _queue = new WebPrintQueue(new JobProcessor(this, _o.Processor));
    }

    public int PendingJobs => _queue.Pending;

    /// <summary>Trạng thái job (test / chẩn đoán); null nếu không có.</summary>
    public int? GetJobState(int id) { lock (_gate) return _jobs.FirstOrDefault(j => j.Id == id)?.State; }

    public IReadOnlyList<IppJob> SnapshotJobs() { lock (_gate) return _jobs.ToList(); }

    // ------------------------------------------------------------------ vào chính

    public async Task<IppMessage> HandleAsync(IppMessage req, Stream? body, IppRequestInfo info, CancellationToken ct)
    {
        ExpireHeld();
        var (rmaj, rmin) = ResponseVersion(req);

        IppMessage Fail(IppStatus st, string msg) => Response(req, rmaj, rmin, st, msg);

        if (req.Major is not (1 or 2)) return Response(req, 2, 0, IppStatus.ServerErrorVersionNotSupported, "IPP version not supported");
        if (req.RequestId <= 0) return Fail(IppStatus.ClientErrorBadRequest, "request-id must be greater than zero");

        var opGroup = req.Groups.FirstOrDefault();
        if (opGroup is null || opGroup.Tag != IppTag.OperationAttributes)
            return Fail(IppStatus.ClientErrorBadRequest, "The first attribute group must be operation-attributes");
        if (req.Groups.Count(g => g.Tag == IppTag.OperationAttributes) > 1)
            return Fail(IppStatus.ClientErrorBadRequest, "Only one operation-attributes group is allowed");
        if (opGroup.Attributes.Count < 2 || opGroup.Attributes[0].Name != "attributes-charset" || opGroup.Attributes[0].Tag != IppTag.Charset ||
            opGroup.Attributes[1].Name != "attributes-natural-language" || opGroup.Attributes[1].Tag != IppTag.NaturalLanguage)
            return Fail(IppStatus.ClientErrorBadRequest, "attributes-charset and attributes-natural-language must be the first two operation attributes");
        string charset = opGroup.Attributes[0].First!.AsString.ToLowerInvariant();
        if (charset is not ("utf-8" or "us-ascii"))
            return Fail(IppStatus.ClientErrorCharsetNotSupported, $"Charset '{charset}' is not supported; use utf-8");

        if (!IppConstants.SupportedOperations.Contains(req.Code))
            return Fail(IppStatus.ServerErrorOperationNotSupported, $"Operation 0x{req.Code:X4} is not supported");

        var op = req.Operation;
        // Tìm máy in theo printer-uri (hoặc job-uri).
        var (printer, uriErr) = ResolvePrinter(req, opGroup, info, op);
        if (printer is null) return uriErr!;
        string authority = Authority(info);

        switch (op)
        {
            case IppOperation.GetPrinterAttributes: return GetPrinterAttributes(req, rmaj, rmin, opGroup, printer, authority);
            case IppOperation.ValidateJob: return await PrintJobAsync(req, rmaj, rmin, opGroup, body, info, printer, authority, validateOnly: true, ct).ConfigureAwait(false);
            case IppOperation.PrintJob: return await PrintJobAsync(req, rmaj, rmin, opGroup, body, info, printer, authority, validateOnly: false, ct).ConfigureAwait(false);
            case IppOperation.CreateJob: return CreateJob(req, rmaj, rmin, opGroup, info, printer, authority);
            case IppOperation.SendDocument: return await SendDocumentAsync(req, rmaj, rmin, opGroup, body, info, printer, authority, ct).ConfigureAwait(false);
            case IppOperation.GetJobs: return GetJobs(req, rmaj, rmin, opGroup, printer, authority);
            case IppOperation.GetJobAttributes: return GetJobAttributes(req, rmaj, rmin, opGroup, printer, authority);
            case IppOperation.CancelJob: return CancelJob(req, rmaj, rmin, opGroup, printer);
            case IppOperation.CancelMyJobs: return CancelMyJobs(req, rmaj, rmin, opGroup, printer, info);
            case IppOperation.CloseJob: return CloseJob(req, rmaj, rmin, opGroup, printer);
            case IppOperation.IdentifyPrinter:
                Logger.Instance.Info($"AirPrint: Identify-Printer '{printer.PrinterName}' từ {info.ClientIp} (không có loa/đèn — bỏ qua).");
                return Response(req, rmaj, rmin, IppStatus.SuccessfulOk, null);
            default: return Fail(IppStatus.ServerErrorOperationNotSupported, "Operation not supported");
        }
    }

    // ------------------------------------------------------------------ phản hồi / URI

    private static (byte Major, byte Minor) ResponseVersion(IppMessage req) =>
        req.Major switch
        {
            1 => (1, req.Minor == 0 ? (byte)0 : (byte)1),
            _ => (2, 0),
        };

    private static IppMessage Response(IppMessage req, byte major, byte minor, IppStatus st, string? message)
    {
        var r = new IppMessage { Major = major, Minor = minor, Code = (ushort)st, RequestId = req.RequestId };
        var g = r.AddGroup(IppTag.OperationAttributes);
        g.Add(IppAttr.Charset("attributes-charset", "utf-8"));
        g.Add(IppAttr.Language("attributes-natural-language", "en"));
        if (!string.IsNullOrEmpty(message)) g.Add(IppAttr.Text("status-message", message));
        return r;
    }

    /// <summary>Authority (host[:port]) dùng dựng URI trả về: Host header đã kiểm tra, trừ địa chỉ link-local; không có thì địa chỉ cục bộ.</summary>
    internal string Authority(IppRequestInfo info)
    {
        string? h = info.HostHeader?.Trim();
        if (!string.IsNullOrEmpty(h) && h.Length <= 255 && HostRx.IsMatch(h) && !IsLinkLocalHost(h)) return h;
        var ip = info.LocalAddress;
        if (ip is not null && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip is not null && !IsLinkLocal(ip) && !IPAddress.Any.Equals(ip))
        {
            string a = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
            return $"{a}:{_o.AdvertisedPort}";
        }
        return $"localhost:{_o.AdvertisedPort}";
    }

    private static bool IsLinkLocalHost(string h) =>
        h.StartsWith("169.254.", StringComparison.Ordinal) || h.StartsWith("[fe80", StringComparison.OrdinalIgnoreCase);

    private static bool IsLinkLocal(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? b[0] == 169 && b[1] == 254
            : b[0] == 0xFE && (b[1] & 0xC0) == 0x80;
    }

    /// <summary>Đường dẫn chuẩn hoá: bỏ query, bỏ '/' cuối.</summary>
    internal static string NormalizePath(string path)
    {
        int q = path.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) path = path[..q];
        path = path.TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    /// <summary>Máy in có đường dẫn trùng (hoặc là tiền tố của đường dẫn job: "/ipp/print/slug/12").</summary>
    internal static IppPrinterProfile? MatchPath(IReadOnlyList<IppPrinterProfile> profiles, string path)
    {
        path = NormalizePath(path);
        foreach (var p in profiles)
        {
            if (string.Equals(path, p.Path, StringComparison.OrdinalIgnoreCase)) return p;
            if (path.StartsWith(p.Path + "/", StringComparison.OrdinalIgnoreCase)) return p;
        }
        return null;
    }

    private static bool IsRoot(string path) => path is "/" or "/ipp" or "/ipp/print";

    private (IppPrinterProfile?, IppMessage?) ResolvePrinter(IppMessage req, IppAttributeGroup op, IppRequestInfo info, IppOperation operation)
    {
        var (maj, min) = ResponseVersion(req);
        IppMessage Err(IppStatus s, string m) => Response(req, maj, min, s, m);
        var profiles = _o.GetProfiles();

        var pu = op.Find("printer-uri");
        var ju = op.Find("job-uri");
        bool jobOp = operation is IppOperation.SendDocument or IppOperation.CancelJob or IppOperation.GetJobAttributes or IppOperation.CloseJob;

        string uriText;
        if (pu is not null)
        {
            if (pu.Tag != IppTag.Uri || pu.Values.Count != 1) return (null, Err(IppStatus.ClientErrorBadRequest, "printer-uri must be a single uri"));
            uriText = pu.First!.AsString;
        }
        else if (jobOp && ju is not null)
        {
            if (ju.Tag != IppTag.Uri || ju.Values.Count != 1) return (null, Err(IppStatus.ClientErrorBadRequest, "job-uri must be a single uri"));
            uriText = ju.First!.AsString;
        }
        else
        {
            return (null, Err(IppStatus.ClientErrorBadRequest, "Missing printer-uri"));
        }

        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
            return (null, Err(IppStatus.ClientErrorBadRequest, "Malformed uri"));
        if (uri.Scheme is not ("ipp" or "ipps" or "http" or "https"))
            return (null, Err(IppStatus.ClientErrorUriSchemeNotSupported, $"URI scheme '{uri.Scheme}' is not supported"));

        string uriPath = Uri.UnescapeDataString(uri.AbsolutePath);
        var printer = MatchPath(profiles, uriPath) ?? MatchPath(profiles, info.HttpPath);
        if (printer is null && profiles.Count == 1 && IsRoot(NormalizePath(uriPath)) && IsRoot(NormalizePath(info.HttpPath)))
            printer = profiles[0]; // một máy in duy nhất: nhập tay "http://IP:631/" hoặc ".../ipp/print"
        if (printer is null) return (null, Err(IppStatus.ClientErrorNotFound, "The printer-uri does not match any printer"));
        return (printer, null);
    }

    // ------------------------------------------------------------------ Get-Printer-Attributes

    private IppMessage GetPrinterAttributes(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppPrinterProfile p, string authority)
    {
        var requested = Requested(op);
        var now = _clock();
        int active;
        lock (_gate) active = _jobs.Count(j => j.Printer.Slug == p.Slug && !IppJobStates.IsFinal(j.State));
        var st = new IppPrinterState(
            active > 0 ? IppEnums.PrinterProcessing : IppEnums.PrinterIdle, active,
            Math.Max(1, (int)(now - _start).TotalSeconds), now, _start,
            active > 0 ? "Processing" : "Idle");
        var entries = IppPrinterAttributes.Build(p, authority, st);
        var r = Response(req, maj, min, IppStatus.SuccessfulOk, null);
        var g = r.AddGroup(IppTag.PrinterAttributes);
        foreach (var a in IppPrinterAttributes.Filter(entries, requested)) g.Add(a);
        return r;
    }

    private static List<string>? Requested(IppAttributeGroup op)
    {
        var a = op.Find("requested-attributes");
        if (a is null) return null;
        return a.Values.Where(v => v.IsString).Select(v => v.AsString).ToList();
    }

    // ------------------------------------------------------------------ Validate-Job / Print-Job

    private sealed record Checked(IppJobOptions Options, List<IppAttribute> Unsupported);

    private (IppMessage? Error, Checked? Ok) CheckJobRequest(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppPrinterProfile p)
    {
        bool fidelity = op.Find("ipp-attribute-fidelity") is { Tag: IppTag.Boolean, First: { } fv } && fv.AsBool;

        var comp = op.Find("compression");
        if (comp is not null && !(comp.Tag == IppTag.Keyword && comp.Values.Count == 1 && comp.First!.AsString == "none"))
        {
            var r = Response(req, maj, min, IppStatus.ClientErrorCompressionNotSupported, "Compression is not supported");
            r.AddGroup(IppTag.UnsupportedAttributes).Add(Copy(comp));
            return (r, null);
        }

        var df = op.Find("document-format");
        if (df is not null)
        {
            if (df.Tag != IppTag.MimeMediaType || df.Values.Count != 1)
                return (Response(req, maj, min, IppStatus.ClientErrorBadRequest, "document-format must be a single mimeMediaType"), null);
            string fmt = df.First!.AsString;
            if (!IppConstants.SupportedFormats.Contains(fmt, StringComparer.OrdinalIgnoreCase))
            {
                var r = Response(req, maj, min, IppStatus.ClientErrorDocumentFormatNotSupported, $"Document format '{fmt}' is not supported");
                r.AddGroup(IppTag.UnsupportedAttributes).Add(Copy(df));
                return (r, null);
            }
        }

        var jt = IppJobTemplate.Validate(req.Group(IppTag.JobAttributes), p);
        if (jt.Unsupported.Count > 0 && fidelity)
        {
            var r = Response(req, maj, min, IppStatus.ClientErrorAttributesOrValuesNotSupported, "Unsupported job attributes with ipp-attribute-fidelity=true");
            var ug = r.AddGroup(IppTag.UnsupportedAttributes);
            foreach (var u in jt.Unsupported) ug.Add(CopyOf(req, u));
            return (r, null);
        }
        return (null, new Checked(jt.Options, jt.Unsupported.ToList()));
    }

    /// <summary>Thuộc tính "unsupported": trả lại đúng giá trị khách gửi (RFC 8011 4.1.7) nếu tìm được, nếu không thì out-of-band unsupported.</summary>
    private static IppAttribute CopyOf(IppMessage req, IppAttribute marker)
    {
        var orig = req.Group(IppTag.JobAttributes)?.Find(marker.Name);
        return orig is null ? marker : Copy(orig);
    }

    private static IppAttribute Copy(IppAttribute a) => new(a.Name, a.Values.ToArray());

    private static void AddUnsupported(IppMessage r, IppMessage req, Checked c)
    {
        if (c.Unsupported.Count == 0) return;
        var ug = r.AddGroup(IppTag.UnsupportedAttributes);
        foreach (var u in c.Unsupported) ug.Add(CopyOf(req, u));
    }

    private async Task<IppMessage> PrintJobAsync(IppMessage req, byte maj, byte min, IppAttributeGroup op, Stream? body, IppRequestInfo info,
        IppPrinterProfile p, string authority, bool validateOnly, CancellationToken ct)
    {
        var (err, chk) = CheckJobRequest(req, maj, min, op, p);
        if (err is not null) return err;
        var ck = chk!;
        var okStatus = ck.Unsupported.Count > 0 ? IppStatus.SuccessfulOkIgnoredOrSubstitutedAttributes : IppStatus.SuccessfulOk;

        if (validateOnly)
        {
            var vr = Response(req, maj, min, okStatus, null);
            AddUnsupported(vr, req, ck);
            return vr;
        }

        if (_queue.Pending >= WebPrintQueue.Capacity)
            return Response(req, maj, min, IppStatus.ServerErrorBusy, "Print queue is full, try again later");

        (string Path, long Size) doc;
        long recv0 = PrintTimings.Now();
        try { doc = await ReceiveDocumentAsync(body, ct).ConfigureAwait(false); }
        catch (DocumentTooLargeException)
        {
            return Response(req, maj, min, IppStatus.ClientErrorRequestEntityTooLarge, "Document is too large (limit 100 MB)");
        }
        var receiveTime = PrintTimings.ToSpan(PrintTimings.Now() - recv0);
        if (doc.Size == 0)
        {
            WebPrintQueue.TryDelete(doc.Path);
            return Response(req, maj, min, IppStatus.ClientErrorBadRequest, "No document data received");
        }

        var (kind, kindErr) = DetectKind(doc.Path, op, req, maj, min);
        if (kindErr is not null) { WebPrintQueue.TryDelete(doc.Path); return kindErr; }

        IppJob job;
        lock (_gate) job = NewJob(p, JobName(op), UserName(op), info.ClientIp, ck.Options);
        lock (_gate)
        {
            job.HasDocument = true;
            job.Closed = true;
            job.Octets = doc.Size;
            job.Format = kind.ToString();
        }
        if (!Enqueue(job, doc.Path, kind, receiveTime))
            return Response(req, maj, min, IppStatus.ServerErrorBusy, "Print queue is full, try again later");

        var r = Response(req, maj, min, okStatus, null);
        AddUnsupported(r, req, ck);
        AddJobRef(r, job, authority);
        return r;
    }

    private sealed class DocumentTooLargeException : Exception { }

    private async Task<(string Path, long Size)> ReceiveDocumentAsync(Stream? body, CancellationToken ct)
    {
        Directory.CreateDirectory(_o.TempDirectory);
        string path = Path.Combine(_o.TempDirectory, $"ipp-{Guid.NewGuid():N}.bin");
        long total = 0;
        try
        {
            await using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
            if (body is not null)
            {
                var buf = new byte[81920];
                int n;
                while ((n = await body.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > _o.MaxDocumentBytes) throw new DocumentTooLargeException();
                    await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            WebPrintQueue.TryDelete(path);
            throw;
        }
        return (path, total);
    }

    /// <summary>Nhận dạng theo nội dung (không tin document-format vì "octet-stream" là mặc định và máy khách có thể khai sai).</summary>
    private static (WebFileKind Kind, IppMessage? Error) DetectKind(string path, IppAttributeGroup op, IppMessage req, byte maj, byte min)
    {
        byte[] head = new byte[FileSniffer.HeaderBytes];
        int got;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            got = fs.Read(head, 0, head.Length);
        var kind = IppSniffer.Detect(head.AsSpan(0, got));
        if (kind == WebFileKind.Heic)
            return (kind, Response(req, maj, min, IppStatus.ClientErrorDocumentFormatError, "HEIC is not supported; send JPEG, PDF or raster"));
        if (kind is WebFileKind.Unknown)
            return (kind, Response(req, maj, min, IppStatus.ClientErrorDocumentFormatError, "Unrecognized document data"));
        string? declared = op.Find("document-format")?.First?.AsString;
        if (declared is not null && !string.Equals(declared, IppConstants.Octet, StringComparison.OrdinalIgnoreCase) &&
            IppSniffer.KindOf(declared) is { } dk && dk != kind)
            Logger.Instance.Warn($"AirPrint: khai báo '{declared}' nhưng nội dung là {kind} — in theo nội dung.");
        return (kind, null);
    }

    private static string JobName(IppAttributeGroup op) =>
        Clean(op.Find("job-name")?.First is { IsString: true } v ? v.AsString : null, "Untitled");

    private static string UserName(IppAttributeGroup op) =>
        Clean(op.Find("requesting-user-name")?.First is { IsString: true } v ? v.AsString : null, "anonymous");

    private static string Clean(string? s, string fallback)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        var sb = new StringBuilder();
        foreach (char c in s) if (!char.IsControl(c)) sb.Append(c);
        string t = IppText.Truncate(sb.ToString().Trim(), 255);
        return t.Length == 0 ? fallback : t;
    }

    // ------------------------------------------------------------------ Create-Job / Send-Document / Close-Job

    private IppMessage CreateJob(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppRequestInfo info, IppPrinterProfile p, string authority)
    {
        var (err, chk) = CheckJobRequest(req, maj, min, op, p);
        if (err is not null) return err;
        var ck = chk!;
        if (_queue.Pending >= WebPrintQueue.Capacity)
            return Response(req, maj, min, IppStatus.ServerErrorBusy, "Print queue is full, try again later");
        IppJob job;
        lock (_gate)
        {
            job = NewJob(p, JobName(op), UserName(op), info.ClientIp, ck.Options);
            job.State = IppJobStates.PendingHeld;
            job.Reasons = new List<string> { "job-incoming" };
        }
        var r = Response(req, maj, min, ck.Unsupported.Count > 0 ? IppStatus.SuccessfulOkIgnoredOrSubstitutedAttributes : IppStatus.SuccessfulOk, null);
        AddUnsupported(r, req, ck);
        AddJobRef(r, job, authority);
        return r;
    }

    private async Task<IppMessage> SendDocumentAsync(IppMessage req, byte maj, byte min, IppAttributeGroup op, Stream? body, IppRequestInfo info,
        IppPrinterProfile p, string authority, CancellationToken ct)
    {
        var (job, err) = FindJob(req, maj, min, op, p);
        if (job is null) return err!;

        var last = op.Find("last-document");
        if (last is null || last.Tag != IppTag.Boolean) return Response(req, maj, min, IppStatus.ClientErrorBadRequest, "last-document is required");
        if (!last.First!.AsBool)
            return Response(req, maj, min, IppStatus.ServerErrorMultipleDocumentJobsNotSupported, "Only single-document jobs are supported; send last-document=true");

        lock (_gate)
        {
            if (job.State != IppJobStates.PendingHeld || job.HasDocument)
                return Response(req, maj, min, IppStatus.ClientErrorNotPossible, "The job is not waiting for a document");
        }

        var comp = op.Find("compression");
        if (comp is not null && !(comp.Tag == IppTag.Keyword && comp.Values.Count == 1 && comp.First!.AsString == "none"))
        {
            var r0 = Response(req, maj, min, IppStatus.ClientErrorCompressionNotSupported, "Compression is not supported");
            r0.AddGroup(IppTag.UnsupportedAttributes).Add(Copy(comp));
            return r0;
        }
        var df = op.Find("document-format");
        if (df is not null && (df.Tag != IppTag.MimeMediaType || df.Values.Count != 1 || !IppConstants.SupportedFormats.Contains(df.First!.AsString, StringComparer.OrdinalIgnoreCase)))
        {
            var r1 = Response(req, maj, min, IppStatus.ClientErrorDocumentFormatNotSupported, "Document format is not supported");
            r1.AddGroup(IppTag.UnsupportedAttributes).Add(Copy(df));
            return r1;
        }

        (string Path, long Size) doc;
        long recv0 = PrintTimings.Now();
        try { doc = await ReceiveDocumentAsync(body, ct).ConfigureAwait(false); }
        catch (DocumentTooLargeException)
        {
            return Response(req, maj, min, IppStatus.ClientErrorRequestEntityTooLarge, "Document is too large (limit 100 MB)");
        }
        var receiveTime = PrintTimings.ToSpan(PrintTimings.Now() - recv0);
        if (doc.Size == 0)
        {
            WebPrintQueue.TryDelete(doc.Path);
            return Response(req, maj, min, IppStatus.ClientErrorBadRequest, "No document data received");
        }
        var (kind, kindErr) = DetectKind(doc.Path, op, req, maj, min);
        if (kindErr is not null) { WebPrintQueue.TryDelete(doc.Path); return kindErr; }

        lock (_gate)
        {
            if (job.State != IppJobStates.PendingHeld || job.HasDocument)
            {
                WebPrintQueue.TryDelete(doc.Path);
                return Response(req, maj, min, IppStatus.ClientErrorNotPossible, "The job is not waiting for a document");
            }
            job.HasDocument = true;
            job.Octets = doc.Size;
            job.Format = kind.ToString();
            job.Closed = true;
            job.State = IppJobStates.Pending;
            job.Reasons = new List<string> { "none" };
        }
        if (!Enqueue(job, doc.Path, kind, receiveTime))
            return Response(req, maj, min, IppStatus.ServerErrorBusy, "Print queue is full, try again later");
        var r = Response(req, maj, min, IppStatus.SuccessfulOk, null);
        AddJobRef(r, job, authority);
        return r;
    }

    private IppMessage CloseJob(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppPrinterProfile p)
    {
        var (job, err) = FindJob(req, maj, min, op, p);
        if (job is null) return err!;
        lock (_gate)
        {
            if (IppJobStates.IsFinal(job.State)) return Response(req, maj, min, IppStatus.ClientErrorNotPossible, "The job has already finished");
            if (job.State == IppJobStates.PendingHeld && !job.HasDocument)
                Finish(job, IppJobStates.Canceled, "job-canceled-by-user", "Closed without documents"); // job rỗng: không có gì để in
            job.Closed = true;
        }
        return Response(req, maj, min, IppStatus.SuccessfulOk, null);
    }

    // ------------------------------------------------------------------ bảng công việc

    /// <summary>Gọi trong lock.</summary>
    private IppJob NewJob(IppPrinterProfile p, string name, string user, string clientIp, IppJobOptions options)
    {
        int id = ++_nextJobId;
        var job = new IppJob { Id = id, Printer = p, Name = name, User = user, ClientIp = clientIp, Options = options, Created = _clock() };
        _jobs.Add(job);
        return job;
    }

    private bool Enqueue(IppJob job, string path, WebFileKind kind, TimeSpan receiveTime = default)
    {
        var o = job.Options;
        int duplex = o.Sides switch { IppSides.TwoSidedLongEdge => 1, IppSides.TwoSidedShortEdge => 2, _ => 0 };
        var wj = new WebPrintJob(path, kind, job.Printer.Entry, o.Copies, job.Name, job.ClientIp)
        {
            Tag = job,
            ReceiveTime = receiveTime,
            Options = new PrintJobOptions
            {
                Monochrome = o.Monochrome,
                Duplex = duplex,
                MediaWidthHundredthsMm = o.Media?.X ?? 0,
                MediaHeightHundredthsMm = o.Media?.Y ?? 0,
                IsCancelled = () => job.CancelRequested,
            },
        };
        if (!_queue.TryEnqueue(wj, out var task))
        {
            WebPrintQueue.TryDelete(path);
            lock (_gate) Finish(job, IppJobStates.Aborted, "aborted-by-system", "Print queue is full");
            return false;
        }
        _ = task.ContinueWith(t => OnPrintDone(job, t.IsCompletedSuccessfully ? t.Result : WebPrintResult.PrintFailed("Print task failed")), TaskScheduler.Default);
        return true;
    }

    private void OnPrintDone(IppJob job, WebPrintResult r)
    {
        lock (_gate)
        {
            if (!IppJobStates.IsFinal(job.State)) // job đã bị huỷ thì giữ nguyên trạng thái "canceled"
            {
                if (r.Ok)
                {
                    job.Impressions = r.Pages * Math.Max(1, job.Options.Copies);
                    Finish(job, IppJobStates.Completed, "job-completed-successfully", r.Message);
                }
                else if (r.HttpStatus == 400)
                    Finish(job, IppJobStates.Aborted, "document-format-error", r.Message);
                else
                    Finish(job, IppJobStates.Aborted, "aborted-by-system", r.Message);
            }
        }
        Logger.Instance.Info($"AirPrint: job {job.Id} từ {job.ClientIp} → '{job.Printer.PrinterName}': {job.Format}, {r.Pages} trang × {job.Options.Copies} bản — " +
                             (r.Ok ? "ĐÃ GỬI MÁY IN" : "KẾT THÚC KHÔNG IN ĐƯỢC: " + r.Message) +
                             (r.Timings is { } tm ? $" [{tm.Describe()}]" : ""));
    }

    /// <summary>Gọi trong lock.</summary>
    private void Finish(IppJob job, int state, string reason, string message)
    {
        job.State = state;
        job.Reasons = new List<string> { reason };
        job.Message = message ?? "";
        job.Completed = _clock();
        if (state == IppJobStates.Canceled) job.CancelRequested = true;
        // Giữ tối đa MaxJobHistory job đã kết thúc.
        var finals = _jobs.Where(j => IppJobStates.IsFinal(j.State)).OrderBy(j => j.Id).ToList();
        for (int i = 0; i < finals.Count - _o.MaxJobHistory; i++) _jobs.Remove(finals[i]);
    }

    private void ExpireHeld()
    {
        var now = _clock();
        lock (_gate)
        {
            foreach (var j in _jobs.ToList())
                if (j.State == IppJobStates.PendingHeld && !j.HasDocument && now - j.Created > _o.HoldTimeout)
                    Finish(j, IppJobStates.Aborted, "aborted-by-system", "Timed out waiting for the document");
        }
    }

    /// <summary>Bộ xử lý bọc: báo "đang in" cho job, bỏ qua job đã huỷ.</summary>
    private sealed class JobProcessor : IWebPrintProcessor
    {
        private readonly IppEngine _e;
        private readonly IWebPrintProcessor _inner;
        public JobProcessor(IppEngine e, IWebPrintProcessor inner) { _e = e; _inner = inner; }

        public Task<WebPrintResult> PrintAsync(WebPrintJob job, CancellationToken ct)
        {
            if (job.Tag is IppJob j && !_e.TryStartProcessing(j))
                return Task.FromResult(WebPrintResult.PrintFailed("Job was canceled"));
            return _inner.PrintAsync(job, ct);
        }
    }

    private bool TryStartProcessing(IppJob job)
    {
        lock (_gate)
        {
            if (job.CancelRequested || IppJobStates.IsFinal(job.State)) return false;
            job.State = IppJobStates.Processing;
            job.Reasons = new List<string> { "job-printing" };
            job.Processing = _clock();
            return true;
        }
    }

    // ------------------------------------------------------------------ tìm job

    private (IppJob?, IppMessage?) FindJob(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppPrinterProfile p)
    {
        int id;
        var ju = op.Find("job-uri");
        var ji = op.Find("job-id");
        if (ji is not null)
        {
            if (ji.Tag != IppTag.Integer || ji.Values.Count != 1) return (null, Response(req, maj, min, IppStatus.ClientErrorBadRequest, "job-id must be a single integer"));
            id = ji.First!.AsInt;
        }
        else if (ju is not null && op.Find("printer-uri") is null)
        {
            string text = ju.First?.AsString ?? "";
            if (!Uri.TryCreate(text, UriKind.Absolute, out var u)) return (null, Response(req, maj, min, IppStatus.ClientErrorBadRequest, "Malformed job-uri"));
            string last = u.AbsolutePath.TrimEnd('/');
            last = last[(last.LastIndexOf('/') + 1)..];
            if (!int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out id))
                return (null, Response(req, maj, min, IppStatus.ClientErrorNotFound, "job-uri does not name a job"));
        }
        else
        {
            return (null, Response(req, maj, min, IppStatus.ClientErrorBadRequest, "job-id or job-uri is required"));
        }
        IppJob? job;
        lock (_gate) job = _jobs.FirstOrDefault(j => j.Id == id && j.Printer.Slug == p.Slug);
        if (job is null) return (null, Response(req, maj, min, IppStatus.ClientErrorNotFound, $"Job {id} not found"));
        return (job, null);
    }

    // ------------------------------------------------------------------ Get-Jobs / Get-Job-Attributes / Cancel

    private static readonly string[] KnownWhichJobs =
        { "completed", "not-completed", "aborted", "all", "canceled", "pending", "pending-held", "processing", "processing-stopped" };

    private IppMessage GetJobs(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppPrinterProfile p, string authority)
    {
        string which = "not-completed";
        var wa = op.Find("which-jobs");
        if (wa is not null)
        {
            if (wa.Tag != IppTag.Keyword || wa.Values.Count != 1 || !KnownWhichJobs.Contains(wa.First!.AsString))
            {
                var r0 = Response(req, maj, min, IppStatus.ClientErrorAttributesOrValuesNotSupported, "which-jobs value not supported");
                r0.AddGroup(IppTag.UnsupportedAttributes).Add(Copy(wa));
                return r0;
            }
            which = wa.First.AsString;
        }
        bool my = op.Find("my-jobs") is { Tag: IppTag.Boolean, First: { } mv } && mv.AsBool;
        string user = UserName(op);
        int limit = int.MaxValue;
        if (op.Find("limit") is { Tag: IppTag.Integer, First: { } lv } && lv.AsInt >= 1) limit = lv.AsInt;
        var requested = Requested(op) ?? new List<string> { "job-id", "job-uri" };

        var r = Response(req, maj, min, IppStatus.SuccessfulOk, null);
        lock (_gate)
        {
            var list = _jobs.Where(j => j.Printer.Slug == p.Slug && Matches(j.State, which) &&
                                        (!my || string.Equals(j.User, user, StringComparison.OrdinalIgnoreCase))).ToList();
            // Đang chờ/in: theo thứ tự id tăng; đã kết thúc: mới nhất trước.
            var ordered = list.Where(j => !IppJobStates.IsFinal(j.State)).OrderBy(j => j.Id)
                .Concat(list.Where(j => IppJobStates.IsFinal(j.State)).OrderByDescending(j => j.Id)).Take(limit).ToList();
            foreach (var j in ordered)
            {
                var g = r.AddGroup(IppTag.JobAttributes);
                foreach (var a in FilterJob(JobAttributes(j, authority), requested)) g.Add(a);
            }
        }
        return r;
    }

    private static bool Matches(int state, string which) => which switch
    {
        "all" => true,
        "completed" => IppJobStates.IsFinal(state),
        "not-completed" => !IppJobStates.IsFinal(state),
        "aborted" => state == IppJobStates.Aborted,
        "canceled" => state == IppJobStates.Canceled,
        "pending" => state == IppJobStates.Pending,
        "pending-held" => state == IppJobStates.PendingHeld,
        "processing" => state == IppJobStates.Processing,
        "processing-stopped" => state == IppJobStates.ProcessingStopped,
        _ => false,
    };

    private IppMessage GetJobAttributes(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppPrinterProfile p, string authority)
    {
        var (job, err) = FindJob(req, maj, min, op, p);
        if (job is null) return err!;
        var requested = Requested(op);
        var r = Response(req, maj, min, IppStatus.SuccessfulOk, null);
        var g = r.AddGroup(IppTag.JobAttributes);
        lock (_gate)
        {
            foreach (var a in FilterJob(JobAttributes(job, authority), requested)) g.Add(a);
        }
        return r;
    }

    private static IEnumerable<IppAttribute> FilterJob(IEnumerable<IppAttribute> all, IReadOnlyCollection<string>? requested)
    {
        if (requested is null || requested.Count == 0 || requested.Contains("all") || requested.Contains("job-description")) return all;
        return all.Where(a => requested.Contains(a.Name));
    }

    private IppMessage CancelJob(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppPrinterProfile p)
    {
        var (job, err) = FindJob(req, maj, min, op, p);
        if (job is null) return err!;
        lock (_gate)
        {
            if (IppJobStates.IsFinal(job.State))
                return Response(req, maj, min, IppStatus.ClientErrorNotPossible, $"Job {job.Id} has already finished");
            Finish(job, IppJobStates.Canceled, "job-canceled-by-user", "Canceled");
        }
        Logger.Instance.Info($"AirPrint: job {job.Id} bị huỷ theo yêu cầu của {job.User}.");
        return Response(req, maj, min, IppStatus.SuccessfulOk, null);
    }

    private IppMessage CancelMyJobs(IppMessage req, byte maj, byte min, IppAttributeGroup op, IppPrinterProfile p, IppRequestInfo info)
    {
        string user = UserName(op);
        int n = 0;
        lock (_gate)
        {
            foreach (var j in _jobs.Where(j => j.Printer.Slug == p.Slug && !IppJobStates.IsFinal(j.State) &&
                                                string.Equals(j.User, user, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                Finish(j, IppJobStates.Canceled, "job-canceled-by-user", "Canceled");
                n++;
            }
        }
        if (n > 0) Logger.Instance.Info($"AirPrint: Cancel-My-Jobs của '{user}' từ {info.ClientIp}: huỷ {n} job.");
        return Response(req, maj, min, IppStatus.SuccessfulOk, null);
    }

    // ------------------------------------------------------------------ thuộc tính job

    private void AddJobRef(IppMessage r, IppJob job, string authority)
    {
        var g = r.AddGroup(IppTag.JobAttributes);
        string printerUri = $"ipp://{authority}{job.Printer.Path}";
        int state; List<string> reasons;
        lock (_gate) { state = job.State; reasons = job.Reasons.ToList(); }
        g.Add(IppAttr.Integer("job-id", job.Id));
        g.Add(IppAttr.Uri("job-uri", $"{printerUri}/{job.Id}"));
        g.Add(IppAttr.Enum("job-state", state));
        g.Add(IppAttr.Keywords("job-state-reasons", reasons));
    }

    private int Secs(DateTimeOffset t) => Math.Max(1, (int)(t - _start).TotalSeconds);

    /// <summary>Gọi trong lock (đọc các trường có thể đổi).</summary>
    private List<IppAttribute> JobAttributes(IppJob j, string authority)
    {
        string printerUri = $"ipp://{authority}{j.Printer.Path}";
        bool done = j.State == IppJobStates.Completed;
        return new List<IppAttribute>
        {
            IppAttr.Integer("job-id", j.Id),
            IppAttr.Uri("job-uri", $"{printerUri}/{j.Id}"),
            IppAttr.Uri("job-printer-uri", printerUri),
            IppAttr.Uri("job-uuid", "urn:uuid:" + j.Uuid.ToString("D")),
            IppAttr.Enum("job-state", j.State),
            IppAttr.Keywords("job-state-reasons", j.Reasons),
            IppAttr.Text("job-state-message", j.Message),
            IppAttr.Name("job-name", j.Name),
            IppAttr.Name("job-originating-user-name", j.User),
            IppAttr.Integer("job-impressions", j.Impressions),
            IppAttr.Integer("job-impressions-completed", done ? j.Impressions : 0),
            IppAttr.Integer("job-media-sheets-completed", done ? j.Impressions : 0),
            IppAttr.Integer("job-k-octets", (int)Math.Min(int.MaxValue, (j.Octets + 1023) / 1024)),
            IppAttr.Integer("number-of-documents", j.HasDocument ? 1 : 0),
            IppAttr.Integer("time-at-creation", Secs(j.Created)),
            j.Processing is { } p1 ? IppAttr.Integer("time-at-processing", Secs(p1)) : IppAttr.NoValue("time-at-processing"),
            j.Completed is { } c1 ? IppAttr.Integer("time-at-completed", Secs(c1)) : IppAttr.NoValue("time-at-completed"),
            IppAttr.Date("date-time-at-creation", j.Created),
            j.Processing is { } p2 ? IppAttr.Date("date-time-at-processing", p2) : IppAttr.NoValue("date-time-at-processing"),
            j.Completed is { } c2 ? IppAttr.Date("date-time-at-completed", c2) : IppAttr.NoValue("date-time-at-completed"),
            IppAttr.Integer("job-printer-up-time", Secs(_clock())),
        };
    }

    public async ValueTask DisposeAsync() => await _queue.DisposeAsync().ConfigureAwait(false);
}

/// <summary>Nhận dạng tài liệu IPP: URF / PWG raster (chỉ cổng IPP) + các định dạng của <see cref="FileSniffer"/>.</summary>
public static class IppSniffer
{
    public static WebFileKind Detect(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 8 && h[..8].SequenceEqual("UNIRAST\0"u8)) return WebFileKind.Urf;
        if (h.Length >= 4 && h[..4].SequenceEqual("RaS2"u8)) return WebFileKind.PwgRaster;
        return FileSniffer.Detect(h);
    }

    /// <summary>Loại tương ứng với MIME khai báo; null nếu không phải loại cụ thể (octet-stream…).</summary>
    public static WebFileKind? KindOf(string mime) => mime.ToLowerInvariant() switch
    {
        IppConstants.Pdf => WebFileKind.Pdf,
        IppConstants.Jpeg => WebFileKind.Jpeg,
        IppConstants.Urf => WebFileKind.Urf,
        IppConstants.PwgRaster => WebFileKind.PwgRaster,
        _ => null,
    };
}
