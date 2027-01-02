namespace AgentFletch.Storage.Sqlite;

internal static class TaskTransition
{
    internal static void Advance(TaskRootRow header, TaskImage image)
    {
        header.Version = image.Version;
        header.ChangeSequence = image.Sequence;
        header.Paused = image.Paused;
        header.WakeCompletion = image.Wake.Completion;
        header.WakeClarification = image.Wake.Clarification;
        header.NextCreation = image.CreationOrder.Count;
        header.NextPosition = image.NextPosition;
        header.NextAdmission = image.AdmissionOrder.Count;
    }

    internal static void UpdateOwner(TaskRunRow active, TaskChange change)
    {
        var image = change.Next;
        active.StopRequested = image.Stops.Contains(active.Run);
        active.EffectHold = image.Holds.Contains(active.Run);
        if (change.Recovery?.RunId == active.Run)
            active.RecoveryOperation = change.Operation;
    }

    private static string Kind(TaskChange c) => c.ExpectedVersion == null ? "CreateRoot" : c.Clearance != null ? "ClearEffectHold" :
        c.Recovery != null ? "Recover" : c.Claim != null ? "Admit" : c.Terminal != null ? "Settle" : c.Authorization != null ? "Authorize" : "Transition";

    internal static void Verify(StampRow actual, TaskChange change)
    {
        var expected = Evidence(change);
        if (RelationalCheckpoint.Key(actual) != RelationalCheckpoint.Key(expected) ||
            actual.ObservationDigest != expected.ObservationDigest)
            throw new InvalidDataException("Inconsistent delegation data.");
    }

    internal static StampRow Evidence(TaskChange c)
    {
        var image = c.Next;
        var obs = c.Recovery ?? c.Clearance;
        var run = c.Claim?.Run.Id ?? c.Terminal?.Id ?? c.Authorization ?? obs?.RunId;
        return new StampRow
        {
            Root = c.RootId,
            Operation = c.Operation,
            Version = image.Version,
            ChangeSequence = image.Sequence,
            Kind = Kind(c),
            Run = run,
            Revision = run.HasValue ? image.Owners[run.Value].Revision : null,
            ObservationDigest = obs == null ? null : TaskEvidence.Digest(obs),
            Digest = TaskEvidence.Digest(new
            {
                c.Operation,
                c.RootId,
                c.ExpectedVersion,
                c.Expected?.Thread,
                c.Expected?.PendingInputs,
                c.Create,
                c.Claim?.Run,
                c.Claim?.Lease,
                Inputs = c.Claim?.Inputs.Select(Transcript.Write),
                c.Terminal,
                Final = c.Final == null ? null : Transcript.Write(c.Final),
                Pairs = c.InterruptedPairs.Select(Transcript.Write),
                image.Version,
                image.Sequence,
                image.Policy,
                image.Paused,
                image.Wake,
                image.NextPosition,
                Tasks = image.CreationOrder.Select(id => new
                {
                    image.Nodes[id].Task,
                    image.Nodes[id].Reserved,
                    image.Nodes[id].Closing,
                    Frozen = image.Nodes[id].FrozenHistory.Select(Transcript.Write)
                }),
                Items = image.Published.Values.OrderBy(x => x.Position),
                Receipts = image.AdmissionOrder.Select(id => image.Receipts[id]),
                Answers = image.Answered.OrderBy(x => x.Key),
                Authorized = image.Authorized.Order(),
                Retired = image.Retired.Order(),
                Requested = image.Requested.Order(),
                Attached = image.Attached.Order(),
                Stops = image.Stops.Order(),
                Holds = image.Holds.Order(),
                Owners = image.Owners.OrderBy(x => x.Key)
            })
        };
    }
}
