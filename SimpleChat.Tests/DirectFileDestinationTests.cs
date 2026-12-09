using SimpleChat.Services;

namespace SimpleChat.Tests;

public sealed class DirectFileDestinationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviousFileIsNotReplacedUntilCommit(bool commit)
    {
        var root = Directory.CreateTempSubdirectory("SimpleChatFileDestination-");
        try
        {
            var path = Path.Combine(root.FullName, "selected.bin");
            await File.WriteAllBytesAsync(path, [9, 8, 7]);
            await using (var pending = DirectFileDestinationFactory.ForPath(path))
            {
                await pending.Stream.WriteAsync(new byte[] { 1, 2 });
                Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(path));
                if (commit)
                    await pending.CommitAsync(default);
                else
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.CommitAsync(new CancellationToken(true)));
            }
            Assert.Equal(commit ? new byte[] { 1, 2 } : new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(path));
            Assert.Single(root.GetFiles());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task AbortedNewDestinationLeavesNoFileOrPartial()
    {
        var root = Directory.CreateTempSubdirectory("SimpleChatAbortedFile-");
        try
        {
            await using (var pending = DirectFileDestinationFactory.ForPath(Path.Combine(root.FullName, "new.bin")))
                await pending.Stream.WriteAsync(new byte[] { 9 });
            Assert.Empty(root.EnumerateFileSystemInfos());
        }
        finally { root.Delete(true); }
    }
}
