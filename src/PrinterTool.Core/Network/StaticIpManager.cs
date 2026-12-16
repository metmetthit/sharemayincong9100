using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Network;

public sealed record AdapterInfo(
    string Alias, int Index, string Mac, string Ip, int PrefixLength, string Mask, string Gateway,
    IReadOnlyList<string> DnsServers, bool DhcpEnabled);

public sealed record StaticIpConfig(string Alias, string Ip, string Mask, string Gateway, IReadOnlyList<string> Dns);

public sealed record IpOpResult(bool Success, string Message);

/// <summary>Đặt IP tĩnh / trả về DHCP cho card mạng chính (D18) bằng netsh, có kiểm tra xung đột, xác minh và rollback.</summary>
public sealed class StaticIpManager
{
    private readonly Logger _log = Logger.Instance;
    public TimeSpan VerifyTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan DhcpTimeout { get; set; } = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan NetshTimeout = TimeSpan.FromSeconds(60);

    // ---------------------------------------------------------------- pure: số học IPv4

    public static bool TryParseIPv4(string? text, out IPAddress ip)
    {
        ip = IPAddress.None;
        if (text is null) return false;
        string t = text.Trim();
        if (t.Split('.').Length != 4 || t.Any(c => !(char.IsAsciiDigit(c) || c == '.'))) return false;
        if (!IPAddress.TryParse(t, out var p) || p.AddressFamily != AddressFamily.InterNetwork) return false;
        ip = p;
        return true;
    }

    public static uint ToUInt(IPAddress a) { var b = a.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
    public static IPAddress FromUInt(uint v) => new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });

    /// <summary>Mask hợp lệ: các bit 1 liên tục từ trái (và không phải 0.0.0.0 / 255.255.255.255).</summary>
    public static bool IsContiguousMask(IPAddress mask)
    {
        uint m = ToUInt(mask);
        if (m == 0 || m == uint.MaxValue) return false;
        uint inv = ~m;
        return (inv & (inv + 1)) == 0;
    }

    public static int MaskToPrefix(IPAddress mask) => System.Numerics.BitOperations.PopCount(ToUInt(mask));
    public static IPAddress PrefixToMask(int prefix) => FromUInt(prefix <= 0 ? 0 : prefix >= 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix));

    public static bool SameSubnet(IPAddress a, IPAddress b, IPAddress mask) => (ToUInt(a) & ToUInt(mask)) == (ToUInt(b) & ToUInt(mask));

    /// <summary>Danh sách lỗi (tiếng Việt); rỗng = hợp lệ.</summary>
    public static List<string> Validate(string ip, string mask, string gateway)
    {
        var errs = new List<string>();
        bool okIp = TryParseIPv4(ip, out var a), okMask = TryParseIPv4(mask, out var m), okGw = TryParseIPv4(gateway, out var g);
        if (!okIp) errs.Add("IP không hợp lệ (cần dạng a.b.c.d).");
        if (!okMask) errs.Add("Subnet mask không hợp lệ.");
        else if (!IsContiguousMask(m)) errs.Add("Subnet mask không liên tục (vd 255.255.255.0).");
        if (!okGw) errs.Add("Gateway không hợp lệ.");
        if (errs.Count > 0) return errs;

        byte[] b = a.GetAddressBytes();
        if (b[0] == 0) errs.Add("IP không được bắt đầu bằng 0.");
        if (b[0] == 127) errs.Add("IP loopback (127.x) không dùng được.");
        if (b[0] == 169 && b[1] == 254) errs.Add("IP 169.254.x.x là địa chỉ tự cấp (APIPA), không dùng được.");
        if (b[0] >= 224) errs.Add("IP multicast/dành riêng (>= 224) không dùng được.");
        if (a.Equals(g)) errs.Add("IP không được trùng gateway.");
        if (IsContiguousMask(m))
        {
            if (!SameSubnet(a, g, m)) errs.Add("IP và gateway phải cùng mạng con (subnet).");
            uint net = ToUInt(a) & ToUInt(m), bcast = net | ~ToUInt(m);
            if (ToUInt(a) == net) errs.Add("IP là địa chỉ mạng (network), không dùng được.");
            if (ToUInt(a) == bcast) errs.Add("IP là địa chỉ broadcast, không dùng được.");
        }
        return errs;
    }

    /// <summary>Ứng viên .200–.250 trong mạng con hiện tại (3 octet đầu của IP), bỏ IP máy, gateway, network/broadcast, ngoài subnet.</summary>
    public static List<IPAddress> CandidateIps(IPAddress current, IPAddress mask, IPAddress gateway, int from = 200, int to = 250)
    {
        var list = new List<IPAddress>();
        byte[] b = current.GetAddressBytes();
        uint m = ToUInt(mask), net = ToUInt(current) & m, bcast = net | ~m;
        for (int last = from; last <= to; last++)
        {
            var c = new IPAddress(new[] { b[0], b[1], b[2], (byte)last });
            uint u = ToUInt(c);
            if (u <= net || u >= bcast || (u & m) != net) continue;
            if (c.Equals(current) || c.Equals(gateway)) continue;
            list.Add(c);
        }
        return list;
    }

    /// <summary>Không biết DNS → dùng gateway làm DNS.</summary>
    public static List<string> EffectiveDns(IEnumerable<string>? dns, string gateway)
    {
        var l = (dns ?? Array.Empty<string>()).Where(d => TryParseIPv4(d, out _)).Select(d => d.Trim()).Distinct().ToList();
        if (l.Count == 0) l.Add(gateway);
        return l;
    }

    // ---------------------------------------------------------------- pure: dòng lệnh netsh

    private static string CheckAlias(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias)) throw new ArgumentException("Thiếu tên card mạng.", nameof(alias));
        if (alias.Contains('"') || alias.Any(char.IsControl)) throw new ArgumentException("Tên card mạng chứa ký tự không hợp lệ.", nameof(alias));
        return alias;
    }

    private static string CheckIp(string v)
    {
        if (!TryParseIPv4(v, out var p)) throw new ArgumentException($"Không phải IPv4 hợp lệ: '{v}'.");
        return p.ToString();
    }

    public static string BuildSetAddressArgs(string alias, string ip, string mask, string? gateway) =>
        $"interface ipv4 set address name=\"{CheckAlias(alias)}\" source=static address={CheckIp(ip)} mask={CheckIp(mask)}" +
        (string.IsNullOrWhiteSpace(gateway) ? "" : $" gateway={CheckIp(gateway)} gwmetric=1");

    public static string BuildSetDnsArgs(string alias, string dns1) =>
        $"interface ipv4 set dnsservers name=\"{CheckAlias(alias)}\" source=static address={CheckIp(dns1)} register=primary validate=no";

    public static string BuildAddDnsArgs(string alias, string dns, int index) =>
        $"interface ipv4 add dnsservers name=\"{CheckAlias(alias)}\" address={CheckIp(dns)} index={index} validate=no";

    public static string BuildClearDnsArgs(string alias) =>
        $"interface ipv4 set dnsservers name=\"{CheckAlias(alias)}\" source=static address=none validate=no";

    public static string BuildDhcpAddressArgs(string alias) => $"interface ipv4 set address name=\"{CheckAlias(alias)}\" source=dhcp";
    public static string BuildDhcpDnsArgs(string alias) => $"interface ipv4 set dnsservers name=\"{CheckAlias(alias)}\" source=dhcp";

    /// <summary>Chuỗi lệnh áp cấu hình tĩnh theo thứ tự (địa chỉ, DNS chính, DNS phụ...).</summary>
    public static List<string> BuildStaticCommands(StaticIpConfig c)
    {
        var cmds = new List<string> { BuildSetAddressArgs(c.Alias, c.Ip, c.Mask, c.Gateway) };
        var dns = EffectiveDns(c.Dns, c.Gateway);
        cmds.Add(BuildSetDnsArgs(c.Alias, dns[0]));
        for (int i = 1; i < dns.Count; i++) cmds.Add(BuildAddDnsArgs(c.Alias, dns[i], i + 1));
        return cmds;
    }

    // ---------------------------------------------------------------- hệ thống: card mạng

    [DllImport("iphlpapi.dll")] private static extern int GetBestInterface(uint destAddr, out uint ifIndex);
    [DllImport("iphlpapi.dll")] private static extern int GetIpNetTable(IntPtr table, ref int size, bool order);

    public static Task<AdapterInfo?> GetPrimaryAdapterAsync(CancellationToken ct = default) => Task.Run(() => GetPrimaryAdapter(), ct);

    public static AdapterInfo? GetPrimaryAdapter(string? aliasFilter = null)
    {
        uint best = 0;
        try { if (GetBestInterface(BitConverter.ToUInt32(new byte[] { 8, 8, 8, 8 }, 0), out uint idx) == 0) best = idx; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }

        AdapterInfo? first = null;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (aliasFilter is not null && !ni.Name.Equals(aliasFilter, StringComparison.OrdinalIgnoreCase)) continue;
            var props = ni.GetIPProperties();
            var gw = props.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            if (gw is null && aliasFilter is null) continue;
            var ua = props.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask is not null
                                                                && !(u.Address.GetAddressBytes() is [169, 254, ..]));
            if (ua is null) continue;
            int index = 0; bool dhcp = false;
            try { var v4 = props.GetIPv4Properties(); index = v4.Index; dhcp = v4.IsDhcpEnabled; }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }
            string mac = string.Join("-", ni.GetPhysicalAddress().GetAddressBytes().Select(x => x.ToString("X2")));
            var info = new AdapterInfo(ni.Name, index, mac, ua.Address.ToString(), MaskToPrefix(ua.IPv4Mask!), ua.IPv4Mask!.ToString(),
                gw?.ToString() ?? "", props.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).Select(d => d.ToString()).ToList(), dhcp);
            if (best != 0 && index == (int)best) return info;
            first ??= info;
        }
        return first;
    }

    // ---------------------------------------------------------------- ping + ARP

    public static async Task<bool> PingAsync(IPAddress ip, int timeoutMs = 500)
    {
        try
        {
            using var p = new Ping();
            var r = await p.SendPingAsync(ip, timeoutMs).ConfigureAwait(false);
            return r.Status == IPStatus.Success;
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or SocketException) { return false; }
    }

    /// <summary>Các IPv4 có trong bảng ARP với MAC hợp lệ (động/tĩnh).</summary>
    public static HashSet<uint> ReadArpTable()
    {
        var set = new HashSet<uint>();
        int size = 0;
        GetIpNetTable(IntPtr.Zero, ref size, false);
        if (size <= 0) return set;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpNetTable(buf, ref size, false) != 0) return set;
            int n = Marshal.ReadInt32(buf);
            int off = 4;
            // MIB_IPNETROW: dwIndex(4) dwPhysAddrLen(4) bPhysAddr(8) dwAddr(4) dwType(4) = 24 byte
            for (int i = 0; i < n; i++, off += 24)
            {
                uint physLen = (uint)Marshal.ReadInt32(buf, off + 4);
                uint addr = (uint)Marshal.ReadInt32(buf, off + 16);
                uint type = (uint)Marshal.ReadInt32(buf, off + 20);
                if (physLen == 0 || type is not (3 or 4)) continue;
                var b = BitConverter.GetBytes(addr); // địa chỉ lưu theo thứ tự mạng
                set.Add(ToUInt(new IPAddress(b)));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return set;
    }

    /// <summary>Địa chỉ "rảnh" = không trả lời ping VÀ không có trong ARP.</summary>
    public static async Task<bool> IsFreeAsync(IPAddress ip, CancellationToken ct = default)
    {
        if (await PingAsync(ip).ConfigureAwait(false)) return false;
        ct.ThrowIfCancellationRequested();
        await Task.Delay(200, ct).ConfigureAwait(false); // cho ARP kịp ghi
        return !ReadArpTable().Contains(ToUInt(ip));
    }

    public async Task<List<string>> FindFreeIpsAsync(AdapterInfo adapter, int max = 10, CancellationToken ct = default)
    {
        TryParseIPv4(adapter.Ip, out var cur); TryParseIPv4(adapter.Mask, out var mask); TryParseIPv4(adapter.Gateway, out var gw);
        var cands = CandidateIps(cur, mask, gw);
        using var gate = new SemaphoreSlim(16);
        var pinged = await Task.WhenAll(cands.Select(async c =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { return (Ip: c, Alive: await PingAsync(c).ConfigureAwait(false)); }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        await Task.Delay(300, ct).ConfigureAwait(false);
        var arp = ReadArpTable();
        var free = pinged.Where(p => !p.Alive && !arp.Contains(ToUInt(p.Ip))).Select(p => p.Ip.ToString()).Take(max).ToList();
        _log.Info($"Quét {cands.Count} địa chỉ: {free.Count} địa chỉ trống (không ping, không ARP).");
        return free;
    }

    /// <summary>Nếu ip khác IP hiện tại: ping + ARP phải cho thấy chưa ai dùng. Trả lỗi hoặc null.</summary>
    public async Task<string?> ConflictCheckAsync(string ip, AdapterInfo current, CancellationToken ct = default)
    {
        if (ip == current.Ip) return null;
        TryParseIPv4(ip, out var a);
        return await IsFreeAsync(a, ct).ConfigureAwait(false) ? null : $"IP {ip} đang có thiết bị khác dùng (ping/ARP có phản hồi). Chọn IP khác.";
    }

    // ---------------------------------------------------------------- áp dụng

    private async Task<(bool Ok, string Error)> RunNetshAsync(string args, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("netsh.exe", args, NetshTimeout, ct).ConfigureAwait(false);
        return r.Success ? (true, "") : (false, $"netsh lỗi (exit {r.ExitCode}): {ProcessRunner.Truncate(r.Combined, 300)}");
    }

    public async Task<IpOpResult> ApplyStaticAsync(StaticIpConfig cfg, CancellationToken ct = default)
    {
        var errs = Validate(cfg.Ip, cfg.Mask, cfg.Gateway);
        if (errs.Count > 0) return new IpOpResult(false, string.Join(" ", errs));
        var snapshot = await Task.Run(() => GetPrimaryAdapter(cfg.Alias), ct).ConfigureAwait(false);
        if (snapshot is null) return new IpOpResult(false, $"Không thấy card mạng '{cfg.Alias}' đang hoạt động.");

        string? conflict = await ConflictCheckAsync(cfg.Ip, snapshot, ct).ConfigureAwait(false);
        if (conflict is not null) return new IpOpResult(false, conflict);

        _log.Info($"Đặt IP tĩnh cho '{cfg.Alias}': {cfg.Ip}/{cfg.Mask} gw {cfg.Gateway}. Snapshot cũ: {snapshot.Ip}/{snapshot.Mask} gw {snapshot.Gateway} ({(snapshot.DhcpEnabled ? "DHCP" : "tĩnh")}).");
        // Từ lúc bắt đầu đổi mạng: KHÔNG cho Hủy cắt ngang, để luôn kiểm tra và tự khôi phục được.
        var noCancel = CancellationToken.None;
        string? failure = null;
        foreach (string cmd in BuildStaticCommands(cfg))
        {
            var (ok, err) = await RunNetshAsync(cmd, noCancel).ConfigureAwait(false);
            if (!ok) { failure = err; break; }
        }

        if (failure is null)
        {
            TryParseIPv4(cfg.Gateway, out var gw);
            var deadline = DateTime.UtcNow + VerifyTimeout;
            while (DateTime.UtcNow < deadline)
            {
                var now = await Task.Run(() => GetPrimaryAdapter(cfg.Alias), noCancel).ConfigureAwait(false);
                if (now is not null && now.Ip == cfg.Ip && await PingAsync(gw, 1000).ConfigureAwait(false))
                {
                    _log.Info("Đã đặt IP tĩnh và gateway trả lời ping.");
                    return new IpOpResult(true, $"Đã đặt IP tĩnh {cfg.Ip} cho '{cfg.Alias}'; gateway {cfg.Gateway} trả lời.");
                }
                await Task.Delay(1000, noCancel).ConfigureAwait(false);
            }
            failure = $"Sau {VerifyTimeout.TotalSeconds:0}s card mạng chưa có IP mới hoặc gateway không trả lời ping.";
        }

        _log.Error($"{failure} — khôi phục cấu hình cũ.");
        var rb = await RollbackAsync(snapshot, noCancel).ConfigureAwait(false);
        return new IpOpResult(false, $"{failure} {rb}");
    }

    private async Task<string> RollbackAsync(AdapterInfo old, CancellationToken ct)
    {
        try
        {
            if (old.DhcpEnabled)
            {
                await RunNetshAsync(BuildDhcpAddressArgs(old.Alias), ct).ConfigureAwait(false);
                await RunNetshAsync(BuildDhcpDnsArgs(old.Alias), ct).ConfigureAwait(false);
            }
            else
            {
                await RunNetshAsync(BuildSetAddressArgs(old.Alias, old.Ip, old.Mask, old.Gateway), ct).ConfigureAwait(false);
                if (old.DnsServers.Count == 0) await RunNetshAsync(BuildClearDnsArgs(old.Alias), ct).ConfigureAwait(false);
                else
                {
                    await RunNetshAsync(BuildSetDnsArgs(old.Alias, old.DnsServers[0]), ct).ConfigureAwait(false);
                    for (int i = 1; i < old.DnsServers.Count; i++)
                        await RunNetshAsync(BuildAddDnsArgs(old.Alias, old.DnsServers[i], i + 1), ct).ConfigureAwait(false);
                }
            }
            return "Đã khôi phục cấu hình cũ.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Rollback IP lỗi", ex);
            return $"KHÔNG khôi phục được cấu hình cũ ({ex.Message}) — kiểm tra card mạng thủ công.";
        }
    }

    public async Task<IpOpResult> RevertToDhcpAsync(string alias, CancellationToken ct = default)
    {
        var (ok1, e1) = await RunNetshAsync(BuildDhcpAddressArgs(alias), ct).ConfigureAwait(false);
        if (!ok1) return new IpOpResult(false, e1);
        var (ok2, e2) = await RunNetshAsync(BuildDhcpDnsArgs(alias), ct).ConfigureAwait(false);
        if (!ok2) return new IpOpResult(false, e2);

        var deadline = DateTime.UtcNow + DhcpTimeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var now = await Task.Run(() => GetPrimaryAdapter(alias), ct).ConfigureAwait(false);
            if (now is { DhcpEnabled: true }) return new IpOpResult(true, $"Đã trả về DHCP; IP hiện tại {now.Ip}.");
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        return new IpOpResult(false, $"Đã đặt DHCP nhưng sau {DhcpTimeout.TotalSeconds:0}s chưa nhận được địa chỉ (kiểm tra router/DHCP).");
    }
}
