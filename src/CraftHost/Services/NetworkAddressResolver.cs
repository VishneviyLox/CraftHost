using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace CraftHost.Services;

/// <summary>Определяет адреса для подключения: LAN, Radmin VPN, Hamachi и публичный IP.</summary>
public sealed class NetworkAddressResolver
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private string? _publicIp;
    private DateTime _publicIpFetchedAt = DateTime.MinValue;

    /// <summary>Адрес в локальной сети (физический Ethernet/Wi-Fi), без виртуальных VPN-адаптеров.</summary>
    public string GetLocalAddress()
    {
        try
        {
            var candidates = new List<(NetworkInterface Ni, IPAddress Ip)>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (IsVirtualAdapter(ni)) continue;
                foreach (UnicastIPAddressInformation info in ni.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(info.Address))
                    {
                        candidates.Add((ni, info.Address));
                        break;
                    }
                }
            }

            var physical = candidates.FirstOrDefault(c => c.Ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211);
            if (physical.Ip != null) return physical.Ip.ToString();
            if (candidates.Count > 0) return candidates[0].Ip.ToString();

            foreach (IPAddress address in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                    return address.ToString();
            }
        }
        catch
        {
            // ignore
        }
        return "127.0.0.1";
    }

    public string? GetRadminAddress() => GetVpnAddress("radmin");

    public string? GetHamachiAddress() => GetVpnAddress("hamachi");

    private static string? GetVpnAddress(string keyword)
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (!ni.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                    !ni.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;

                foreach (UnicastIPAddressInformation info in ni.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(info.Address))
                        return info.Address.ToString();
                }
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    private static bool IsVirtualAdapter(NetworkInterface ni)
    {
        string text = ni.Name + " " + ni.Description;
        string[] markers = ["radmin", "hamachi", "virtual", "virtualbox", "vmware", "hyper-v", "vethernet", "tap-windows", "wintun", "wireguard", "tailscale", "zerotier", "loopback", "bluetooth", "pseudo"];
        return markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<string?> GetPublicIpAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && _publicIp != null && DateTime.UtcNow - _publicIpFetchedAt < TimeSpan.FromMinutes(10))
            return _publicIp;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using HttpResponseMessage response = await _http.GetAsync("https://api.ipify.org?format=json", cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return _publicIp;
            string json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("ip", out JsonElement ip) && IPAddress.TryParse(ip.GetString(), out _))
            {
                _publicIp = ip.GetString();
                _publicIpFetchedAt = DateTime.UtcNow;
            }
        }
        catch
        {
            // Нет интернета или сервис недоступен — используем локальный адрес.
        }
        return _publicIp;
    }

    public string GetCachedPublicIp() => _publicIp ?? GetLocalAddress();
}
