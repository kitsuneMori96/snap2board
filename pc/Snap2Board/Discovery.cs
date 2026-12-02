using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Snap2Board;

internal static class Discovery
{
    // Tailscale 的节点列表不会变太频繁，30 秒内复用，避免每 2 秒拉一次 CLI
    private static readonly object Gate = new();
    private static DateTime _tailscaleAt = DateTime.MinValue;
    private static List<string> _tailscaleHosts = new();

    // 上次可用地址优先，其次本机回环，然后枚举所有网卡的 IPv4 默认网关，
    // 最后补上 Tailscale 等组网里的在线节点（这类网络没有可探的默认网关）
    public static IEnumerable<string> Candidates(string? savedHost)
    {
        var seen = new HashSet<string>();
        if (!string.IsNullOrWhiteSpace(savedHost) && seen.Add(savedHost))
        {
            yield return savedHost;
        }
        if (seen.Add("127.0.0.1"))
        {
            yield return "127.0.0.1";
        }
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up) continue;
            if (network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var gateway in network.GetIPProperties().GatewayAddresses)
            {
                var address = gateway.Address;
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (address.Equals(IPAddress.Any)) continue;
                var text = address.ToString();
                if (seen.Add(text))
                {
                    yield return text;
                }
            }
        }
        foreach (var host in TailscaleHosts())
        {
            if (seen.Add(host)) yield return host;
        }
    }

    /// <summary>
    /// 从 tailscale status 里取在线节点的 IPv4 地址。经过 Tailscale 组网后手机不在同一网段，
    /// 也没有可探的默认网关，不查节点列表就永远找不到 hub。
    /// </summary>
    private static List<string> TailscaleHosts()
    {
        lock (Gate)
        {
            if (DateTime.UtcNow - _tailscaleAt < TimeSpan.FromSeconds(30)) return _tailscaleHosts;
            _tailscaleAt = DateTime.UtcNow;
            _tailscaleHosts = QueryTailscaleHosts();
            return _tailscaleHosts;
        }
    }

    private static List<string> QueryTailscaleHosts()
    {
        try
        {
            var json = RunTailscale();
            return json == null ? new List<string>() : ParsePeers(json);
        }
        catch (Exception ex)
        {
            AppLog.Info($"读取 Tailscale 节点失败: {ex.Message}");
            return new List<string>();
        }
    }

    private static List<string> ParsePeers(string json)
    {
        var hosts = new List<string>();
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("Peer", out var peers)) return hosts;

        var candidates = new List<(int Rank, string Host)>();
        foreach (var peer in peers.EnumerateObject())
        {
            var value = peer.Value;
            if (value.TryGetProperty("Online", out var online) && !online.GetBoolean()) continue;
            if (!value.TryGetProperty("TailscaleIPs", out var ips)) continue;
            var address = ips.EnumerateArray()
                .Select(i => i.GetString() ?? "")
                .FirstOrDefault(i => IPAddress.TryParse(i, out var parsed) &&
                                     parsed.AddressFamily == AddressFamily.InterNetwork);
            if (string.IsNullOrEmpty(address)) continue;
            var os = value.TryGetProperty("OS", out var o) ? o.GetString() ?? "" : "";
            // 手机优先：hub 只跑在 Android 上
            candidates.Add((os == "android" ? 0 : 1, address));
        }

        hosts = candidates
            .OrderBy(c => c.Rank)
            .Select(c => c.Host)
            .Distinct()
            .Take(10)
            .ToList();
        if (hosts.Count > 0)
        {
            AppLog.Info($"Tailscale 候选节点 {hosts.Count} 个：{string.Join(", ", hosts)}");
        }
        return hosts;
    }

    private static string? RunTailscale()
    {
        var exe = FindTailscale();
        if (exe == null) return null;
        var info = new ProcessStartInfo(exe, "status --json")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(info);
        if (process == null) return null;
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(3000))
        {
            try
            {
                process.Kill(true);
            }
            catch
            {
            }
            return null;
        }
        return output.Wait(500) ? output.Result : null;
    }

    private static string? FindTailscale()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "tailscale.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
            }
        }
        const string defaultPath = @"C:\Program Files\Tailscale\tailscale.exe";
        return File.Exists(defaultPath) ? defaultPath : null;
    }
}
