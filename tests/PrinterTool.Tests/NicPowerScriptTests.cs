using PrinterTool.Core.Power;
using Xunit;

public class NicPowerScriptTests
{
    [Fact]
    public void Script_DoesNotUseNonexistentParameter_AndPipesObject()
    {
        string s = PowerOptimizer.BuildNicSetScript("Ethernet 3", "Disabled");
        Assert.DoesNotContain("-AllowComputerToTurnOffDevice", s);
        Assert.Contains("$p.AllowComputerToTurnOffDevice='Disabled'", s);
        Assert.Contains("$p | Set-NetAdapterPowerManagement -NoRestart", s);
        Assert.Contains("MSPower_DeviceEnable", s);
        Assert.Contains("Enable=$false", s);
    }

    [Fact]
    public void Script_Enabled_SetsWmiTrue() =>
        Assert.Contains("Enable=$true", PowerOptimizer.BuildNicSetScript("Wi-Fi", "Enabled"));
}
