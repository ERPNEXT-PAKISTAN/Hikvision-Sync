using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HikvisionSync.Core;

public sealed class HikvisionDiscovery
{
    public async Task<IReadOnlyList<string>> DiscoverAsync(
        CancellationToken cancellationToken,
        TimeSpan? probeTimeout = null)
    {
        var timeout = probeTimeout ?? TimeSpan.FromMilliseconds(350);
        var hosts = await GetSubnetHostsAsync(cancellationToken);
        var found = new List<string>();
        var gate = new SemaphoreSlim(32);
        var tasks = hosts.Select(async host =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                using var http = new HttpClient { Timeout = timeout };
                using var response = await http.GetAsync(
                    $"http://{host}/ISAPI/System/deviceInfo",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                var digestChallenge = response.Headers.WwwAuthenticate.Any(x =>
                    x.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase));
                if (response.IsSuccessStatusCode || digestChallenge)
                    lock (found) found.Add(host);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        return found.OrderBy(x => x, IpAddressComparer.Instance).ToArray();
    }

    private static async Task<IReadOnlyList<string>> GetSubnetHostsAsync(CancellationToken cancellationToken)
    {
        var hosts = new List<string>();
        foreach (var netInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (netInterface.OperationalStatus != OperationalStatus.Up ||
                netInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var address in netInterface.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;
                var ip = address.Address.GetAddressBytes();
                var mask = address.IPv4Mask?.GetAddressBytes();
                if (mask is null || mask.Length != 4)
                    continue;
                var ipValue = (uint)((ip[0] << 24) | (ip[1] << 16) | (ip[2] << 8) | ip[3]);
                var maskValue = (uint)((mask[0] << 24) | (mask[1] << 16) | (mask[2] << 8) | mask[3]);
                var network = ipValue & maskValue;
                var hostCount = (~maskValue) & 0xffffffff;
                var start = hostCount > 254 ? 1u : 1u;
                var end = hostCount > 254 ? 254u : hostCount - 1u;
                for (var i = start; i <= end && i < hostCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var hostValue = network + i;
                    var candidate = new IPAddress(new[]
                    {
                        (byte)((hostValue >> 24) & 255),
                        (byte)((hostValue >> 16) & 255),
                        (byte)((hostValue >> 8) & 255),
                        (byte)(hostValue & 255)
                    }).ToString();
                    if (!hosts.Contains(candidate))
                        hosts.Add(candidate);
                }
            }
        }
        await Task.CompletedTask;
        return hosts;
    }

    private sealed class IpAddressComparer : IComparer<string>
    {
        public static readonly IpAddressComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (x is null) return y is null ? 0 : -1;
            if (y is null) return 1;
            var left = IPAddress.Parse(x).GetAddressBytes();
            var right = IPAddress.Parse(y).GetAddressBytes();
            for (var i = 0; i < 4; i++)
            {
                var comparison = left[i].CompareTo(right[i]);
                if (comparison != 0)
                    return comparison;
            }
            return 0;
        }
    }
}
