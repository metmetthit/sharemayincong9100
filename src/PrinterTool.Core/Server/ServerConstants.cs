namespace PrinterTool.Core.Server;

/// <summary>Hằng số dùng chung của Module B (máy chủ) và C (máy trạm).</summary>
public static class ServerConstants
{
    public const string ServiceName = "PrinterToolRawServer";
    public const string ServiceDisplayName = "PrinterTool - Phat may in IP 9100";
    public const string ServiceDescription = "PrinterTool: phat may in USB thanh may in mang IP (RAW TCP 9100+), cong thong tin 9180, tim may chu UDP 9181.";
    public const int DefaultRawPort = 9100;
    public const int InfoPort = 9180;
    public const int DiscoveryPort = 9181;
    /// <summary>Cổng web "In qua QR" từ điện thoại/laptop (D30). Mặc định tắt (webprint.json).</summary>
    public const int WebPrintPort = 9190;
    /// <summary>Cổng IPP chuẩn (AirPrint / Mopria / IPP Everywhere, D31). Mặc định tắt (airprint.json).</summary>
    public const int IppPort = 631;
    /// <summary>Cổng mDNS (UDP) dùng để quảng bá máy in (DNS-SD).</summary>
    public const int MdnsPort = 5353;
    public const int SnmpPort = 161;
    public const string InstallFolderName = "PrinterTool";
    public const string InstalledExeName = "PrinterTool.exe";
    public const string ServiceArgument = "--service";
    public const string CliArgument = "--cli";
}
