using PrinterTool.Core.Drivers;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Native;
using PrinterTool.Core.Printing;

namespace PrinterTool.Tests;

public class InfrastructureTests
{
    [Theory]
    [InlineData("abc", "'abc'")]
    [InlineData("it's", "'it''s'")]
    [InlineData("'", "''''")]
    [InlineData("a'; Remove-Item C:\\ -Recurse; '", "'a''; Remove-Item C:\\ -Recurse; '''")]
    [InlineData("", "''")]
    [InlineData("Canon LBP2900 (Copy 1)", "'Canon LBP2900 (Copy 1)'")]
    [InlineData("curly\u2019quote", "'curly\u2019\u2019quote'")] // PowerShell coi U+2019 là dấu nháy đơn
    [InlineData("$(whoami) `n \"dq\"", "'$(whoami) `n \"dq\"'")] // trong single-quote thì $ ` " vô hại
    public void Quote_EscapesSingleQuotes(string input, string expected) =>
        Assert.Equal(expected, PowerShellRunner.Quote(input));

    [Fact]
    public async Task PowerShell_RoundTripsTrickyStringExactly()
    {
        // Chạy PowerShell thật (chỉ đọc): chuỗi sau khi escape phải ra đúng nguyên văn.
        string tricky = "Máy in 'Canon' \u2019x\u2019 $env:USERNAME `n \"q\" ; & | (1)";
        var r = await PowerShellRunner.RunAsync($"[Console]::Out.Write({PowerShellRunner.Quote(tricky)})", TimeSpan.FromSeconds(60));
        Assert.True(r.Success, r.Combined);
        Assert.Equal(tricky, r.StdOut.TrimEnd('\r', '\n'));
    }

    [Fact]
    public async Task PowerShell_ErrorGivesExitCode1()
    {
        var r = await PowerShellRunner.RunAsync("throw 'boom'", TimeSpan.FromSeconds(60));
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("boom", r.StdErr);
    }

    [Fact]
    public async Task ProcessRunner_ReturnsExitCodeAndOutput()
    {
        var r = await ProcessRunner.RunAsync("cmd.exe", new[] { "/c", "echo hi & exit 7" }, TimeSpan.FromSeconds(30));
        Assert.Equal(7, r.ExitCode);
        Assert.Contains("hi", r.StdOut);
        Assert.False(r.Success);
    }

    [Fact]
    public async Task ProcessRunner_Timeout_KillsProcess()
    {
        var r = await ProcessRunner.RunAsync("cmd.exe", new[] { "/c", "ping -n 30 127.0.0.1 >nul" }, TimeSpan.FromMilliseconds(500));
        Assert.True(r.TimedOut);
        Assert.False(r.Success);
    }

    [Fact]
    public async Task ProcessRunner_MissingFile_ReturnsFailure()
    {
        var r = await ProcessRunner.RunAsync("definitely-not-a-real-exe.exe", "", TimeSpan.FromSeconds(5));
        Assert.False(r.Success);
    }

    [Theory]
    [InlineData("HP LaserJet", "HP LaserJet")]
    [InlineData(@"A\B", @"A\\B")]
    [InlineData("O'Neil", @"O\'Neil")]
    public void Wql_Escape(string input, string expected) => Assert.Equal(expected, Wql.Escape(input));

    [Fact]
    public void DevModeBuffer_SetPaperSize_WritesFieldsAndKeepsDriverExtra()
    {
        var dm = new byte[220 + 16];
        BitConverter.TryWriteBytes(dm.AsSpan(DevModeBuffer.OffsetSize), (ushort)220);
        BitConverter.TryWriteBytes(dm.AsSpan(DevModeBuffer.OffsetDriverExtra), (ushort)16);
        BitConverter.TryWriteBytes(dm.AsSpan(DevModeBuffer.OffsetPaperSize), (short)1);
        DevModeBuffer.SetFields(dm, DevModeBuffer.DM_PAPERLENGTH | DevModeBuffer.DM_PAPERWIDTH | 0x1);
        for (int i = 220; i < dm.Length; i++) dm[i] = 0xAB; // vùng driver extra

        DevModeBuffer.SetPaperSize(dm, DevModeBuffer.DMPAPER_A4, "A4");

        Assert.Equal(9, DevModeBuffer.GetPaperSize(dm));
        Assert.Equal("A4", DevModeBuffer.GetFormName(dm));
        uint f = DevModeBuffer.GetFields(dm);
        Assert.NotEqual(0u, f & DevModeBuffer.DM_PAPERSIZE);
        Assert.NotEqual(0u, f & DevModeBuffer.DM_FORMNAME);
        Assert.Equal(0u, f & (DevModeBuffer.DM_PAPERLENGTH | DevModeBuffer.DM_PAPERWIDTH));
        Assert.NotEqual(0u, f & 0x1); // cờ khác giữ nguyên
        Assert.All(dm.Skip(220), b => Assert.Equal(0xAB, b));
        Assert.Equal(16, DevModeBuffer.GetDriverExtra(dm));
    }

    [Fact]
    public void DevModeBuffer_TooShort_Throws() =>
        Assert.Throws<ArgumentException>(() => DevModeBuffer.SetPaperSize(new byte[50], 9, null));

    [Fact]
    public void DevModeBuffer_FormName_IsTruncatedTo31Chars()
    {
        var dm = new byte[220];
        BitConverter.TryWriteBytes(dm.AsSpan(DevModeBuffer.OffsetSize), (ushort)220);
        DevModeBuffer.SetPaperSize(dm, 9, new string('x', 50));
        Assert.Equal(31, DevModeBuffer.GetFormName(dm).Length);
    }

    [Theory]
    [InlineData(0, true, false, false)]
    [InlineData(3010, true, true, false)]
    [InlineData(259, true, false, true)]
    [InlineData(1, false, false, false)]
    [InlineData(5, false, false, false)]
    public void PnputilExitCodes(int code, bool ok, bool reboot, bool noDevice)
    {
        var r = DriverInstaller.Interpret(code, "Published Name: oem12.inf", false, @"C:\d\x.inf");
        Assert.Equal(ok, r.Success);
        Assert.Equal(reboot, r.RebootRequired);
        Assert.Equal(noDevice, r.NoMatchingDevice);
        Assert.Equal("oem12.inf", r.PublishedName);
    }

    [Fact]
    public void PnputilTimeout_IsFailure() =>
        Assert.False(DriverInstaller.Interpret(-1, "", true, "x.inf").Success);

    [Theory]
    [InlineData("\"USB001\"", new[] { "USB001" })]
    [InlineData("[\"USB001\",\"USB009\"]", new[] { "USB001", "USB009" })]
    [InlineData("[]", new string[0])]
    [InlineData("", new string[0])]
    public void ParseJsonStringList(string json, string[] expected) =>
        Assert.Equal(expected, PrinterOps.ParseJsonStringList(json));

    [Fact]
    public void DecodeBytes_AnsiAndUtf16()
    {
        Assert.Equal("abc", InfParser.DecodeBytes("abc"u8.ToArray()));
        Assert.Equal("abc", InfParser.DecodeBytes(System.Text.Encoding.Unicode.GetBytes("abc")));
    }
}
