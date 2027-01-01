using Hermes.Core;

namespace Hermes.Storage.Tests;

public sealed class BundleAdmissionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BundleAppendChecksTheChatAndRouteInsideTheWriterBeforeSavingAnything(bool routeOnly)
    {
        var root = Directory.CreateTempSubdirectory("HermesBundleWriter-");
        try
        {
            var database = Path.Combine(root.FullName, "conversations.db");
            using var store = new SessionStore(database);
            using var rival = new SessionStore(database);
            var first = new SessionRoute("first", "synthetic origin");
            var chat = store.CreateBound(null, null, "model", first);
            if (routeOnly)
            {
                rival.ChangeDestination(chat.Id, first, "model", 0, new("second", "other origin"), "model");
                Assert.Equal(chat, store.Get(chat.Id));
            }
            else rival.Append(chat.Id, new("user", "newer pending question"));

            ChatMessage[] messages = [new("system", "enrollment"), new("user", "private guide")];
            Assert.Throws<InvalidOperationException>(() => store.AppendBatch(chat.Id, messages, null,
                new(true, true, true), "Do not publish", chat, first));
            Assert.Equal("New chat", store.Get(chat.Id)!.Title);
            Assert.Equal(routeOnly ? [] : ["newer pending question"], store.Messages(chat.Id).Select(x => x.Content));
            var (current, route) = store.Destination(chat.Id);
            var held = rival.EnqueueInput(chat.Id, "held", []);
            Assert.Throws<InvalidOperationException>(() =>
                store.AppendBatch(chat.Id, messages, null, null, null, current, route));
            Assert.Equal(held.Id, Assert.Single(store.QueuedInputs(chat.Id)).Id);
            rival.RemoveQueuedInput(chat.Id, held.Id);
            var result = store.AppendBatch(chat.Id, messages, null, null, null, current, route);
            Assert.Equal("private guide", result[^1].Content);
        }
        finally { root.Delete(true); }
    }
}
