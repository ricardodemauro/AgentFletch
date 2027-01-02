using AgentFletch.Storage.Sqlite;

namespace AgentFletch.IntegrationTests;

public sealed class CheckpointRaceTests
{
    [Fact]
    public async Task WriterBarrierProvesExactStampAndSerializesCompetingClaims()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = await SqliteAgentStore.OpenAsync(folder.FullName, token);
            var race = new CheckpointRace(() => Task.FromResult<ConversationModel>(store.OpenContext()),
                db => db.Database.BeginTransactionAsync(token),
                row => store.ProveTaskWriteAsync(new(row.Operation, row.Root, row.ChangeSequence, row.Version,
                    row.Kind, row.Run, row.Revision, row.Digest), token).AsTask(),
                _ => Task.CompletedTask);
            await race.ExerciseAsync();
            await using var reopened = (await SqliteAgentStore.OpenAsync(folder.FullName, token)).OpenContext();
            await CheckpointRace.ReopenAsync(reopened);
        }
        finally { folder.Delete(true); }
    }
}
