using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SimpleChat.Models;

namespace SimpleChat.Networking;

public static class MessageFramer
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static byte[] Encode(ProtocolMessage message, AesCipher? cipher = null)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        var payload = cipher is null ? json : cipher.Encrypt(json);
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
        return frame;
    }

    public static ProtocolMessage Decode(byte[] payload, AesCipher? cipher = null)
    {
        var json = cipher is null ? payload : cipher.Decrypt(payload);
        var message = JsonSerializer.Deserialize<ProtocolMessage>(json, JsonOptions);
        return message ?? throw new InvalidDataException("Failed to deserialize protocol message.");
    }

    public static async Task WriteFrameAsync(NetworkStream stream, ProtocolMessage message, AesCipher? cipher, CancellationToken ct)
    {
        var frame = Encode(message, cipher);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<ProtocolMessage?> ReadFrameAsync(NetworkStream stream, AesCipher? cipher, CancellationToken ct,
        int maxPayloadBytes = int.MaxValue)
    {
        var lengthBuffer = new byte[4];
        if (!await ReadExactAsync(stream, lengthBuffer, ct).ConfigureAwait(false))
            return null;

        var length = BinaryPrimitives.ReadInt32BigEndian(lengthBuffer);
        if (length < 0 || length > maxPayloadBytes)
            throw new InvalidDataException("Invalid frame length.");

        var payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;

        return Decode(payload, cipher);
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    public static string ToDebugString(byte[] payload) => Encoding.UTF8.GetString(payload);
}
