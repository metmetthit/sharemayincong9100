using System.Net;
using PrinterTool.Core.Ipp;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Tests;

/// <summary>Tiện ích dựng máy in / yêu cầu IPP cho các test (không đụng máy in thật).</summary>
internal static class IppTestKit
{
    public static readonly byte[] Jpeg = MakeJpeg();
    public static readonly byte[] Pdf = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");

    private static byte[] MakeJpeg()
    {
        var b = new byte[600];
        b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0;
        return b;
    }

    public static PrinterCaps Caps(bool color = true, bool duplex = false, params (short Id, string Name, double W, double H)[] sizes)
    {
        if (sizes.Length == 0)
            sizes = new (short, string, double, double)[] { (9, "A4", 210, 297), (1, "Letter", 215.9, 279.4), (8, "A3", 297, 420) };
        return new PrinterCaps("HP LaserJet M15w", color, duplex,
            sizes.Select(s => new PaperSizeInfo(s.Id, s.Name, s.W, s.H)).ToList(), 9, 4.2);
    }

    public static IReadOnlyList<IppPrinterProfile> Profiles(params (string Name, PrinterCaps Caps)[] printers)
    {
        var entries = printers.Select((p, i) => new ServerEntry { PrinterName = p.Name, Port = 9100 + i, Enabled = true }).ToList();
        var map = printers.ToDictionary(p => p.Name, p => p.Caps);
        return IppProfileBuilder.Build(entries, n => map[n], "KETOAN-PC");
    }

    public static IReadOnlyList<IppPrinterProfile> OneProfile(bool color = true, bool duplex = false, string name = "HP LaserJet M15w") =>
        Profiles((name, Caps(color, duplex)));

    public static string Uri(IppPrinterProfile p, string authority = "192.168.1.5:631") => $"ipp://{authority}{p.Path}";

    public static IppMessage Request(IppOperation op, string? printerUri, Action<IppAttributeGroup>? opAttrs = null, Action<IppAttributeGroup>? jobAttrs = null,
        int requestId = 1, byte major = 2, byte minor = 0)
    {
        var m = new IppMessage { Major = major, Minor = minor, Code = (ushort)op, RequestId = requestId };
        var g = m.AddGroup(IppTag.OperationAttributes);
        g.Add(IppAttr.Charset("attributes-charset", "utf-8"));
        g.Add(IppAttr.Language("attributes-natural-language", "en"));
        if (printerUri is not null) g.Add(IppAttr.Uri("printer-uri", printerUri));
        opAttrs?.Invoke(g);
        if (jobAttrs is not null) jobAttrs(m.AddGroup(IppTag.JobAttributes));
        return m;
    }

    public static IppRequestInfo Info(string path = "/ipp/print/x", string host = "192.168.1.5:631") =>
        new("192.168.1.77", host, IPAddress.Parse("192.168.1.5"), path);

    /// <summary>Gửi qua mã hoá + giải mã thật (kiểm tra luôn đường encode/decode của phản hồi).</summary>
    public static async Task<IppMessage> CallAsync(IppEngine e, IppMessage req, byte[]? body = null, IppRequestInfo? info = null)
    {
        var wire = IppCodec.Decode(IppCodec.Encode(req));
        Assert.Equal(IppDecodeStatus.Ok, wire.Status);
        var resp = await e.HandleAsync(wire.Message!, new MemoryStream(body ?? Array.Empty<byte>()), info ?? Info(), CancellationToken.None);
        var back = IppCodec.Decode(IppCodec.Encode(resp));
        Assert.Equal(IppDecodeStatus.Ok, back.Status);
        return back.Message!;
    }

    public static IppAttribute? Attr(IppMessage m, IppTag group, string name) => m.Find(group, name);

    public static List<IppAttribute> JobGroups(IppMessage m) => m.Groups.Where(g => g.Tag == IppTag.JobAttributes).SelectMany(g => g.Attributes).ToList();

    public sealed class EngineFixture : IAsyncDisposable
    {
        public readonly FakeProcessor Processor = new();
        public readonly string TempDir = Path.Combine(Path.GetTempPath(), "ptipp-" + Guid.NewGuid().ToString("N"));
        public IReadOnlyList<IppPrinterProfile> Profiles;
        public DateTimeOffset Now = new(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);
        public IppEngine Engine { get; }
        public IppPrinterProfile P => Profiles[0];

        public EngineFixture(IReadOnlyList<IppPrinterProfile>? profiles = null, Action<IppEngineOptions>? tweak = null)
        {
            TestSupport.Init();
            Profiles = profiles ?? OneProfile();
            var o = new IppEngineOptions
            {
                GetProfiles = () => Profiles, Processor = Processor, TempDirectory = TempDir, Clock = () => Now,
            };
            tweak?.Invoke(o);
            Engine = new IppEngine(o);
        }

        public Task<IppMessage> PrintJobAsync(byte[]? doc = null, Action<IppAttributeGroup>? opAttrs = null, Action<IppAttributeGroup>? jobAttrs = null) =>
            CallAsync(Engine, Request(IppOperation.PrintJob, Uri(P), opAttrs, jobAttrs), doc ?? Jpeg, Info(P.Path));

        public async Task<bool> WaitStateAsync(int jobId, int state, int ms = 5000) =>
            await TestSupport.WaitUntilAsync(() => Engine.GetJobState(jobId) == state, ms);

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch (IOException) { }
        }
    }
}
