using System.Buffers.Binary;
using System.Collections.Concurrent;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public class NotificationSoundsTests
{
    [Fact]
    public void BuildShipsTwoDistinctNonSilentPcmWaves()
    {
        byte[] ReadWave(string name)
        {
            var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", name));
            Assert.True(bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8));
            Assert.True(bytes.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8));
            Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(20))); // PCM
            Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(22))); // mono
            Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(34)));
            Assert.True(bytes.AsSpan(36, 4).SequenceEqual("data"u8));
            Assert.Equal(bytes.Length - 44, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(40)));
            Assert.True(bytes.AsSpan(44).ContainsAnyExcept((byte)0));
            return bytes;
        }
        Assert.False(ReadWave("message.wav").AsSpan().SequenceEqual(ReadWave("file-request.wav")));
    }

    [Fact]
    public async Task BusyPlayerPrioritizesFilePromptAndBoundsBurstOfMessages()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = lifetime.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var played = new ConcurrentQueue<NotificationCue>();
        var player = new NotificationSounds(async (cue, token) =>
        {
            played.Enqueue(cue);
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        }, ct);
        var playback = player.NotifyAsync(NotificationCue.Message);
        await started.Task.WaitAsync(ct);
        for (var i = 0; i < 50; i++) _ = player.NotifyAsync(NotificationCue.Message);
        _ = player.NotifyAsync(NotificationCue.FileRequest);
        release.SetResult();
        await playback.WaitAsync(ct);
        Assert.Equal(new[] { NotificationCue.Message, NotificationCue.FileRequest, NotificationCue.Message,
            NotificationCue.Message, NotificationCue.Message, NotificationCue.Message }, played);
    }
}
