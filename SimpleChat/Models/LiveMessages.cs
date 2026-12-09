using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Input;
using SkiaSharp;

namespace SimpleChat.Models;

public enum LiveKind { Screen, Voice }
public enum LivePhase { Idle, Outgoing, Incoming, Active }
public enum ControlPhase { Off, Requested, Granted }
public enum LiveSignal { Offer, Accept, End, ControlRequest, ControlGrant, ControlRelease }
public enum RemoteInputKind { Move, LeftDown, LeftUp, RightDown, RightUp, MiddleDown, MiddleUp, Wheel, KeyDown, KeyUp, Reset }

public sealed record LiveSessionState(Guid SessionId, LivePhase Phase, bool IsInitiator, ControlPhase Control);
public sealed record LiveInvite(string PeerId, string DisplayName, LiveKind Kind, bool IsControlRequest);
public sealed record RemoteInput([property: JsonRequired] RemoteInputKind Kind, double X = 0, double Y = 0, int Value = 0);

// These messages exist only on the current negotiated socket. They never enter
// the chat history, delivery queue, or reconnect inventory.
public abstract class LiveMessage : ProtocolMessage
{
    public required Guid SessionId { get; init; }
}

public sealed class LiveSignalMessage : LiveMessage
{
    public required LiveKind Kind { get; init; }
    public required LiveSignal Signal { get; init; }
    public Guid ControlId { get; init; }
    // Optional on a voice End. Never send endpoint names, IDs, or Windows error text to a peer.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AudioDeviceFailed { get; init; }
}

public sealed class ScreenDataMessage : LiveMessage
{
    [JsonConverter(typeof(LiveScreenBytesConverter))]
    public required byte[] Data { get; init; }
}

public sealed class VoiceDataMessage : LiveMessage
{
    [JsonConverter(typeof(LiveVoiceBytesConverter))]
    public required byte[] Data { get; init; }
}

public sealed class RemoteInputMessage : LiveMessage
{
    public required Guid ControlId { get; init; }
    public required RemoteInput Input { get; init; }
}

internal static class LiveLimits
{
    public const int MaxScreenWidth = 1280, MaxScreenHeight = 720, MaxScreenBytes = 512 * 1024;
    public const int VoiceSampleRate = 16000, VoiceFrameBytes = 640; // mono PCM16LE, 20 ms

    public static bool IsValidScreen(byte[]? data)
    {
        if (data is not { Length: >= 4 and <= MaxScreenBytes } || data[0] != 0xff || data[1] != 0xd8)
            return false;
        // Check the codec and dimensions without decompressing untrusted pixels.
        using var encoded = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(encoded);
        return codec is { EncodedFormat: SKEncodedImageFormat.Jpeg, Info.Width: > 0 and <= MaxScreenWidth,
            Info.Height: > 0 and <= MaxScreenHeight };
    }

    public static bool IsValidVoice(byte[]? data) => data?.Length == VoiceFrameBytes;

    public static bool IsValidInput(RemoteInput? input) => input is { X: >= 0 and <= 1, Y: >= 0 and <= 1 } &&
        input.Kind switch
        {
            RemoteInputKind.KeyDown or RemoteInputKind.KeyUp =>
                input.Value > 0 && Enum.IsDefined((PhysicalKey)input.Value),
            RemoteInputKind.Wheel => input.Value is >= -1200 and <= 1200 and not 0,
            _ => Enum.IsDefined(input.Kind) && input.Value == 0
        };
}

internal abstract class LiveBytesConverter(int min, int max) : JsonConverter<byte[]>
{
    public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String ||
            (reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length) > (max + 2) / 3 * 4 ||
            !reader.TryGetBytesFromBase64(out var bytes) || bytes.Length < min || bytes.Length > max)
            throw new JsonException("Invalid live media packet.");
        return bytes;
    }

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
    {
        if (value.Length < min || value.Length > max) throw new JsonException("Invalid live media packet.");
        writer.WriteBase64StringValue(value);
    }
}

internal sealed class LiveVoiceBytesConverter() : LiveBytesConverter(LiveLimits.VoiceFrameBytes, LiveLimits.VoiceFrameBytes);
internal sealed class LiveScreenBytesConverter() : LiveBytesConverter(4, LiveLimits.MaxScreenBytes);
