using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

// One peer-authenticated connection on the disposable runner. No protocol parsing,
// logging or buffering beyond the current chunk. No TCP or external endpoint.
internal static class CommitLoss
{
    private sealed class Lost(bool? committed) : IOException
    {
        internal bool? Committed => committed;
    }

    internal static readonly Guid Run = new("8812e211-c94a-4926-b895-2973291598fe");
    internal static readonly Guid Root = new("28f8456a-64eb-42ad-aa1a-b9d9bee613cd");

    internal static async Task ExerciseAsync(string root, string cluster, Bootstrap store, string stamp)
    {
        var nonce = Guid.NewGuid();
        await using (var setup = await store.OpenAsync(stamp))
        {
            var now = DateTimeOffset.UnixEpoch;
            setup.Threads.Add(new ThreadRow { Id = Root, AgentId = "Loss", CreatedUtc = now, UpdatedUtc = now, ActiveRunId = Run });
            setup.Runs.Add(new RunRow { Id = Run, ThreadId = Root, Input = "Loss", Status = RunStatus.Running, StartedUtc = now, ToolCalls = 1 });
            setup.Add(new TaskRootRow { Root = Root, Policy = RecoveryStore.Policy });
            setup.Add(new MemberRow { Root = Root, Thread = Root });
            setup.Add(new TaskRunRow { Run = Run, Root = Root, Thread = Root, Episode = Guid.NewGuid(), OwnerNonce = nonce });
            setup.Messages.Add(Transcript.Write(new(Root, Run, 0, now, MessageRole.Assistant,
                [new ToolCallBlock("loss", "fixture", JsonElement.Parse("{}"))])));
            setup.ToolInvocations.Add(new InvocationRow { RunId = Run, CallId = "loss", Name = "fixture", Arguments = "{}", RequestedUtc = now });
            await setup.SaveChangesAsync();
        }

        foreach (var after in new[] { false, true })
        {
            var directory = Environment.GetEnvironmentVariable(after ? "AF_REPLY_SOCKET" : "AF_REQUEST_SOCKET") ?? "";
            var relay = new Bootstrap(directory, cluster);
            // Validate both private socket paths before binding.
            relay.RequirePrivateSocket();
            store.RequirePrivateSocket();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(Path.Join(directory, ".s.PGSQL.55432")));
            listener.Listen(1);
            var armed = false;
            async Task CutAsync()
            {
                using var peer = await listener.AcceptAsync(limit.Token);
                using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await server.ConnectAsync(new UnixDomainSocketEndPoint(Path.Join(root, ".s.PGSQL.55432")), limit.Token);
                using var client = new NetworkStream(peer);
                using var backend = new NetworkStream(server);
                async Task Forward(NetworkStream from, NetworkStream to, bool reply)
                {
                    var buffer = new byte[8192];
                    while (true)
                    {
                        var size = await from.ReadAsync(buffer, limit.Token);
                        if (size == 0) throw new EndOfStreamException();
                        if (Volatile.Read(ref armed) && reply == after) return;
                        await to.WriteAsync(buffer.AsMemory(0, size), limit.Token);
                    }
                }
                var requests = Forward(client, backend, false);
                var replies = Forward(backend, client, true);
                var cut = await Task.WhenAny(requests, replies);
                await cut;
                Assert.Same(after ? replies : requests, cut);
                await limit.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => after ? requests : replies);
            }

            var cut = CutAsync();
            await using var db = await relay.OpenAsync(stamp);
            await using var tx = await OwnershipProbe.EnterAsync(db);
            var owner = await db.Set<TaskRunRow>().SingleAsync(x => x.Run == Run);
            RelationalCheckpoint.RequireOwner(owner, nonce, leased: true);
            var calls = await db.ToolInvocations.Where(c => c.RunId == Run).ToListAsync();
            RelationalCheckpoint.Begin(calls, "loss", owner.StopRequested, static () => new InvalidOperationException());
            var mark = await RelationalCheckpoint.MarkAsync(db, Root, "Executing", new { nonce, calls },
                limit.Token, value => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))), Run, 0);
            await db.SaveChangesAsync();
            bool? proof = null;
            async ValueTask<bool> Prove(SqliteTaskWrite key)
            {
                await using var independent = await store.OpenAsync(stamp);
                await using var barrier = await OwnershipProbe.EnterAsync(independent);
                var outcome = await RelationalCheckpoint.ProveAsync(independent, key, TestContext.Current.CancellationToken);
                proof = outcome;
                return outcome;
            }

            // No other command is outstanding. Drop the next client write or the
            // first server response to COMMIT. Even proven Executing must throw.
            Volatile.Write(ref armed, true);
            var lost = await Assert.ThrowsAsync<Lost>(() => RelationalCheckpoint.CommitAsync(tx, mark,
                Prove, (_, committed) => new Lost(committed)).AsTask());
            await cut;
            Assert.Equal(after, proof);
            Assert.Equal(after, lost.Committed);
            await using var check = await store.OpenAsync(stamp);
            var persisted = await check.ToolInvocations.SingleAsync(c => c.RunId == Run);
            Assert.Equal(after ? InvocationStatus.Executing : InvocationStatus.Pending, persisted.Status);
            Assert.Null(persisted.Result);
        }
    }
}
