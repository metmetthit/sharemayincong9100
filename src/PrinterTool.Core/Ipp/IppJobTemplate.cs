namespace PrinterTool.Core.Ipp;

public enum IppSides { OneSided, TwoSidedLongEdge, TwoSidedShortEdge }

/// <summary>Tuỳ chọn in đã kiểm tra (từ nhóm job-attributes của Print-Job / Create-Job).</summary>
public sealed class IppJobOptions
{
    public int Copies { get; set; } = 1;
    public bool Monochrome { get; set; }
    public IppSides Sides { get; set; } = IppSides.OneSided;
    /// <summary>Khổ giấy người dùng chọn (đã khớp với danh sách của máy in); null = mặc định của hàng đợi.</summary>
    public IppMediaSize? Media { get; set; }
    /// <summary>orientation-requested (3..7), 0 = không gửi. Chỉ ghi nhận: trang do điện thoại dựng sẵn đúng hướng nên bố cục tự chọn dọc/ngang theo nội dung.</summary>
    public int Orientation { get; set; }
    public string PrintScaling { get; set; } = "auto";
    public int Quality { get; set; } = IppEnums.QualityNormal;
}

public sealed record IppJobTemplateResult(IppJobOptions Options, IReadOnlyList<IppAttribute> Unsupported);

/// <summary>Kiểm tra thuộc tính job-template của yêu cầu: giá trị hợp lệ → áp dụng; không hỗ trợ → báo trong nhóm unsupported-attributes.</summary>
public static class IppJobTemplate
{
    // Có nhận nhưng không dùng (không làm hỏng việc in; không báo "unsupported").
    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
    {
        "job-priority", "job-hold-until", "job-sheets", "multiple-document-handling", "page-ranges", "output-bin",
        "printer-resolution", "print-content-optimize", "print-rendering-intent", "job-account-id", "job-accounting-user-id",
        "media-source", "media-type", "job-name", "document-name", "job-message-from-client", "job-impressions",
    };

    public static IppJobTemplateResult Validate(IppAttributeGroup? job, IppPrinterProfile p)
    {
        var o = new IppJobOptions();
        var bad = new List<IppAttribute>();
        if (job is null) return new IppJobTemplateResult(o, bad);

        foreach (var a in job.Attributes)
        {
            switch (a.Name)
            {
                case "copies":
                    if (SingleInt(a, IppTag.Integer, out int c) && c is >= 1 and <= IppConstants.MaxCopies) o.Copies = c;
                    else bad.Add(Unsupported(a));
                    break;

                case "sides":
                    if (SingleKeyword(a, out string? sd))
                    {
                        if (sd == "one-sided") o.Sides = IppSides.OneSided;
                        else if (sd == "two-sided-long-edge" && p.Duplex) o.Sides = IppSides.TwoSidedLongEdge;
                        else if (sd == "two-sided-short-edge" && p.Duplex) o.Sides = IppSides.TwoSidedShortEdge;
                        else bad.Add(Unsupported(a));
                    }
                    else bad.Add(Unsupported(a));
                    break;

                case "print-color-mode":
                    if (SingleKeyword(a, out string? cm))
                    {
                        if (cm == "monochrome") o.Monochrome = true;
                        else if (cm == "auto") o.Monochrome = false;
                        else if (cm == "color" && p.Color) o.Monochrome = false;
                        else bad.Add(Unsupported(a));
                    }
                    else bad.Add(Unsupported(a));
                    break;

                case "print-quality":
                    if (SingleInt(a, IppTag.Enum, out int q) && q is >= IppEnums.QualityDraft and <= IppEnums.QualityHigh) o.Quality = q;
                    else bad.Add(Unsupported(a));
                    break;

                case "orientation-requested":
                    if (SingleInt(a, IppTag.Enum, out int ori) && ori is >= IppEnums.OrientationPortrait and <= IppEnums.OrientationNone) o.Orientation = ori;
                    else bad.Add(Unsupported(a));
                    break;

                case "print-scaling":
                    if (SingleKeyword(a, out string? sc) && sc is "auto" or "fit" or "fill" or "none") o.PrintScaling = sc!;
                    else bad.Add(Unsupported(a));
                    break;

                case "number-up":
                    if (!(SingleInt(a, IppTag.Integer, out int nu) && nu == 1)) bad.Add(Unsupported(a));
                    break;

                case "finishings":
                    if (!a.Values.All(v => v.Tag == IppTag.Enum && v.Value is int f && f == IppEnums.FinishingsNone)) bad.Add(Unsupported(a));
                    break;

                case "media":
                    {
                        var m = a.Values.Count == 1 && a.First!.IsString ? MatchMediaName(a.First.AsString, p) : null;
                        if (m is not null) o.Media = m; else bad.Add(Unsupported(a));
                        break;
                    }

                case "media-col":
                    {
                        var col = a.Values.Count == 1 ? a.First!.AsCollection : null;
                        var m = col is null ? null : MatchMediaCol(col, p);
                        if (m is not null) o.Media = m; else bad.Add(Unsupported(a));
                        break;
                    }

                default:
                    if (!Ignored.Contains(a.Name)) bad.Add(Unsupported(a));
                    break;
            }
        }
        return new IppJobTemplateResult(o, bad);
    }

    private static IppAttribute Unsupported(IppAttribute a) => IppAttr.UnsupportedValue(a.Name);

    private static bool SingleInt(IppAttribute a, IppTag tag, out int v)
    {
        v = 0;
        if (a.Values.Count != 1 || a.First!.Tag != tag || a.First.Value is not int i) return false;
        v = i;
        return true;
    }

    private static bool SingleKeyword(IppAttribute a, out string? v)
    {
        v = null;
        if (a.Values.Count != 1 || a.First!.Tag is not (IppTag.Keyword or IppTag.NameWithoutLanguage) || !a.First.IsString) return false;
        v = a.First.AsString;
        return true;
    }

    /// <summary>Tên khổ giấy: khớp chính xác tên trong danh sách, hoặc tên tự mô tả có cùng kích thước (±1 mm).</summary>
    public static IppMediaSize? MatchMediaName(string name, IppPrinterProfile p)
    {
        var exact = p.Media.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var dim = IppMediaNames.ParseSelfDescribing(name);
        if (dim is null) return null;
        var (x, y) = dim.Value;
        if (x > y) (x, y) = (y, x);
        return p.Media.FirstOrDefault(m => m.SameSize(x, y));
    }

    public static IppMediaSize? MatchMediaCol(IppCollection col, IppPrinterProfile p)
    {
        var size = col.Find("media-size")?.First?.AsCollection;
        if (size is null) return null;
        var xa = size.Find("x-dimension")?.First;
        var ya = size.Find("y-dimension")?.First;
        if (xa?.Value is not int x || ya?.Value is not int y) return null;
        if (x > y) (x, y) = (y, x);
        return p.Media.FirstOrDefault(m => m.SameSize(x, y));
    }
}
