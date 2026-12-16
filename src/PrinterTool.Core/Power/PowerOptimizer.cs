using System.Globalization;
using System.Management;
using System.Text.RegularExpressions;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;

namespace PrinterTool.Core.Power;

/// <summary>Trạng thái một mục nguồn điện. Applicable=false: không có/không áp dụng (không tính là chưa tối ưu).</summary>
public sealed record PowerItem(string Key, string Label, bool Applicable, bool Ok, string Detail, long? RawAc = null, string? RawText = null, string? Target = null);

public sealed record PowerState(IReadOnlyList<PowerItem> Items)
{
    /// <summary>Mục không áp dụng/không có không làm trạng thái "chưa tối ưu".</summary>
    public bool IsOptimized => Items.All(i => !i.Applicable || i.Ok);
    public IReadOnlyList<PowerItem> NeedFix => Items.Where(i => i.Applicable && !i.Ok).ToList();
}

public sealed record PowerFixResult(PowerState After, IReadOnlyList<string> Steps, bool AllOk);

public static class PowerOptimizer
{
    public const string UsbSubgroup = "2a737441-1930-4402-8d77-b2bebba308a3";
    public const string UsbSuspendSetting = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";

    /// <summary>Không phụ thuộc ngôn ngữ: lấy các dòng có "0x"; HAI giá trị hex CUỐI là AC rồi DC. null nếu không có.</summary>
    public static (long Ac, long Dc)? ParsePowercfgQuery(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var vals = new List<long>();
        foreach (string line in output.Split('\n'))
        {
            var m = Regex.Match(line, @"0x([0-9a-fA-F]+)");
            if (!m.Success) continue;
            if (long.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long v)) vals.Add(v);
        }
        return vals.Count >= 2 ? (vals[^2], vals[^1]) : null;
    }

    /// <summary>Parse "Enabled"/"Disabled"/"Unsupported" (hoặc dạng bảng/"Name : value"). null nếu không nhận ra.</summary>
    public static string? ParseNicPower(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        foreach (string raw in output.Split('\n', '\r'))
        {
            string l = raw.Trim();
            int c = l.IndexOf(':');
            if (c >= 0) l = l[(c + 1)..].Trim();
            foreach (string k in new[] { "Enabled", "Disabled", "Unsupported" })
                if (l.Equals(k, StringComparison.OrdinalIgnoreCase)) return k;
        }
        return null;
    }

    public static PowerItem EvalAcZero(string key, string label, (long Ac, long Dc)? v, string zeroText) =>
        v is null ? new(key, label, false, true, "không có")
                  : new(key, label, true, v.Value.Ac == 0, v.Value.Ac == 0 ? zeroText : $"đang bật ({FormatSeconds(v.Value.Ac, key)})", v.Value.Ac);

    private static string FormatSeconds(long v, string key) => key.StartsWith("usb") || key == "lid" ? v.ToString(CultureInfo.InvariantCulture) : $"{v / 60} phút";

    public static PowerItem EvalNic(string alias, string? value) => value switch
    {
        null => new("nic", "Card mạng được phép tắt để tiết kiệm điện", false, true, "không đọc được"),
        "Unsupported" => new("nic", "Card mạng được phép tắt để tiết kiệm điện", false, true, "không hỗ trợ"),
        "Disabled" => new("nic", "Card mạng được phép tắt để tiết kiệm điện", true, true, $"đã tắt ({alias})", null, value, alias),
        _ => new("nic", "Card mạng được phép tắt để tiết kiệm điện", true, false, $"đang cho phép tắt ({alias})", null, value, alias),
    };

    private static async Task<(long Ac, long Dc)?> QueryAsync(string sub, string setting, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("powercfg.exe", $"/query SCHEME_CURRENT {sub} {setting}", TimeSpan.FromSeconds(20), ct, expectedExitCodes: new[] { 1 }).ConfigureAwait(false);
        return r.ExitCode == 0 ? ParsePowercfgQuery(r.StdOut) : null;
    }

    public static bool HasBattery()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_Battery");
            using var res = s.Get();
            return res.Count > 0;
        }
        catch (Exception ex) when (ex is ManagementException or System.Runtime.InteropServices.COMException) { return false; }
    }

    private static async Task<string?> ReadNicAsync(string alias, CancellationToken ct)
    {
        var r = await PowerShellRunner.RunAsync($"(Get-NetAdapterPowerManagement -Name {PowerShellRunner.Quote(alias)}).AllowComputerToTurnOffDevice", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return r.ExitCode == 0 ? ParseNicPower(r.StdOut) : null;
    }

    public static async Task<PowerState> ReadAsync(CancellationToken ct = default)
    {
        var items = new List<PowerItem>
        {
            EvalAcZero("sleep", "Tự ngủ (Sleep) khi cắm điện", await QueryAsync("SUB_SLEEP", "STANDBYIDLE", ct).ConfigureAwait(false), "không bao giờ"),
            EvalAcZero("hibernate", "Ngủ đông (Hibernate) khi cắm điện", await QueryAsync("SUB_SLEEP", "HIBERNATEIDLE", ct).ConfigureAwait(false), "không bao giờ"),
            EvalAcZero("usb", "USB selective suspend", await QueryAsync(UsbSubgroup, UsbSuspendSetting, ct).ConfigureAwait(false), "đã tắt"),
        };
        if (await Task.Run(HasBattery, ct).ConfigureAwait(false))
            items.Add(EvalAcZero("lid", "Gập nắp laptop khi cắm điện", await QueryAsync("SUB_BUTTONS", "LIDACTION", ct).ConfigureAwait(false), "không làm gì"));
        var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct).ConfigureAwait(false);
        items.Add(ad is null ? new("nic", "Card mạng được phép tắt để tiết kiệm điện", false, true, "không thấy card mạng")
                             : EvalNic(ad.Alias, await ReadNicAsync(ad.Alias, ct).ConfigureAwait(false)));
        return new PowerState(items);
    }

    /// <summary>
    /// Set-NetAdapterPowerManagement KHÔNG có tham số -AllowComputerToTurnOffDevice (lỗi F12):
    /// phải sửa thuộc tính trên đối tượng rồi pipe vào cmdlet. Đọc lại; nếu chưa đổi thì
    /// dùng WMI root\wmi MSPower_DeviceEnable (đúng ô "Allow the computer to turn off this device").
    /// </summary>
    public static string BuildNicSetScript(string alias, string value)
    {
        string q = PowerShellRunner.Quote(alias);
        string wmiEnable = value == "Enabled" ? "$true" : "$false";
        return
            $"$p=Get-NetAdapterPowerManagement -Name {q}; $p.AllowComputerToTurnOffDevice='{value}'; $p | Set-NetAdapterPowerManagement -NoRestart; " +
            $"if((Get-NetAdapterPowerManagement -Name {q}).AllowComputerToTurnOffDevice -ne '{value}'){{ " +
            $"$id=(Get-NetAdapter -Name {q}).PnPDeviceID; " +
            "$w=Get-CimInstance -Namespace root\\wmi -ClassName MSPower_DeviceEnable | Where-Object { $_.InstanceName -like ($id+'_*') }; " +
            "if(-not $w){ throw 'Card mạng không hỗ trợ đổi chế độ tiết kiệm điện.' }; " +
            $"$w | Set-CimInstance -Property @{{Enable={wmiEnable}}}; " +
            $"if((Get-NetAdapterPowerManagement -Name {q}).AllowComputerToTurnOffDevice -ne '{value}'){{ throw 'Đã đổi nhưng Windows chưa ghi nhận — thử rút/cắm lại cáp mạng hoặc khởi động lại.' }} }}";
    }

    public static string Summary(PowerState s) =>
        s.IsOptimized ? "đã tối ưu" : "chưa (" + string.Join("; ", s.NeedFix.Select(i => i.Label)) + ")";

    // ------------------------------------------------------------ đặt từng mục (D22)

    /// <summary>Mặc định Windows khi không có bản sao lưu: ngủ 30 phút, ngủ đông 180 phút, USB suspend bật, lid = Sleep, NIC cho phép tắt.</summary>
    public static string DefaultValue(string key) => key switch
    {
        "sleep" => "1800",
        "hibernate" => "10800",
        "usb" => "1",
        "lid" => "1",
        "nic" => "Enabled",
        _ => throw new ArgumentException("Mục không hợp lệ: " + key),
    };

    /// <summary>Giá trị dùng khi tắt công tắc: bản sao lưu nếu hợp lệ (không phải giá trị "đã tối ưu"), ngược lại mặc định Windows.</summary>
    public static string RestoreValue(string key, string? backup)
    {
        if (backup is not null)
        {
            if (key == "nic")
            {
                if (backup.Equals("Enabled", StringComparison.OrdinalIgnoreCase)) return "Enabled";
            }
            else if (long.TryParse(backup, NumberStyles.None, CultureInfo.InvariantCulture, out long v) && v > 0) return v.ToString(CultureInfo.InvariantCulture);
        }
        return DefaultValue(key);
    }

    private static (string Sub, string Setting)? PowercfgTarget(string key) => key switch
    {
        "sleep" => ("SUB_SLEEP", "STANDBYIDLE"),
        "hibernate" => ("SUB_SLEEP", "HIBERNATEIDLE"),
        "usb" => (UsbSubgroup, UsbSuspendSetting),
        "lid" => ("SUB_BUTTONS", "LIDACTION"),
        _ => null,
    };

    /// <summary>Các lệnh powercfg (chỉ phía AC) để đặt giá trị cho một mục số. Rỗng với "nic".</summary>
    public static IReadOnlyList<string> BuildPowercfgSteps(string key, string value)
    {
        var t = PowercfgTarget(key);
        if (t is null) return Array.Empty<string>();
        var steps = new List<string> { $"/setacvalueindex SCHEME_CURRENT {t.Value.Sub} {t.Value.Setting} {value}" };
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long sec))
        {
            if (key == "sleep") steps.Add($"/change standby-timeout-ac {sec / 60}");
            if (key == "hibernate") steps.Add($"/change hibernate-timeout-ac {sec / 60}");
        }
        steps.Add("/setactive SCHEME_CURRENT");
        return steps;
    }

    /// <summary>Bật/tắt MỘT mục (chỉ AC). Bật: lưu giá trị gốc (nếu chưa có) rồi đặt tối ưu. Tắt: khôi phục bản sao lưu/mặc định. Không đọc lại — gọi ReadAsync sau đó.</summary>
    public static async Task<(bool Ok, string Message)> SetItemAsync(PowerItem item, bool enabled, PowerBackupStore? store = null, CancellationToken ct = default)
    {
        if (!item.Applicable) return (false, "Mục không áp dụng trên máy này.");
        string key = item.Key;
        string value;
        if (enabled)
        {
            value = key == "nic" ? "Disabled" : "0";
            string? original = key == "nic" ? item.RawText : item.RawAc?.ToString(CultureInfo.InvariantCulture);
            if (!item.Ok && original is not null && store is not null) store.SaveIfAbsent(key, original);
        }
        else value = RestoreValue(key, store?.TryGet(key));

        if (key == "nic")
        {
            string alias = item.Target ?? "";
            if (alias.Length == 0) return (false, "Không biết card mạng.");
            var r = await PowerShellRunner.RunAsync(BuildNicSetScript(alias, value), TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            if (r.ExitCode != 0) { Logger.Instance.Warn("Nguồn điện: card mạng lỗi: " + r.Combined.Trim()); return (false, r.Combined.Trim()); }
        }
        else
        {
            foreach (string args in BuildPowercfgSteps(key, value))
            {
                var r = await ProcessRunner.RunAsync("powercfg.exe", args, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (r.ExitCode != 0) return (false, $"powercfg {args}: {r.Combined.Trim()}");
            }
        }
        if (!enabled) store?.Remove(key);
        return (true, "OK");
    }

    /// <summary>Đặt tất cả mục cần sửa sang BẬT (không ngủ). Mỗi mục độc lập.</summary>
    public static Task<PowerFixResult> OptimizeAsync(CancellationToken ct = default, PowerBackupStore? store = null) =>
        ApplyAllAsync(true, ct, store ?? PowerBackupStore.Default());

    /// <summary>Đặt tất cả mục đang BẬT về giá trị sao lưu/mặc định.</summary>
    public static Task<PowerFixResult> RestoreAllAsync(CancellationToken ct = default, PowerBackupStore? store = null) =>
        ApplyAllAsync(false, ct, store ?? PowerBackupStore.Default());

    private static async Task<PowerFixResult> ApplyAllAsync(bool enable, CancellationToken ct, PowerBackupStore store)
    {
        var before = await ReadAsync(ct).ConfigureAwait(false);
        var steps = new List<string>();
        bool allOk = true;
        foreach (var item in before.Items.Where(i => i.Applicable && i.Ok != enable))
        {
            var (ok, msg) = await SetItemAsync(item, enable, store, ct).ConfigureAwait(false);
            allOk &= ok;
            steps.Add($"{(ok ? "OK" : "LỖI")} {item.Label}{(ok ? "" : ": " + msg)}");
            if (!ok) Logger.Instance.Warn($"Nguồn điện: '{item.Label}' lỗi, tiếp tục.");
        }
        var after = await ReadAsync(CancellationToken.None).ConfigureAwait(false);
        return new PowerFixResult(after, steps, allOk && (!enable || after.IsOptimized));
    }
}

/// <summary>Sao lưu giá trị AC gốc của từng mục (JSON key → giá trị chuỗi). Ghi lần đầu thắng, không ghi đè.</summary>
public sealed class PowerBackupStore
{
    private readonly string _path;
    private readonly object _lock = new();
    public PowerBackupStore(string path) => _path = path;

    public static PowerBackupStore Default() => new(Path.Combine(AppPaths.DataDirectory, "power_backup.json"));

    public Dictionary<string, string> Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_path)) return new();
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path)) ?? new();
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                Logger.Instance.Warn("Không đọc được power_backup.json: " + ex.Message);
                return new();
            }
        }
    }

    public string? TryGet(string key) => Load().TryGetValue(key, out var v) ? v : null;

    /// <summary>true nếu đã ghi; false nếu mục đã có bản sao lưu (giữ nguyên).</summary>
    public bool SaveIfAbsent(string key, string value)
    {
        lock (_lock)
        {
            var d = Load();
            if (d.ContainsKey(key)) return false;
            d[key] = value;
            Write(d);
            return true;
        }
    }

    public void Remove(string key)
    {
        lock (_lock)
        {
            var d = Load();
            if (d.Remove(key)) Write(d);
        }
    }

    private void Write(Dictionary<string, string> d)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, System.Text.Json.JsonSerializer.Serialize(d, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
