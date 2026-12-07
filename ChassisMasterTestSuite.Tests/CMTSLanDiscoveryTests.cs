using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Chassis_Master_Test_Suite.Communication.Remote;
using Xunit;
namespace ChassisMasterTestSuite.Tests;
public class CMTSLanDiscoveryTests
{
    private static string Response(string id = "request", string type = "cmts-android", bool auth = true,
        int port = CMTSRemoteConnectionUri.DefaultPort) => JsonSerializer.Serialize(new {
        v = 1, type = "device.discover", id, deviceId = "stable-id",
        payload = new { discoveryVersion = 1, deviceType = type, deviceLabel = "Phone", protoMin = 1, protoMax = 1, port, path = "/cmts/v1", authRequired = auth }
    });
    [Fact] public void AcceptsCorrelatedCompatibleIdentity()
    {
        var result = CMTSLanDiscovery.ParseResponse(Response(), "request", "192.168.1.2", 8787, "/cmts/v1");
        Assert.NotNull(result); Assert.Equal("stable-id", result.DeviceId); Assert.Equal("192.168.1.2", result.Host);
    }
    [Theory] [InlineData("other", "cmts-android", true)] [InlineData("request", "other-service", true)]
    public void RejectsUntrustedResponses(string id, string type, bool auth) => Assert.Null(CMTSLanDiscovery.ParseResponse(Response(id,type,auth), "request", "192.168.1.2", 8787, "/cmts/v1"));
    [Theory] [InlineData("{}")] [InlineData("null")] [InlineData("not-json")]
    public void RejectsMalformed(string json) => Assert.Null(CMTSLanDiscovery.ParseResponse(json,"request","host",8787,"/cmts/v1"));
    [Fact] public void DoesNotAcceptRedirectedEndpoint() => Assert.Null(CMTSLanDiscovery.ParseResponse(Response(),"request","host",1234,"/cmts/v1"));
    [Fact] public void OptionalModelIsShownAlongsideLabel()
    {
        var json = Response().Replace("\"deviceLabel\":\"Phone\"", "\"deviceLabel\":\"Phone\",\"deviceModel\":\"Samsung SM-N9860\"");
        var result = CMTSLanDiscovery.ParseResponse(json,"request","host",8787,"/cmts/v1");
        Assert.NotNull(result);
        Assert.Equal("Samsung SM-N9860", result.DisplayName);
        Assert.Contains("Samsung SM-N9860", result.ToString());
    }
    [Fact] public void OlderDevicesKeepTheirLabel()
    {
        var result = CMTSLanDiscovery.ParseResponse(Response(),"request","host",8787,"/cmts/v1");
        Assert.NotNull(result);
        Assert.Null(result.DeviceModel);
        Assert.Equal("Android 手机", result.DisplayName);
    }
    [Fact] public void OpenPersonalDeviceDoesNotRequireCredential()
    {
        var result = CMTSLanDiscovery.ParseResponse(Response(auth:false),"request","host",8787,"/cmts/v1");
        Assert.NotNull(result);
        Assert.False(result.AuthRequired);
    }

    [Theory]
    [InlineData("192.168.44.118", 24, "192.168.44.1", "192.168.44.254", 253)]
    [InlineData("172.20.10.5", 28, "172.20.10.1", "172.20.10.14", 13)]
    [InlineData("10.40.1.5", 30, "10.40.1.6", "10.40.1.6", 1)]
    public void PrivateSubnetPeers_KeepToTheActualSubnet(
        string local, int prefixLength, string first, string last, int count)
    {
        var address = IPAddress.Parse(local);

        var peers = CMTSLanDiscovery.GetPrivateSubnetPeers(address, prefixLength);

        Assert.Equal(count, peers.Count);
        Assert.Equal(IPAddress.Parse(first), peers[0]);
        Assert.Equal(IPAddress.Parse(last), peers[^1]);
        Assert.DoesNotContain(address, peers);
    }

    [Theory]
    [InlineData("192.168.44.118", 23)]
    [InlineData("192.168.44.118", 31)]
    [InlineData("192.168.44.0", 24)]
    [InlineData("192.168.44.255", 24)]
    [InlineData("169.254.44.118", 24)]
    [InlineData("100.64.44.118", 24)]
    [InlineData("127.0.0.1", 24)]
    [InlineData("192.0.2.118", 24)]
    [InlineData("fd00::1", 24)]
    public void PrivateSubnetPeers_SkipUnsuitableAddresses(string local, int prefixLength)
    {
        Assert.Empty(CMTSLanDiscovery.GetPrivateSubnetPeers(IPAddress.Parse(local), prefixLength));
    }

    [Theory]
    [InlineData(false, "cmts-android", true)]
    [InlineData(false, "other-service", false)]
    [InlineData(true, "cmts-android", true)]
    public async Task SearchCandidates_UsesSubnetOnlyWhenNeededAndValidatesDevice(
        bool alreadyKnown, string deviceType, bool shouldFind)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var endpoint = (Host: "127.0.0.1", Port: port, Path: CMTSRemoteConnectionUri.DefaultPath);
        var server = ReplyToProbeAsync(listener, port, deviceType, timeout.Token);
        var usedSubnet = false;

        var devices = await CMTSLanDiscovery.SearchCandidatesAsync(alreadyKnown ? [endpoint] : [], () =>
        {
            usedSubnet = true;
            return [endpoint];
        }, timeout.Token);
        await server;

        Assert.Equal(!alreadyKnown, usedSubnet);
        if (shouldFind)
        {
            var device = Assert.Single(devices);
            Assert.Equal("stable-id", device.DeviceId);
            Assert.Equal("A576", device.DisplayName);
            Assert.Equal(port, device.Port);
            Assert.False(device.AuthRequired);
        }
        else
        {
            Assert.Empty(devices);
        }
    }

    [Fact]
    public async Task SearchCandidates_StopsBeforeSubnetWhenCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CMTSLanDiscovery.SearchCandidatesAsync(
            [], () => throw new InvalidOperationException("Cancelled search must skip the subnet"), cancelled.Token));
    }

    private static async Task ReplyToProbeAsync(TcpListener listener, int port, string deviceType, CancellationToken ct)
    {
        using var connection = await listener.AcceptTcpClientAsync(ct);
        using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("GET /cmts/v1 HTTP/1.1", await reader.ReadLineAsync(ct));
        const string keyHeader = "Sec-WebSocket-Key:";
        string? key = null;
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
        {
            if (line.StartsWith(keyHeader, StringComparison.OrdinalIgnoreCase))
                key = line[keyHeader.Length..].Trim();
        }
        Assert.NotNull(key);
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), ct);

        using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
        var buffer = new byte[4096];
        var request = await socket.ReceiveAsync(buffer.AsMemory(), ct);
        Assert.True(request.EndOfMessage);
        using var message = JsonDocument.Parse(buffer.AsMemory(0, request.Count));
        Assert.Equal("device.discover", message.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, message.RootElement.GetProperty("v").GetInt32());
        var json = Response(message.RootElement.GetProperty("id").GetString()!, deviceType, auth: false, port: port)
            .Replace("\"deviceLabel\":\"Phone\"", "\"deviceLabel\":\"A576\",\"deviceModel\":\"A576\"");
        await socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, true, ct);
    }
}
