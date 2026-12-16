using System.Text;
using PrinterTool.Core.Drivers;

namespace PrinterTool.Tests;

public class InfParserTests
{
    // INF mẫu: decoration NTamd64 / NTx86 / NTamd64.6.0, dòng nối '\', comment, tên quoted + %strkey%.
    internal const string SampleInf = @"
; Sample printer INF
[Version]
Signature=""$Windows NT$""
Class=Printer

[Manufacturer]
%Canon% = CANON, NTamd64, NTx86.5.1 ; two decorations
""Acme Corp"" = ACME, NTamd64.6.0
%Generic% = GENERIC

[CANON.NTamd64]
%LBP2900% = LBP2900_Install, USBPRINT\CanonLBP2900287A, \
    CanonLBP2900287A   ; continuation with comment
""Canon ""Quoted"" Model"" = Quoted_Install, USBPRINT\CanonQuoted;not-a-comment-in-id
%Missing% = Missing_Install, USBPRINT\CanonMissing

[CANON.NTx86.5.1]
%LBP2900% = LBP2900_Install_x86, USBPRINT\CanonLBP2900287A

[ACME.NTamd64.6.0]
%Acme1% = Acme_Install, USBPRINT\AcmeP100, USB\VID_1234&PID_5678

[GENERIC]
%Gen% = Gen_Install, USBPRINT\GenericOne

; Chu y: section khong duoc liet ke trong [Manufacturer]
[CANON.NTarm64]
%LBP2900% = Arm_Install, USBPRINT\CanonArm

[Strings]
Canon = ""Canon Inc.""
Generic = ""Generic""
LBP2900 = ""Canon LBP2900""
Acme1 = ""Acme P100 ; Series""
Gen = ""Generic Printer""
";

    [Fact]
    public void ParseText_ReadsModelsWithDecorationsAndStrings()
    {
        var models = InfParser.ParseText(SampleInf, "x.inf");

        var canon64 = models.Where(m => m.Architecture == "amd64" && m.SectionName == "CANON.NTamd64").ToList();
        Assert.Equal(3, canon64.Count);

        var lbp = canon64.Single(m => m.ModelName == "Canon LBP2900");
        Assert.Equal("LBP2900_Install", lbp.InstallSection);
        // dòng nối '\' + comment sau đó vẫn cho đủ 2 hardware ID
        Assert.Equal(new[] { @"USBPRINT\CanonLBP2900287A", "CanonLBP2900287A" }, lbp.HardwareIds);
        Assert.Equal("Canon Inc.", lbp.Manufacturer);
        Assert.Equal("x.inf", lbp.InfPath);
    }

    [Fact]
    public void ParseText_NtX86WithVersionIsX86()
    {
        var models = InfParser.ParseText(SampleInf);
        var x86 = Assert.Single(models, m => m.Architecture == "x86");
        Assert.Equal("LBP2900_Install_x86", x86.InstallSection);
    }

    [Fact]
    public void ParseText_VersionedDecorationIsAmd64()
    {
        var models = InfParser.ParseText(SampleInf);
        var acme = Assert.Single(models, m => m.SectionName == "ACME.NTamd64.6.0");
        Assert.Equal("amd64", acme.Architecture);
        Assert.Equal("Acme P100 ; Series", acme.ModelName); // ';' trong dấu nháy không phải comment
        Assert.Contains("USB\\VID_1234&PID_5678", acme.HardwareIds);
    }

    [Fact]
    public void ParseText_UndecoratedSectionIsAny()
    {
        var models = InfParser.ParseText(SampleInf);
        var gen = Assert.Single(models, m => m.SectionName == "GENERIC");
        Assert.Equal("any", gen.Architecture);
        Assert.True(gen.MatchesArchitecture("amd64"));
        Assert.True(gen.MatchesArchitecture("x86"));
    }

    [Fact]
    public void ParseText_QuotedModelNameWithEscapedQuotes()
    {
        var models = InfParser.ParseText(SampleInf);
        var q = Assert.Single(models, m => m.InstallSection == "Quoted_Install");
        Assert.Equal("Canon \"Quoted\" Model", q.ModelName);
        // ';' ngoài dấu nháy là comment → Hardware ID bị cắt tại đó
        Assert.Equal(new[] { @"USBPRINT\CanonQuoted" }, q.HardwareIds);
    }

    [Fact]
    public void ParseText_UnresolvedTokenFallsBackToRawToken()
    {
        var models = InfParser.ParseText(SampleInf);
        var missing = Assert.Single(models, m => m.InstallSection == "Missing_Install");
        Assert.Equal("%Missing%", missing.ModelName);
    }

    [Fact]
    public void ParseText_SectionNotListedInManufacturerIsIgnored()
    {
        var models = InfParser.ParseText(SampleInf);
        Assert.DoesNotContain(models, m => m.Architecture == "arm64");
    }

    [Fact]
    public void ParseText_SectionNamesAreCaseInsensitive()
    {
        const string inf = "[manufacturer]\n%m%=dev,ntamd64\n[DEV.NTAMD64]\n%d%=inst,USBPRINT\\Foo\n[STRINGS]\nm=\"M\"\nd=\"Dev 1\"\n";
        var models = InfParser.ParseText(inf);
        var m = Assert.Single(models);
        Assert.Equal("Dev 1", m.ModelName);
        Assert.Equal("amd64", m.Architecture);
        Assert.Equal("M", m.Manufacturer);
    }

    [Fact]
    public void ParseText_ModelLineWithoutHardwareIdIsSkipped()
    {
        const string inf = "[Manufacturer]\nM=D\n[D]\nNoId=Install\n";
        Assert.Empty(InfParser.ParseText(inf));
    }

    [Fact]
    public void ParseText_LocalizedStringsSectionIsFallback()
    {
        const string inf = "[Manufacturer]\nM=D\n[D]\n%d%=i,USBPRINT\\X\n[Strings.0409]\nd=\"English Name\"\n";
        Assert.Equal("English Name", Assert.Single(InfParser.ParseText(inf)).ModelName);
    }

    [Theory]
    [InlineData("NTamd64", "amd64")]
    [InlineData("NTx86", "x86")]
    [InlineData("NT", "x86")]
    [InlineData("NTamd64.6.1", "amd64")]
    [InlineData("NTarm64", "arm64")]
    [InlineData("ntAMD64", "amd64")]
    public void ArchFromDecoration_Parses(string dec, string expected) =>
        Assert.Equal(expected, InfParser.ArchFromDecoration(dec));

    [Fact]
    public void ArchFromDecoration_NonNtIsNull() => Assert.Null(InfParser.ArchFromDecoration("Foo"));

    [Fact]
    public void ParseFile_Utf16LeWithBom()
    {
        string path = WriteTemp(new UnicodeEncoding(false, true).GetPreamble().Concat(Encoding.Unicode.GetBytes(SampleInf)).ToArray());
        try
        {
            var models = InfParser.ParseFile(path);
            Assert.Contains(models, m => m.ModelName == "Canon LBP2900" && m.Architecture == "amd64");
            Assert.Contains(models, m => m.Architecture == "x86");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ParseFile_Utf16LeWithoutBom()
    {
        string path = WriteTemp(Encoding.Unicode.GetBytes(SampleInf));
        try
        {
            Assert.Contains(InfParser.ParseFile(path), m => m.ModelName == "Canon LBP2900");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ParseFile_AnsiWithNonAsciiCharacters()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string inf = SampleInf.Replace("Generic Printer", "Générique Printer");
        string path = WriteTemp(Encoding.GetEncoding(1252).GetBytes(inf));
        try
        {
            var models = InfParser.ParseFile(path);
            Assert.Contains(models, m => m.ModelName == "Canon LBP2900");
            Assert.Contains(models, m => m.ModelName.StartsWith("G", StringComparison.Ordinal) && m.ModelName.EndsWith("rique Printer", StringComparison.Ordinal));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ParseFile_Utf8WithVietnamese()
    {
        string inf = SampleInf.Replace("Generic Printer", "Máy in Việt");
        string path = WriteTemp(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(inf)).ToArray());
        try
        {
            Assert.Contains(InfParser.ParseFile(path), m => m.ModelName == "Máy in Việt");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ParseText_EmptyOrNoManufacturer() => Assert.Empty(InfParser.ParseText("[Version]\nSignature=x\n"));

    private static string WriteTemp(byte[] bytes)
    {
        string p = Path.Combine(Path.GetTempPath(), "pt_test_" + Guid.NewGuid().ToString("N") + ".inf");
        File.WriteAllBytes(p, bytes);
        return p;
    }
}
