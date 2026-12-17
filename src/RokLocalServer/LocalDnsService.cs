using System.Net;
using System.Net.Sockets;

// Answers test-client DNS requests with loopback addresses. Names and packet
// contents are never logged or stored.
public sealed class LocalDnsService(ILogger<LocalDnsService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ipv4 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 15353));
        using var ipv6 = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 15353));
        logger.LogInformation("Local DNS ready on loopback UDP 15353");
        await Task.WhenAll(Serve(ipv4, stoppingToken), Serve(ipv6, stoppingToken));
    }

    private static async Task Serve(UdpClient socket, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            UdpReceiveResult request;
            try { request = await socket.ReceiveAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
            var response = Answer(request.Buffer);
            if (response is not null)
                await socket.SendAsync(response, request.RemoteEndPoint, stoppingToken);
        }
    }

    internal static byte[]? Answer(byte[] query)
    {
        if (query.Length < 18 || query[4] != 0 || query[5] != 1) return null;
        var position = 12;
        while (position < query.Length)
        {
            var labelLength = query[position++];
            if (labelLength == 0) break;
            if (labelLength > 63 || position + labelLength >= query.Length) return null;
            position += labelLength;
        }
        if (position + 4 > query.Length) return null;
        var type = (query[position] << 8) | query[position + 1];
        var questionEnd = position + 4;
        var address = type switch
        {
            1 => IPAddress.Loopback.GetAddressBytes(),
            28 => IPAddress.IPv6Loopback.GetAddressBytes(),
            _ => null
        };
        var answer = new byte[questionEnd + (address is null ? 0 : 12 + address.Length)];
        Array.Copy(query, answer, questionEnd);
        answer[2] = 0x81;
        answer[3] = 0x80;
        answer[6] = 0;
        answer[7] = address is null ? (byte)0 : (byte)1;
        Array.Clear(answer, 8, 4);
        if (address is not null)
        {
            var offset = questionEnd;
            answer[offset++] = 0xC0; answer[offset++] = 0x0C;
            answer[offset++] = 0; answer[offset++] = (byte)type;
            answer[offset++] = 0; answer[offset++] = 1;
            answer[offset++] = 0; answer[offset++] = 0;
            answer[offset++] = 0; answer[offset++] = 60;
            answer[offset++] = 0; answer[offset++] = (byte)address.Length;
            Array.Copy(address, 0, answer, offset, address.Length);
        }
        return answer;
    }
}
