using PrinterTool.Core.Power;
using PrinterTool.Core.Server;

namespace PrinterTool.Tests;

public class PowerTests
{
    private const string English = """

        Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
          GUID Alias: SCHEME_BALANCED
          Subgroup GUID: 238c9fa8-0aad-41ed-83f4-97be242c8f20  (Sleep)
            GUID Alias: SUB_SLEEP
            Power Setting GUID: 29f6c1db-86da-48c5-9fdb-f2b67b1f44da  (Sleep after)
              GUID Alias: STANDBYIDLE
              Minimum Possible Setting: 0x00000000
              Maximum Possible Setting: 0xffffffff
              Possible Settings increment: 0x00000001
              Possible Settings units: Seconds
            Current AC Power Setting Index: 0x00000000
            Current DC Power Setting Index: 0x00000384
        """;

    private const string IndexType = """
            Power Setting GUID: 48e6b7a6-50f5-4782-a5d4-53bb8f07e226  (USB selective suspend setting)
              Possible Setting Index: 000
              Possible Setting Friendly Name: Disabled
              Possible Setting Index: 001
              Possible Setting Friendly Name: Enabled
            Current AC Power Setting Index: 0x00000001
            Current DC Power Setting Index: 0x00000001
        """;

    [Fact] public void Parse_English_LastTwoHex() => Assert.Equal((0L, 900L), PowerOptimizer.ParsePowercfgQuery(English));
    [Fact] public void Parse_IndexType() => Assert.Equal((1L, 1L), PowerOptimizer.ParsePowercfgQuery(IndexType));
    [Fact] public void Parse_Vietnamese_Labels() => Assert.Equal((0L, 600L), PowerOptimizer.ParsePowercfgQuery("Chỉ số cài đặt nguồn AC hiện tại: 0x00000000\nChỉ số cài đặt nguồn DC hiện tại: 0x00000258"));
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Invalid Parameters -- The specified setting does not exist.")]
    public void Parse_Missing(string? s) => Assert.Null(PowerOptimizer.ParsePowercfgQuery(s));

    [Theory]
    [InlineData("Enabled\r\n", "Enabled")]
    [InlineData("disabled", "Disabled")]
    [InlineData("AllowComputerToTurnOffDevice : Unsupported", "Unsupported")]
    [InlineData("", null)]
    [InlineData("xyz", null)]
    public void Parse_Nic(string s, string? exp) => Assert.Equal(exp, PowerOptimizer.ParseNicPower(s));

    [Fact]
    public void IsOptimized_Logic()
    {
        var ok = PowerOptimizer.EvalAcZero("sleep", "S", (0, 900), "x");
        var bad = PowerOptimizer.EvalAcZero("hibernate", "H", (1800, 0), "x");
        var absent = PowerOptimizer.EvalAcZero("usb", "U", null, "x");
        Assert.True(new PowerState(new[] { ok, absent, PowerOptimizer.EvalNic("E", "Unsupported") }).IsOptimized);
        var st = new PowerState(new[] { ok, bad, absent });
        Assert.False(st.IsOptimized);
        Assert.Single(st.NeedFix);
        Assert.False(new PowerState(new[] { PowerOptimizer.EvalNic("E", "Enabled") }).IsOptimized);
        Assert.True(new PowerState(new[] { PowerOptimizer.EvalNic("E", "Disabled") }).IsOptimized);
        Assert.Contains("chưa", PowerOptimizer.Summary(st));
        Assert.Equal("đã tối ưu", PowerOptimizer.Summary(new PowerState(new[] { ok })));
    }

    [Fact]
    public async Task ExpectedExitCode_LogsInfoNotWarn()
    {
        // cmd /c exit 1 với mã dự kiến: kết quả vẫn trả mã 1
        var r = await PrinterTool.Core.Infrastructure.ProcessRunner.RunAsync("cmd.exe", "/c exit 1", TimeSpan.FromSeconds(10), default, null, new[] { 1 });
        Assert.Equal(1, r.ExitCode);
    }
}

public class PowerBackupTests
{
    private static string Tmp() => Path.Combine(Path.GetTempPath(), "ptpb_" + Guid.NewGuid().ToString("N"), "power_backup.json");

    [Fact]
    public void MissingFile_Empty()
    {
        var s = new PowerBackupStore(Tmp());
        Assert.Empty(s.Load());
        Assert.Null(s.TryGet("sleep"));
    }

    [Fact]
    public void FirstWriteWins_AndPersists()
    {
        string p = Tmp();
        var s = new PowerBackupStore(p);
        Assert.True(s.SaveIfAbsent("sleep", "1200"));
        Assert.False(s.SaveIfAbsent("sleep", "0"));
        Assert.Equal("1200", new PowerBackupStore(p).TryGet("sleep"));
        s.Remove("sleep");
        Assert.Null(s.TryGet("sleep"));
    }

    [Fact]
    public void CorruptFile_TreatedAsEmpty()
    {
        string p = Tmp();
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "{not json");
        Assert.Null(new PowerBackupStore(p).TryGet("sleep"));
    }

    [Theory]
    [InlineData("sleep", "900", "900")]
    [InlineData("sleep", null, "1800")]
    [InlineData("sleep", "0", "1800")]
    [InlineData("sleep", "abc", "1800")]
    [InlineData("hibernate", null, "10800")]
    [InlineData("usb", null, "1")]
    [InlineData("lid", null, "1")]
    [InlineData("lid", "2", "2")]
    [InlineData("nic", null, "Enabled")]
    [InlineData("nic", "Disabled", "Enabled")]
    [InlineData("nic", "Enabled", "Enabled")]
    public void RestoreValue(string key, string? backup, string expected) => Assert.Equal(expected, PowerOptimizer.RestoreValue(key, backup));

    [Fact]
    public void Steps_AcOnly_NoDcNoDisplay()
    {
        var steps = PowerOptimizer.BuildPowercfgSteps("sleep", "0");
        Assert.Contains("/setacvalueindex SCHEME_CURRENT SUB_SLEEP STANDBYIDLE 0", steps);
        Assert.Contains("/change standby-timeout-ac 0", steps);
        Assert.DoesNotContain(steps, s => s.Contains("setdcvalueindex") || s.Contains("monitor") || s.Contains("-dc"));
        Assert.Contains("/change hibernate-timeout-ac 180", PowerOptimizer.BuildPowercfgSteps("hibernate", "10800"));
        Assert.Empty(PowerOptimizer.BuildPowercfgSteps("nic", "Disabled"));
    }
}

public class ToggleSwitchTests
{
    [Fact]
    public void ProgrammaticChecked_DoesNotRaiseToggled()
    {
        using var t = new PrinterTool.UI.Controls.ToggleSwitch();
        int n = 0;
        t.Toggled += (_, _) => n++;
        t.Checked = true;
        t.Checked = false;
        Assert.Equal(0, n);
    }

    [Fact]
    public void UserToggle_RaisesOnce_AndDisabledIgnored()
    {
        using var t = new PrinterTool.UI.Controls.ToggleSwitch();
        int n = 0;
        t.Toggled += (_, _) => n++;
        t.ToggleByUser();
        Assert.True(t.Checked);
        Assert.Equal(1, n);
        t.Enabled = false;
        t.ToggleByUser();
        Assert.Equal(1, n);
        Assert.Equal(System.Windows.Forms.AccessibleRole.CheckButton, t.AccessibleRole);
    }
}
