using AgentFletch;

// One process holds owner.lock exclusively. Version 1 has no providers.
// Version 2 keeps a bounded prefix of spent slots independent of the current limit.
internal sealed class HostAllowance
{
    private const int Capacity = 10000;
    private readonly FileStream _owner;
    private readonly int _limit;
    private readonly object _gate = new();
    private readonly HashSet<(Guid Thread, Guid Run)> _holds = [];
    private int _used;
    private bool _failed;

    private HostAllowance(FileStream owner, int limit, int used) =>
        (_owner, _limit, _used) = (owner, limit, used);

    public static int Configuration(bool hosted, bool initialize)
    {
        var route = Environment.GetEnvironmentVariable("AGENTFLETCH_HOST_MODEL");
        var count = Environment.GetEnvironmentVariable("AGENTFLETCH_HOST_LIMIT");
        if (!hosted && route == null && count == null) return 0;
        var key = Environment.GetEnvironmentVariable("OLLAMA_API_KEY");
        var checklist = Environment.GetEnvironmentVariable("AGENTFLETCH_CHECKLIST");
        if (hosted && Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") == null &&
            Environment.GetEnvironmentVariable("AGENTFLETCH_DIRECTORY") == null)
        {
            if (route == null && count == null && key == null && checklist == null) return 0;
            if (!initialize && route == DirectoryProfile.Route && checklist is null or "1" &&
                key is { Length: > 0 and <= 4096 } && key.All(c => c is >= '!' and <= '~') &&
                count is { Length: > 0 and <= 5 } && count.All(char.IsAsciiDigit) &&
                int.TryParse(count, out var limit) && limit is >= 1 and <= Capacity)
                return limit;
        }
        throw new InvalidOperationException("Hosted provider configuration rejected.");
    }

    public static HostAllowance? Open(FileStream owner, int limit)
    {
        owner.Position = 0;
        var version = owner.ReadByte();
        if (version == 1 && owner.Length == 1)
        {
            if (limit == 0) return null;
            owner.Position = 0;
            owner.WriteByte(2);
            owner.Write(new byte[Capacity]);
            owner.Flush(true);
            return new(owner, limit, 0);
        }
        if (version != 2 || owner.Length != Capacity + 1)
            throw new InvalidDataException("Invalid request ledger.");
        var slots = new byte[Capacity];
        owner.ReadExactly(slots);
        var used = slots.TakeWhile(s => s == 1).Count();
        if (slots.Skip(used).Any(s => s != 0))
            throw new InvalidDataException("Invalid request ledger.");
        return limit == 0 ? null : new(owner, limit, used);
    }

    public int Remaining
    {
        get { lock (_gate) return _failed ? 0 : Math.Max(0, _limit - _used - _holds.Count); }
    }

    public ValueTask Track(RunContext run, RunNext next, CancellationToken token)
    {
        next((_, _) =>
        {
            lock (_gate) _holds.Remove((run.ThreadId, run.RunId));
            return ValueTask.CompletedTask;
        });
        return ValueTask.CompletedTask;
    }

    public void Reserve(ModelContext call, bool checklist)
    {
        lock (_gate)
        {
            var id = (call.Run.ThreadId, call.Run.RunId);
            if (_failed || _used >= _limit) throw new InvalidOperationException();
            if (call.CallNumber == 1)
            {
                // A competing turn cannot consume the continuation of a committed edit.
                if (Remaining < (checklist ? 2 : 1) || checklist && !_holds.Add(id))
                    throw new InvalidOperationException();
            }
            else if (!checklist || call.CallNumber != 2 || !_holds.Remove(id))
                throw new InvalidOperationException();

            _failed = true;
            _owner.Position = 1 + _used;
            _owner.WriteByte(1);
            _owner.Flush(true);
            _used++;
            _failed = false;
        }
    }
}
