using PrinterTool.Core.Printing;

namespace PrinterTool.Tests;

public class PaperPolicyTests
{
    private static readonly PaperSizeInfo A4 = new(9, "A4", 210, 297);
    private static readonly PaperSizeInfo Letter = new(1, "Letter", 215.9, 279.4);
    private static readonly PaperSizeInfo Roll80 = new(200, "80mm x 297mm", 80, 297);
    private static readonly PaperSizeInfo Roll58 = new(201, "58mm x 200mm", 58, 200);

    [Theory]
    [InlineData("XP-80C")]
    [InlineData("Xprinter XP-365B")]
    [InlineData("POS-80 Printer")]
    [InlineData("Receipt Printer")]
    [InlineData("Thermal Printer")]
    [InlineData("TSC TTP-244")]
    [InlineData("Zebra ZD220")]
    [InlineData("Godex G500")]
    [InlineData("BIXOLON SRP-350")]
    [InlineData("Citizen CT-S310")]
    [InlineData("Star TSP143")]
    [InlineData("EPSON TM-T82")]
    [InlineData("TM-T88V")]
    [InlineData("Gprinter GP-1324D")]
    [InlineData("RONGTA RP326")]
    [InlineData("Sewoo LK-T21")]
    [InlineData("Máy in 80mm")]
    [InlineData("Printer 58mm")]
    [InlineData("Label Printer")]
    public void ReceiptKeywords_AreKept(string name) =>
        Assert.True(PaperPolicy.IsReceiptOrLabel(name, null, new[] { A4 }));

    [Fact]
    public void DriverNameAlsoChecked() =>
        Assert.True(PaperPolicy.IsReceiptOrLabel("Printer 1", "Zebra ZPL Driver", null));

    [Theory]
    [InlineData("Canon LBP2900")]
    [InlineData("HP LaserJet M14-M17 PCLmS")]
    [InlineData("EPSON L3110 Series")]
    [InlineData("Brother HL-L2320D series")]
    [InlineData("Kyocera Generic PostScript")] // "POS" nằm trong "PostScript" không được tính
    public void NormalPrinters_AreNotReceipt(string name) =>
        Assert.False(PaperPolicy.IsReceiptOrLabel(name, name, new[] { A4, Letter }));

    [Fact]
    public void NoA4AndNarrow_IsReceipt() =>
        Assert.True(PaperPolicy.IsReceiptOrLabel("Printer X", "Driver X", new[] { Roll80, Roll58 }));

    [Fact]
    public void NoA4ButWide_IsNotReceipt() =>
        Assert.False(PaperPolicy.IsReceiptOrLabel("Printer X", "Driver X", new[] { Letter }));

    [Fact]
    public void HasA4AndNarrowRolls_IsNotReceipt() =>
        Assert.False(PaperPolicy.IsReceiptOrLabel("Printer X", "Driver X", new[] { A4, Roll80 }));

    [Fact]
    public void NullOrEmptyPaperList_FallsBackToNameOnly()
    {
        Assert.False(PaperPolicy.IsReceiptOrLabel("Printer X", null, null));
        Assert.False(PaperPolicy.IsReceiptOrLabel("Printer X", null, Array.Empty<PaperSizeInfo>()));
    }

    [Fact]
    public void PaperSizeInfo_IsA4_ByIdNameOrDimensions()
    {
        Assert.True(new PaperSizeInfo(9, "x", 0, 0).IsA4);
        Assert.True(new PaperSizeInfo(0, "a4", 0, 0).IsA4);
        Assert.True(new PaperSizeInfo(0, "Khổ", 210.1, 296.9).IsA4);
        Assert.False(Letter.IsA4);
    }
}
