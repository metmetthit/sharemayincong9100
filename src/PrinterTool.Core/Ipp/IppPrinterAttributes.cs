using PrinterTool.Core.Server;

namespace PrinterTool.Core.Ipp;

/// <summary>Hằng số của máy in IPP giả lập (D31).</summary>
public static class IppConstants
{
    public const int Port = ServerConstants.IppPort;
    public const string PathPrefix = "/ipp/print/";
    public const string Octet = "application/octet-stream";
    public const string Pdf = "application/pdf";
    public const string Jpeg = "image/jpeg";
    public const string Urf = "image/urf";
    public const string PwgRaster = "image/pwg-raster";

    /// <summary>document-format-supported (octet-stream đứng đầu như CUPS: máy khách gửi "không rõ" thì tự nhận dạng).</summary>
    public static readonly string[] SupportedFormats = { Octet, Pdf, Jpeg, Urf, PwgRaster };

    /// <summary>Giá trị khoá "pdl" của DNS-SD: PWG 5100.14 4.2.3.2 cấm liệt kê application/octet-stream.</summary>
    public static readonly string[] PdlFormats = { Pdf, Jpeg, Urf, PwgRaster };

    public static readonly int[] SupportedOperations =
    {
        (int)IppOperation.PrintJob, (int)IppOperation.ValidateJob, (int)IppOperation.CreateJob, (int)IppOperation.SendDocument,
        (int)IppOperation.CancelJob, (int)IppOperation.GetJobAttributes, (int)IppOperation.GetJobs, (int)IppOperation.GetPrinterAttributes,
        (int)IppOperation.CancelMyJobs, (int)IppOperation.CloseJob, (int)IppOperation.IdentifyPrinter,
    };

    public const int MaxCopies = 99;

    /// <summary>Khoá urf-supported (Apple). DM1 (hai mặt) chỉ khi hàng đợi hỗ trợ duplex.</summary>
    public static string[] UrfSupported(bool duplex)
    {
        var l = new List<string> { "V1.4", "W8", "SRGB24", "CP1", "RS300", "IS1", "MT1-2", "OB10", "PQ4-5" };
        if (duplex) l.Add("DM1");
        return l.ToArray();
    }
}

/// <summary>Trạng thái động của máy in dùng khi dựng thuộc tính.</summary>
public sealed record IppPrinterState(int State, int QueuedJobs, int UpTimeSeconds, DateTimeOffset Now, DateTimeOffset StateChanged, string StateMessage);

/// <summary>
/// Dựng tập thuộc tính máy in (Get-Printer-Attributes) theo PWG 5100.14 (IPP Everywhere) + Apple AirPrint:
/// mỗi mục kèm cờ "job-template" để lọc theo nhóm requested-attributes.
/// </summary>
public static class IppPrinterAttributes
{
    public sealed record Entry(IppAttribute Attr, bool JobTemplate);

    public static List<Entry> Build(IppPrinterProfile p, string authority, IppPrinterState st)
    {
        var l = new List<Entry>();
        void Desc(IppAttribute a) => l.Add(new Entry(a, false));
        void Tpl(IppAttribute a) => l.Add(new Entry(a, true));

        string uri = $"ipp://{authority}{p.Path}";
        string more = $"http://{authority}{p.Path}";

        Desc(IppAttr.Uri("printer-uri-supported", uri));
        Desc(IppAttr.Keyword("uri-security-supported", "none"));
        Desc(IppAttr.Keyword("uri-authentication-supported", "none"));
        Desc(IppAttr.Name("printer-name", p.DisplayName));
        Desc(IppAttr.Text("printer-info", p.DisplayName));
        Desc(IppAttr.Text("printer-make-and-model", p.DriverName));
        Desc(IppAttr.Text("printer-location", p.Location));
        Desc(IppAttr.Name("printer-dns-sd-name", p.DisplayName));
        Desc(IppAttr.Uri("printer-more-info", more));
        Desc(IppAttr.Uri("printer-uuid", p.UuidUrn));
        Desc(IppAttr.Keyword("printer-kind", "document", "photo"));

        Desc(IppAttr.Enum("printer-state", st.State));
        Desc(IppAttr.Keyword("printer-state-reasons", "none"));
        Desc(IppAttr.Text("printer-state-message", st.StateMessage));
        Desc(IppAttr.Boolean("printer-is-accepting-jobs", true));
        Desc(IppAttr.Integer("queued-job-count", st.QueuedJobs));
        Desc(IppAttr.Integer("printer-up-time", st.UpTimeSeconds));
        Desc(IppAttr.Date("printer-current-time", st.Now));
        Desc(IppAttr.Integer("printer-state-change-time", 1));
        Desc(IppAttr.Date("printer-state-change-date-time", st.StateChanged));
        Desc(IppAttr.Integer("printer-config-change-time", 1));
        Desc(IppAttr.Date("printer-config-change-date-time", st.StateChanged));

        Desc(IppAttr.Keyword("ipp-versions-supported", "1.1", "2.0"));
        Desc(IppAttr.Keyword("ipp-features-supported", "ipp-everywhere"));
        Desc(IppAttr.Enum("operations-supported", IppConstants.SupportedOperations));
        Desc(IppAttr.Charset("charset-configured", "utf-8"));
        Desc(IppAttr.Charset("charset-supported", "utf-8"));
        Desc(IppAttr.Language("natural-language-configured", "en"));
        Desc(IppAttr.Language("generated-natural-language-supported", "en"));
        Desc(IppAttr.Keyword("compression-supported", "none"));
        Desc(IppAttr.Boolean("multiple-document-jobs-supported", false));
        Desc(IppAttr.Integer("multiple-operation-time-out", 120));
        Desc(IppAttr.Integer("multiple-operation-timeout", 120));
        Desc(IppAttr.Keyword("multiple-operation-timeout-action", "abort-job"));
        Desc(IppAttr.Boolean("job-ids-supported", true));
        Desc(IppAttr.Keyword("which-jobs-supported", "completed", "not-completed", "aborted", "all", "canceled", "pending", "pending-held", "processing", "processing-stopped"));
        Desc(IppAttr.Boolean("preferred-attributes-supported", false));
        Desc(IppAttr.Boolean("job-preferred-attributes-supported", false));
        Desc(IppAttr.Keyword("printer-get-attributes-supported", "document-format"));
        Desc(IppAttr.Keyword("identify-actions-default", "sound"));
        Desc(IppAttr.Keyword("identify-actions-supported", "sound"));
        Desc(IppAttr.Keyword("job-creation-attributes-supported",
            "copies", "ipp-attribute-fidelity", "job-name", "media", "media-col", "orientation-requested",
            "print-color-mode", "print-quality", "print-scaling", "printer-resolution", "sides"));
        Desc(IppAttr.Keyword("pdf-versions-supported", "adobe-1.3", "adobe-1.4", "adobe-1.5", "adobe-1.6", "iso-32000-1_2008"));
        Desc(IppAttr.Boolean("page-ranges-supported", false));
        Desc(IppAttr.Boolean("color-supported", p.Color));
        Desc(IppAttr.Integer("pages-per-minute", 20));
        if (p.Color) Desc(IppAttr.Integer("pages-per-minute-color", 20));
        Desc(IppAttr.Text("printer-device-id", DeviceId(p.DriverName)));

        // Định dạng tài liệu
        Desc(IppAttr.Mime("document-format-default", IppConstants.Octet));
        Desc(IppAttr.Mime("document-format-supported", IppConstants.SupportedFormats));
        Desc(IppAttr.Keyword("urf-supported", IppConstants.UrfSupported(p.Duplex)));
        Desc(IppAttr.Resolution("pwg-raster-document-resolution-supported", 300, 300));
        Desc(IppAttr.Keyword("pwg-raster-document-sheet-back", "normal"));
        Desc(IppAttr.Keyword("pwg-raster-document-type-supported", "srgb_8", "sgray_8"));

        // Giấy
        string defName = p.DefaultMedia.Name;
        Tpl(IppAttr.Keyword("media-default", defName));
        Desc(IppAttr.Keywords("media-supported", p.Media.Select(m => m.Name)));
        Desc(IppAttr.Keyword("media-ready", defName));
        Tpl(IppAttr.Collection("media-col-default", MediaCol(p, p.DefaultMedia)));
        Desc(IppAttr.Collections("media-col-ready", new[] { MediaCol(p, p.DefaultMedia) }));
        Desc(IppAttr.Collections("media-col-database", p.Media.Select(m => MediaCol(p, m))));
        Tpl(IppAttr.Keyword("media-col-supported",
            "media-bottom-margin", "media-left-margin", "media-right-margin", "media-size", "media-source", "media-top-margin", "media-type"));
        Tpl(IppAttr.Collections("media-size-supported", p.Media.Select(m => SizeCol(m))));
        Tpl(IppAttr.Integer("media-bottom-margin-supported", p.MarginHundredthsMm));
        Tpl(IppAttr.Integer("media-left-margin-supported", p.MarginHundredthsMm));
        Tpl(IppAttr.Integer("media-right-margin-supported", p.MarginHundredthsMm));
        Tpl(IppAttr.Integer("media-top-margin-supported", p.MarginHundredthsMm));
        Tpl(IppAttr.Keyword("media-source-supported", "auto"));
        Tpl(IppAttr.Keyword("media-type-supported", "stationery"));
        Tpl(IppAttr.Keyword("output-bin-default", "face-down"));
        Tpl(IppAttr.Keyword("output-bin-supported", "face-down"));

        // Job template
        Tpl(IppAttr.Integer("copies-default", 1));
        Tpl(IppAttr.Range("copies-supported", 1, IppConstants.MaxCopies));
        Tpl(IppAttr.Enum("finishings-default", IppEnums.FinishingsNone));
        Tpl(IppAttr.Enum("finishings-supported", IppEnums.FinishingsNone));
        Tpl(IppAttr.Enum("orientation-requested-default", IppEnums.OrientationPortrait));
        Tpl(IppAttr.Enum("orientation-requested-supported",
            IppEnums.OrientationPortrait, IppEnums.OrientationLandscape, IppEnums.OrientationReverseLandscape, IppEnums.OrientationReversePortrait));
        Tpl(IppAttr.Keyword("print-color-mode-default", "auto"));
        Tpl(IppAttr.Keywords("print-color-mode-supported", ColorModes(p.Color)));
        Tpl(IppAttr.Enum("print-quality-default", IppEnums.QualityNormal));
        Tpl(IppAttr.Enum("print-quality-supported", IppEnums.QualityNormal, IppEnums.QualityHigh));
        Tpl(IppAttr.Keyword("print-scaling-default", "auto"));
        Tpl(IppAttr.Keyword("print-scaling-supported", "auto", "fit", "fill", "none"));
        Tpl(IppAttr.Resolution("printer-resolution-default", 300, 300));
        Tpl(IppAttr.Resolution("printer-resolution-supported", 300, 300));
        Tpl(IppAttr.Keyword("sides-default", "one-sided"));
        Tpl(IppAttr.Keywords("sides-supported", Sides(p.Duplex)));
        return l;
    }

    public static string[] ColorModes(bool color) => color ? new[] { "monochrome", "auto", "color" } : new[] { "monochrome", "auto" };

    public static string[] Sides(bool duplex) => duplex ? new[] { "one-sided", "two-sided-long-edge", "two-sided-short-edge" } : new[] { "one-sided" };

    public static IppCollection SizeCol(IppMediaSize m) =>
        new IppCollection().Add(IppAttr.Integer("x-dimension", m.X)).Add(IppAttr.Integer("y-dimension", m.Y));

    public static IppCollection MediaCol(IppPrinterProfile p, IppMediaSize m) =>
        new IppCollection()
            .Add(IppAttr.Integer("media-bottom-margin", p.MarginHundredthsMm))
            .Add(IppAttr.Integer("media-left-margin", p.MarginHundredthsMm))
            .Add(IppAttr.Integer("media-right-margin", p.MarginHundredthsMm))
            .Add(IppAttr.Collection("media-size", SizeCol(m)))
            .Add(IppAttr.Keyword("media-source", "auto"))
            .Add(IppAttr.Integer("media-top-margin", p.MarginHundredthsMm))
            .Add(IppAttr.Keyword("media-type", "stationery"));

    /// <summary>IEEE 1284 Device ID: MFG/MDL/CMD (PWG 5100.14 5.3.6). Ký tự ':' ';' bị bỏ khỏi giá trị.</summary>
    public static string DeviceId(string driverName)
    {
        string d = new string((driverName ?? "").Where(c => c != ':' && c != ';' && !char.IsControl(c)).ToArray()).Trim();
        if (d.Length == 0) d = "PrinterTool Printer";
        int sp = d.IndexOf(' ');
        string mfg = sp > 0 ? d[..sp] : "Generic";
        string mdl = sp > 0 ? d[(sp + 1)..].Trim() : d;
        if (mdl.Length == 0) mdl = d;
        return IppText.Truncate($"MFG:{mfg};MDL:{mdl};CMD:PDF,URF,PWGRaster,JPEG;", 1023);
    }

    /// <summary>
    /// Lọc theo requested-attributes: tên thuộc tính, hoặc nhóm "all" / "job-template" / "printer-description".
    /// null hoặc rỗng = tất cả.
    /// </summary>
    public static IEnumerable<IppAttribute> Filter(IEnumerable<Entry> entries, IReadOnlyCollection<string>? requested)
    {
        if (requested is null || requested.Count == 0 || requested.Contains("all")) return entries.Select(e => e.Attr);
        bool tpl = requested.Contains("job-template"), desc = requested.Contains("printer-description");
        return entries.Where(e => requested.Contains(e.Attr.Name) || (tpl && e.JobTemplate) || (desc && !e.JobTemplate)).Select(e => e.Attr);
    }
}
