using System.Net;
using Reign;

namespace SimpleChat.Networking;

public sealed class PortMapper : IAsyncDisposable
{
    private OpenedNATDevice? _device;

    public string? ExternalEndpoint { get; private set; }
    public string? StatusMessage { get; private set; }
    public bool IsMapped { get; private set; }
    public int? PublicPort => IsMapped ? _device?.PublicTcpPort : null;
    public string? ErrorMessage { get; private set; }

    public async Task TryMapAsync(int localPort, CancellationToken ct = default)
    {
        try
        {
            _device = await NATUtils.OpenPortAsync(
                openTCP: true,
                openUDP: false,
                port: localPort,
                lifetimeInSeconds: 3600,
                desc: "SimpleChat",
                token: ct).ConfigureAwait(false);

            var publicPort = _device.PublicTcpPort;
            ExternalEndpoint = $"{_device.externalAddress}:{publicPort}";
            IsMapped = true;
            StatusMessage = "NAT port mapping active.";
            ErrorMessage = null;
        }
        catch (Exception ex)
        {
            IsMapped = false;
            ExternalEndpoint = null;
            ErrorMessage = ex.Message;
            StatusMessage =
                $"NAT mapping failed. Listening on local port {localPort}. " +
                "Forward this port manually on your router if peers are outside your LAN.";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_device is null)
            return;

        try
        {
            await NATUtils.ClosePortAsync(_device).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup
        }
        finally
        {
            _device = null;
            IsMapped = false;
        }
    }
}
