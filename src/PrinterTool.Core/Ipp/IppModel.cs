using System.Text;

namespace PrinterTool.Core.Ipp;

/// <summary>Value-tag và delimiter-tag của IPP (RFC 8010 mục 3.5).</summary>
public enum IppTag : byte
{
    OperationAttributes = 0x01,
    JobAttributes = 0x02,
    EndOfAttributes = 0x03,
    PrinterAttributes = 0x04,
    UnsupportedAttributes = 0x05,

    Unsupported = 0x10,
    Unknown = 0x12,
    NoValue = 0x13,
    NotSettable = 0x15,
    DeleteAttribute = 0x16,
    AdminDefine = 0x17,

    Integer = 0x21,
    Boolean = 0x22,
    Enum = 0x23,

    OctetString = 0x30,
    DateTime = 0x31,
    Resolution = 0x32,
    RangeOfInteger = 0x33,
    BegCollection = 0x34,
    TextWithLanguage = 0x35,
    NameWithLanguage = 0x36,
    EndCollection = 0x37,

    TextWithoutLanguage = 0x41,
    NameWithoutLanguage = 0x42,
    Keyword = 0x44,
    Uri = 0x45,
    UriScheme = 0x46,
    Charset = 0x47,
    NaturalLanguage = 0x48,
    MimeMediaType = 0x49,
    MemberAttrName = 0x4A,
}

/// <summary>Mã thao tác IPP (RFC 8011 + PWG 5100.11/5100.13).</summary>
public enum IppOperation : ushort
{
    PrintJob = 0x0002,
    PrintUri = 0x0003,
    ValidateJob = 0x0004,
    CreateJob = 0x0005,
    SendDocument = 0x0006,
    SendUri = 0x0007,
    CancelJob = 0x0008,
    GetJobAttributes = 0x0009,
    GetJobs = 0x000A,
    GetPrinterAttributes = 0x000B,
    CancelMyJobs = 0x0039,
    CloseJob = 0x003B,
    IdentifyPrinter = 0x003C,
}

/// <summary>Mã trạng thái IPP (RFC 8011 phụ lục B.1).</summary>
public enum IppStatus : ushort
{
    SuccessfulOk = 0x0000,
    SuccessfulOkIgnoredOrSubstitutedAttributes = 0x0001,
    SuccessfulOkConflictingAttributes = 0x0002,
    ClientErrorBadRequest = 0x0400,
    ClientErrorForbidden = 0x0401,
    ClientErrorNotAuthenticated = 0x0402,
    ClientErrorNotAuthorized = 0x0403,
    ClientErrorNotPossible = 0x0404,
    ClientErrorTimeout = 0x0405,
    ClientErrorNotFound = 0x0406,
    ClientErrorGone = 0x0407,
    ClientErrorRequestEntityTooLarge = 0x0408,
    ClientErrorRequestValueTooLong = 0x0409,
    ClientErrorDocumentFormatNotSupported = 0x040A,
    ClientErrorAttributesOrValuesNotSupported = 0x040B,
    ClientErrorUriSchemeNotSupported = 0x040C,
    ClientErrorCharsetNotSupported = 0x040D,
    ClientErrorConflictingAttributes = 0x040E,
    ClientErrorCompressionNotSupported = 0x040F,
    ClientErrorCompressionError = 0x0410,
    ClientErrorDocumentFormatError = 0x0411,
    ClientErrorDocumentAccessError = 0x0412,
    ServerErrorInternalError = 0x0500,
    ServerErrorOperationNotSupported = 0x0501,
    ServerErrorServiceUnavailable = 0x0502,
    ServerErrorVersionNotSupported = 0x0503,
    ServerErrorDeviceError = 0x0504,
    ServerErrorTemporaryError = 0x0505,
    ServerErrorNotAcceptingJobs = 0x0506,
    ServerErrorBusy = 0x0507,
    ServerErrorJobCanceled = 0x0508,
    ServerErrorMultipleDocumentJobsNotSupported = 0x0509,
}

/// <summary>Giá trị enum job-state (RFC 8011 mục 5.3.7).</summary>
public static class IppJobStates
{
    public const int Pending = 3, PendingHeld = 4, Processing = 5, ProcessingStopped = 6, Canceled = 7, Aborted = 8, Completed = 9;
    public static bool IsFinal(int s) => s is Canceled or Aborted or Completed;
}

/// <summary>Số nguyên của các enum IPP hay dùng.</summary>
public static class IppEnums
{
    public const int PrinterIdle = 3, PrinterProcessing = 4, PrinterStopped = 5;
    public const int OrientationPortrait = 3, OrientationLandscape = 4, OrientationReverseLandscape = 5, OrientationReversePortrait = 6, OrientationNone = 7;
    public const int QualityDraft = 3, QualityNormal = 4, QualityHigh = 5;
    public const int FinishingsNone = 3;
    public const sbyte ResolutionDpi = 3, ResolutionDpcm = 4;
}

public readonly record struct IppRange(int Lower, int Upper);

public readonly record struct IppResolution(int CrossFeed, int Feed, sbyte Units);

public sealed record IppLangText(string Language, string Text);

/// <summary>Collection IPP (RFC 8010 3.1.6): danh sách thuộc tính thành viên.</summary>
public sealed class IppCollection
{
    public List<IppAttribute> Members { get; } = new();

    public IppCollection Add(IppAttribute a) { Members.Add(a); return this; }

    public IppAttribute? Find(string name) => Members.FirstOrDefault(m => m.Name == name);
}

/// <summary>Một giá trị IPP có kiểu (tag). Value: int | bool | string | byte[] | IppRange | IppResolution | DateTimeOffset | IppLangText | IppCollection | null (out-of-band).</summary>
public sealed class IppValue
{
    public IppTag Tag { get; }
    public object? Value { get; }

    public IppValue(IppTag tag, object? value) { Tag = tag; Value = value; }

    public int AsInt => Value is int i ? i : throw new InvalidCastException($"Giá trị tag 0x{(byte)Tag:X2} không phải số nguyên.");
    public bool AsBool => Value is bool b ? b : throw new InvalidCastException("Không phải boolean.");

    /// <summary>Chuỗi của mọi kiểu chuỗi (text/name/keyword/uri/...), kể cả *WithLanguage (lấy phần text).</summary>
    public string AsString => Value switch
    {
        string s => s,
        IppLangText l => l.Text,
        _ => throw new InvalidCastException($"Giá trị tag 0x{(byte)Tag:X2} không phải chuỗi."),
    };

    public bool IsString => Value is string or IppLangText;
    public bool IsOutOfBand => (byte)Tag is >= 0x10 and <= 0x1F;
    public IppCollection? AsCollection => Value as IppCollection;

    public override string ToString() => Value switch
    {
        null => $"<{Tag}>",
        IppCollection c => "{" + string.Join(", ", c.Members.Select(m => m.ToString())) + "}",
        _ => Value.ToString() ?? "",
    };
}

/// <summary>Thuộc tính IPP: tên + 1 hay nhiều giá trị (1setOf).</summary>
public sealed class IppAttribute
{
    public string Name { get; }
    public List<IppValue> Values { get; } = new();

    public IppAttribute(string name, params IppValue[] values) { Name = name; Values.AddRange(values); }
    public IppAttribute(string name, IEnumerable<IppValue> values) { Name = name; Values.AddRange(values); }

    public IppTag Tag => Values.Count > 0 ? Values[0].Tag : IppTag.NoValue;
    public IppValue? First => Values.Count > 0 ? Values[0] : null;

    public IEnumerable<string> Strings => Values.Where(v => v.IsString).Select(v => v.AsString);

    public override string ToString() => $"{Name}={string.Join(",", Values.Select(v => v.ToString()))}";
}

public sealed class IppAttributeGroup
{
    public IppTag Tag { get; }
    public List<IppAttribute> Attributes { get; } = new();

    public IppAttributeGroup(IppTag tag) { Tag = tag; }

    public IppAttribute? Find(string name)
    {
        foreach (var a in Attributes) if (a.Name == name) return a;
        return null;
    }

    public IppAttributeGroup Add(IppAttribute a) { Attributes.Add(a); return this; }
}

/// <summary>Thông điệp IPP (yêu cầu hoặc phản hồi). Code = operation-id (yêu cầu) / status-code (phản hồi).</summary>
public sealed class IppMessage
{
    public byte Major { get; set; } = 2;
    public byte Minor { get; set; } = 0;
    public ushort Code { get; set; }
    public int RequestId { get; set; }
    public List<IppAttributeGroup> Groups { get; } = new();

    public IppOperation Operation => (IppOperation)Code;
    public IppStatus Status => (IppStatus)Code;

    public IppAttributeGroup AddGroup(IppTag tag)
    {
        var g = new IppAttributeGroup(tag);
        Groups.Add(g);
        return g;
    }

    /// <summary>Nhóm đầu tiên có tag này (hoặc null).</summary>
    public IppAttributeGroup? Group(IppTag tag) => Groups.FirstOrDefault(g => g.Tag == tag);

    public IppAttribute? Find(IppTag group, string name) => Group(group)?.Find(name);

    public string? GetString(IppTag group, string name) => Find(group, name) is { First: { IsString: true } v } ? v.AsString : null;
}

/// <summary>Hàm dựng thuộc tính ngắn gọn (không đặt tên class "Ipp" để khỏi trùng namespace).</summary>
public static class IppAttr
{
    public static IppAttribute Integer(string name, params int[] v) => new(name, v.Select(x => new IppValue(IppTag.Integer, x)));
    public static IppAttribute Enum(string name, params int[] v) => new(name, v.Select(x => new IppValue(IppTag.Enum, x)));
    public static IppAttribute Boolean(string name, bool v) => new(name, new IppValue(IppTag.Boolean, v));
    public static IppAttribute Keyword(string name, params string[] v) => new(name, v.Select(x => new IppValue(IppTag.Keyword, x)));
    public static IppAttribute Keywords(string name, IEnumerable<string> v) => new(name, v.Select(x => new IppValue(IppTag.Keyword, x)));
    public static IppAttribute Text(string name, string v) => new(name, new IppValue(IppTag.TextWithoutLanguage, IppText.Truncate(v, 1023)));
    public static IppAttribute Name(string name, string v) => new(name, new IppValue(IppTag.NameWithoutLanguage, IppText.Truncate(v, 255)));
    public static IppAttribute Uri(string name, params string[] v) => new(name, v.Select(x => new IppValue(IppTag.Uri, x)));
    public static IppAttribute UriScheme(string name, params string[] v) => new(name, v.Select(x => new IppValue(IppTag.UriScheme, x)));
    public static IppAttribute Charset(string name, params string[] v) => new(name, v.Select(x => new IppValue(IppTag.Charset, x)));
    public static IppAttribute Language(string name, params string[] v) => new(name, v.Select(x => new IppValue(IppTag.NaturalLanguage, x)));
    public static IppAttribute Mime(string name, params string[] v) => new(name, v.Select(x => new IppValue(IppTag.MimeMediaType, x)));
    public static IppAttribute Range(string name, int lo, int hi) => new(name, new IppValue(IppTag.RangeOfInteger, new IppRange(lo, hi)));
    public static IppAttribute Resolution(string name, int x, int y, sbyte units = IppEnums.ResolutionDpi) =>
        new(name, new IppValue(IppTag.Resolution, new IppResolution(x, y, units)));
    public static IppAttribute Date(string name, DateTimeOffset v) => new(name, new IppValue(IppTag.DateTime, v));
    public static IppAttribute Octets(string name, byte[] v) => new(name, new IppValue(IppTag.OctetString, v));
    public static IppAttribute Collections(string name, IEnumerable<IppCollection> v) => new(name, v.Select(x => new IppValue(IppTag.BegCollection, x)));
    public static IppAttribute Collection(string name, IppCollection v) => new(name, new IppValue(IppTag.BegCollection, v));
    public static IppAttribute NoValue(string name) => new(name, new IppValue(IppTag.NoValue, null));
    public static IppAttribute UnsupportedValue(string name) => new(name, new IppValue(IppTag.Unsupported, null));
}

/// <summary>Cắt chuỗi theo số BYTE UTF-8 tại ranh giới ký tự (không cắt giữa ký tự/surrogate).</summary>
public static class IppText
{
    public static string Truncate(string s, int maxBytes)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (Encoding.UTF8.GetByteCount(s) <= maxBytes) return s;
        var sb = new StringBuilder();
        int bytes = 0;
        for (int i = 0; i < s.Length; i++)
        {
            int len = char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? 2 : 1;
            string piece = s.Substring(i, len);
            int b = Encoding.UTF8.GetByteCount(piece);
            if (bytes + b > maxBytes) break;
            sb.Append(piece);
            bytes += b;
            i += len - 1;
        }
        return sb.ToString();
    }
}
