using System.Net;
using Reign;

namespace SimpleChat.Networking;

public sealed class PortMapper : IAsyncDisposable
{
    private sealed record MappingState(OpenedNATDevice? Device = null, string? Status = null, string? Error = null);
    private volatile MappingState _state = new();
    private readonly Func<int, CancellationToken, Task<OpenedNATDevice>> _open;

    public PortMapper() : this((port, ct) => NATUtils.OpenPortAsync(
        openTCP: true, openUDP: false, port, lifetimeInSeconds: 3600, desc: "SimpleChat", token: ct)) { }

    internal PortMapper(Func<int, CancellationToken, Task<OpenedNATDevice>> open) => _open = open;

    public string? ExternalEndpoint => _state.Device is { } device ? $"{device.externalAddress}:{device.PublicTcpPort}" : null;
    public string? StatusMessage => _state.Status;
    public bool IsMapped => _state.Device is not null;
    public int? PublicPort => _state.Device?.PublicTcpPort;
    internal IPAddress? LocalAddress => _state.Device?.localAddress;
    public string? ErrorMessage => _state.Error;

    internal void SetListening(int port, bool mappingEnabled) => _state = new(Status: mappingEnabled
        ? $"Listening on local port {port}. Checking router port mapping…"
        : $"Listening on local port {port}.");

    public async Task TryMapAsync(int localPort, CancellationToken ct = default)
    {
        try
        {
            var device = await _open(localPort, ct).ConfigureAwait(false);
            _state = new(device, "NAT port mapping active.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _state = new(Status: $"NAT mapping failed. Listening on local port {localPort}. " +
                "Forward this port manually on your router if peers are outside your LAN.", Error: ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_state.Device is not { } device)
            return;

        try
        {
            await NATUtils.ClosePortAsync(device).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup
        }
        finally
        {
            _state = new();
        }
    }
}
