using SimpleChat.Models;
using SimpleChat.Persistence;

namespace SimpleChat.Tests;

public class HistoryInventoryTests
{
    [Fact]
    public void PagesAndReplayRequestsArePeerScopedAndExcludeLegacyPrivateOrPendingHistory()
    {
        using var db = new AppDatabase(":memory:");
        var history = new MessageHistory(db);
        void Enqueue(string peer, string id) => history.Enqueue(new ChatMessage
        { PeerId = peer, Id = id, Direction = MessageDirection.Outbound, Type = ChatMessageType.Text, Body = id });

        const string peer = "known";
        var expected = new List<string>();
        for (int i = 0; i < HistoryOffer.PageSize + 2; i++)
        {
            var id = $"m{i}";
            Enqueue(peer, id);
            Assert.True(history.MarkSent(id, peer, canOffer: true));
            expected.Add(id);
        }
        Enqueue(peer, "legacy"); history.MarkSent("legacy", peer);
        Enqueue(peer, "local"); history.MarkSent("local", peer, true); history.DeleteMessage("local", peer);
        Enqueue(peer, "queued");
        Enqueue("other", "only-other"); history.MarkSent("only-other", "other", true);
        var first = history.GetOffer(peer, false, 0);
        var second = history.GetOffer(peer, false, first.Cursor);
        Assert.Equal(HistoryOffer.PageSize, first.Ids.Length);
        Assert.Equal(expected, first.Ids.Concat(second.Ids));
        Assert.Empty(history.GetOffer(peer, false, second.Cursor).Ids);
        Assert.False(history.RequeueRequested(peer, ["only-other", "local", "legacy", "queued"]));
        Assert.True(history.RequeueRequested(peer, [expected[0]]));
        Assert.False(history.GetMessage("only-other", "other")!.IsPending);
        Assert.True(history.GetMessage(expected[0], peer)!.IsPending);
    }

    [Fact]
    public void PrivateTombstonesSuppressContentRequestsWithoutHidingSharedDeletes()
    {
        using var db = new AppDatabase(":memory:");
        var history = new MessageHistory(db);
        const string peer = "contact";
        history.TryInsertReceived(new ChatMessage { Id = "private", PeerId = peer, Direction = MessageDirection.Inbound });
        history.DeleteMessage("private", peer);
        history.ApplyRemoteDeletion("shared", peer);
        history.ApplyRemoteDeletion("other-peer-id", "other");
        string[] ids = ["shared", "private", "other-peer-id", "absent"];
        Assert.Equal(new[] { "other-peer-id", "absent" },
            history.MissingFromOffer(peer, new HistoryOffer { Ids = ids }));
        Assert.Equal(new[] { "private", "other-peer-id", "absent" },
            history.MissingFromOffer(peer, new HistoryOffer { Deletions = true, Ids = ids }));
        Assert.Equal(new[] { "shared" }, history.GetOffer(peer, true, 0).Ids);
    }
}
