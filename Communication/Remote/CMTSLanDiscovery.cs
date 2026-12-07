using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
namespace Chassis_Master_Test_Suite.Communication.Remote;

public sealed record CMTSDiscoveredDevice(string DeviceId, string Label, string Host, int Port, string Path, string? DeviceModel = null, bool AuthRequired = true)
{
    public string DisplayName => string.IsNullOrWhiteSpace(DeviceModel) ? "Android 手机" : DeviceModel;
    public override string ToString() => DisplayName;
}

public static class CMTSLanDiscovery
{
    public static async Task<IReadOnlyList<CMTSDiscoveredDevice>> SearchAsync(
        IEnumerable<string>? knownHosts, CancellationToken ct, bool includeSubnetFallback = false)
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .ToArray();
        var hosts = new HashSet<string>(knownHosts ?? []);
        foreach (var nic in interfaces)
            foreach (var gateway in nic.GetIPProperties().GatewayAddresses)
                if (gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any))
                    hosts.Add(gateway.Address.ToString());

        var knownEndpoints = hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Take(32).Select(DefaultEndpoint);
        var advertised = await CMTSMdnsDiscovery.DiscoverAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        var preferred = knownEndpoints.Concat(advertised).Distinct().Take(64).ToArray();
        return await SearchCandidatesAsync(preferred,
            includeSubnetFallback ? GetActiveSubnetEndpoints : null, ct).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<CMTSDiscoveredDevice>> SearchCandidatesAsync(
        IReadOnlyList<(string Host, int Port, string Path)> preferred,
        Func<IEnumerable<(string Host, int Port, string Path)>>? getSubnetEndpoints, CancellationToken ct)
    {
        var devices = await ProbeCandidatesAsync(preferred, subnetProbe: false, ct).ConfigureAwait(false);
        if (devices.Length > 0 || getSubnetEndpoints is null)
            return devices;

        return await ProbeCandidatesAsync(getSubnetEndpoints().Except(preferred), subnetProbe: true, ct).ConfigureAwait(false);
    }

    private static (string Host, int Port, string Path) DefaultEndpoint(string host) =>
        (host, CMTSRemoteConnectionUri.DefaultPort, CMTSRemoteConnectionUri.DefaultPath);

    private static IEnumerable<(string Host, int Port, string Path)> GetActiveSubnetEndpoints()
    {
        // Prefer the current Wi-Fi subnet with an on-link gateway.
        var lanAdapters = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .Where(nic => nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx)
            .OrderByDescending(nic => nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);

        foreach (var nic in lanAdapters)
        {
            var properties = nic.GetIPProperties();
            var gateways = properties.GatewayAddresses.Select(gateway => gateway.Address).ToHashSet();
            foreach (var local in properties.UnicastAddresses)
            {
                var peers = GetPrivateSubnetPeers(local.Address, local.PrefixLength);
                if (peers.Any(gateways.Contains))
                    return peers.Select(peer => DefaultEndpoint(peer.ToString()));
            }
        }

        return [];
    }

    internal static IReadOnlyList<IPAddress> GetPrivateSubnetPeers(IPAddress address, int prefixLength)
    {
        // Home routers and mobile hotspots commonly fit this limit of at most 253 peers.
        if (address.AddressFamily != AddressFamily.InterNetwork || prefixLength is < 24 or > 30)
            return [];

        var bytes = address.GetAddressBytes();
        var isPrivate = bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
        if (!isPrivate)
            return [];

        var local = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var mask = uint.MaxValue << (32 - prefixLength);
        var network = local & mask;
        var broadcast = network | ~mask;
        if (local == network || local == broadcast)
            return [];

        var peers = new List<IPAddress>();
        for (var peer = network + 1; peer < broadcast; peer++)
        {
            if (peer == local)
                continue;
            BinaryPrimitives.WriteUInt32BigEndian(bytes, peer);
            peers.Add(new IPAddress(bytes));
        }
        return peers;
    }

    private static async Task<CMTSDiscoveredDevice[]> ProbeCandidatesAsync(
        IEnumerable<(string Host, int Port, string Path)> candidates, bool subnetProbe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(subnetProbe ? 8 : 6));
        using var limit = new SemaphoreSlim(subnetProbe ? 32 : 4);
        using var direct = subnetProbe
            ? new HttpMessageInvoker(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            : null;
        var results = await Task.WhenAll(candidates.Select(async candidate =>
        {
            var entered = false;
            try
            {
                await limit.WaitAsync(deadline.Token).ConfigureAwait(false);
                entered = true;
                return await ProbeAsync(candidate.Host, candidate.Port, candidate.Path, direct, deadline.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
            finally { if (entered) limit.Release(); }
        })).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return results.OfType<CMTSDiscoveredDevice>().DistinctBy(d => d.DeviceId).ToArray();
    }

    public static Task<CMTSDiscoveredDevice?> ProbeAsync(string host, int port, string path, CancellationToken ct) =>
        ProbeAsync(host, port, path, direct: null, ct);

    private static async Task<CMTSDiscoveredDevice?> ProbeAsync(
        string host, int port, string path, HttpMessageInvoker? direct, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(direct is null ? 3000 : 900));
        using var ws = new ClientWebSocket();
        try
        {
            await ws.ConnectAsync(new UriBuilder("ws", host, port, path).Uri, direct, timeout.Token);
            var id = Guid.NewGuid().ToString("N");
            var request = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, type = "device.discover", id, payload = new { } });
            await ws.SendAsync(request.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
            var data = new byte[8192];
            var used = 0;
            ValueWebSocketReceiveResult part;
            do
            {
                if (used == data.Length) return null;
                part = await ws.ReceiveAsync(data.AsMemory(used), timeout.Token);
                if (part.MessageType != WebSocketMessageType.Text) return null;
                used += part.Count;
            } while (!part.EndOfMessage);
            return ParseResponse(Encoding.UTF8.GetString(data, 0, used), id, host, port, path);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ArgumentException or JsonException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    public static CMTSDiscoveredDevice? ParseResponse(string json, string requestId, string host, int port, string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var p = r.GetProperty("payload");
            if (r.GetProperty("v").GetInt32() != 1 || r.GetProperty("type").GetString() != "device.discover" ||
                r.GetProperty("id").GetString() != requestId || p.GetProperty("discoveryVersion").GetInt32() != 1 ||
                p.GetProperty("deviceType").GetString() != "cmts-android" ||
                p.GetProperty("protoMin").GetInt32() > 1 || p.GetProperty("protoMax").GetInt32() < 1 ||
                p.GetProperty("port").GetInt32() != port || p.GetProperty("path").GetString() != path) return null;
            var deviceId = r.GetProperty("deviceId").GetString();
            var label = p.GetProperty("deviceLabel").GetString();
            if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 128 || label?.Length > 128) return null;
            var model = p.TryGetProperty("deviceModel", out var modelValue) && modelValue.ValueKind == JsonValueKind.String ? modelValue.GetString() : null;
            if (model?.Length > 128) return null;
            return new(deviceId, label ?? "CMTS Android", host, port, path, model, p.GetProperty("authRequired").GetBoolean());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException) { return null; }
    }
}
