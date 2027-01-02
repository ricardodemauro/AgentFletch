namespace AgentFletch.Storage.Sqlite;

internal sealed class TaskRootRow
{
    public Guid Root { get; set; }
    public bool Factory { get; set; }
    public bool Paused { get; set; }
    public bool WakeCompletion { get; set; }
    public bool WakeClarification { get; set; }
    public string Policy { get; set; } = null!;
    public long Version { get; set; }
    public long ChangeSequence { get; set; }
    public long NextPosition { get; set; }
    public long NextCreation { get; set; }
    public long NextAdmission { get; set; }
}

internal sealed class MemberRow
{
    public Guid Thread { get; set; }
    public Guid Root { get; set; }
}

internal sealed class TaskRunRow
{
    public Guid Run { get; set; }
    public Guid Root { get; set; }
    public Guid Thread { get; set; }
    public Guid Episode { get; set; }
    public Guid OwnerNonce { get; set; }
    public bool StopRequested { get; set; }
    public bool AtQueueCap { get; set; }
    public bool EffectHold { get; set; }
    public Guid? RecoveryOperation { get; set; }
}

internal sealed class StampRow
{
    public Guid Operation { get; set; }
    public Guid Root { get; set; }
    public long ChangeSequence { get; set; }
    public long Version { get; set; }
    public string Kind { get; set; } = null!;
    public string Digest { get; set; } = null!;
    public Guid? Run { get; set; }
    public long? Revision { get; set; }
    public string? ObservationDigest { get; set; }
}
