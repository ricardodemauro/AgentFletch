using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Scheduling.Sqlite;

public sealed partial class SqliteScheduleLedger
{

    public static Weekly LocalWeek(string zone, string time, IEnumerable<DayOfWeek> days, GapPolicy gap, RepeatPolicy repeat) =>
        new(zone, TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture), [.. days], gap, repeat);

    public static string PlanningBinding(string agent) => "local-mock-v1/" + agent;

    // The panel and native tools use identical root publication and revision fences.
    public async Task<ScheduleSnapshot> CreateDraftAsync(ScheduleAddress address, Guid operation,
        Provision provision, DateTimeOffset now, CancellationToken token, Action? check = null)
    {
        _ = provision.Definition.Cadence.Rule(address.Schedule).Preview(now);
        await ApplyCheckedAsync(address, 0, operation, provision, now, token, check);
        var state = await ReadAsync(address, token);
        if (state.State != ScheduleState.Pending) return state;
        await ApplyCheckedAsync(address, state.Version, Guid.NewGuid(), new ConfirmRoot(state.Root), now, token, check);
        return await ReadAsync(address, token);
    }

    internal async Task<bool> ExecutingAsync(ToolContext context, string caller, string name, CancellationToken token)
    {
        using var db = store.OpenContext();
        return await db.Threads.AnyAsync(t => t.Id == context.ThreadId && t.AgentId == caller &&
            t.ActiveRunId == context.RunId && t.RootId == null &&
            !db.Handoffs.Any(h => h.ThreadId == t.Id) &&
            db.ToolInvocations.Any(i => i.RunId == context.RunId && i.CallId == context.CallId &&
                i.Name == name && i.Status == InvocationStatus.Executing), token);
    }
}

/// <summary>One trusted owner, ordinary conversation and registered caller. Supply only public planning
/// metadata. The synchronous grant check must reflect current host authorization and registry identity.</summary>
public sealed class DraftTools
{
    public sealed record Target(string Id, string Name, string Description);
    public sealed record Empty();
    public sealed record Page(int Offset = 0);
    public sealed record Lookup(Guid Id);
    public sealed record Plan(string Title, string Instruction, string Zone, string Time, int[] Days, int Timeout = 20, int CatchUp = 60)
    {
        internal ScheduleDefinition Definition()
        {
            if (Days is not { Length: >= 1 and <= 7 } || Days.Any(d => d is < 0 or > 6)) throw new ArgumentException();
            return new(Title, Instruction, SqliteScheduleLedger.LocalWeek(Zone, Time, Days.Select(d => (DayOfWeek)d), GapPolicy.FirstValidMinute, RepeatPolicy.Earlier), CatchUp, Timeout);
        }
    }
    public sealed record Create(Guid Operation, string Agent, Plan Plan);
    public sealed record Update(Guid Operation, Guid Id, long Version, Plan Plan);
    public sealed record Archive(Guid Operation, Guid Id, long Version);
    public sealed record Draft(Guid Id, string Agent, long Version, long Revision, string State, Plan Plan);
    public sealed record Reply(string Code, Target[]? PlanningOnly = null, Draft? Draft = null, Guid[]? Ids = null, int? Next = null);

    private readonly SqliteScheduleLedger ledger;
    private readonly Guid owner;
    private readonly string caller;
    private readonly Func<string, bool> allowed;
    private readonly TimeProvider clock;
    private readonly Dictionary<string, Target> targets;

    public DraftTools(SqliteScheduleLedger ledger, Guid owner, Guid thread, string caller, AgentRegistry registry,
        IEnumerable<Target> permitted, DateTimeOffset expires, Func<string, bool> callerAuthorized, Func<AgentRegistration, bool> current, TimeProvider? clock = null)
    {
        if (owner == Guid.Empty || thread == Guid.Empty) throw new ArgumentException();
        this.ledger = ledger;
        this.owner = owner;
        this.caller = caller;
        this.clock = clock ?? TimeProvider.System;
        ArgumentException.ThrowIfNullOrWhiteSpace(caller);
        _ = new UTF8Encoding(false, true).GetByteCount(caller);
        targets = permitted.ToDictionary(t => t.Id, StringComparer.Ordinal);
        if (targets.Count > 16 || targets.Values.Any(t => t.Id.Length > 128 || string.IsNullOrWhiteSpace(t.Name)
            || t.Name.Length > 64 || string.IsNullOrWhiteSpace(t.Description) || t.Description.Length > 192
            || registry.Get(t.Id).Definition.ToolRegistry.Count != 0)) throw new ArgumentException();
        allowed = id => this.clock.GetUtcNow() < expires && callerAuthorized(caller) &&
            (id == "" || targets.ContainsKey(id) && current(registry.Get(id)));
        Tools = [
            Tool<Empty>("list_agents", "List permitted planning-only agents. No execution or delegation authority.",
                (_, _) => Task.FromResult(new Reply("ok", [.. targets.Values.Where(t => allowed(t.Id)).OrderBy(t => t.Id, StringComparer.Ordinal)]))),
            Tool<Page>("list_schedules", "List your draft IDs. Follow next as offset until null.", List),
            Tool<Lookup>("get_schedule", "Inspect your inactive draft and current version.", async (q, token) => Show(await Get(q.Id,token))),
            Tool<Create>("create_schedule", "Create paused weekly draft only. Choose list_agents ID. New operation UUID per intent, reuse on retry. IANA zone, HH:mm, days 0 Sunday to 6 Saturday. Timeout and catchUp in minutes.", Add),
            Tool<Update>("update_schedule", "Replace paused draft plan using get_schedule version and fresh operation UUID. Same agent and weekly format as create_schedule.",
                (q, token) => Change(q.Id,q.Version,q.Operation,new EditSchedule(q.Plan.Definition()),token)),
            Tool<Archive>("archive_schedule", "Archive paused draft only. Preserve history. Use current version and fresh operation UUID.",
                (q,token) => Change(q.Id,q.Version,q.Operation,new ArchiveSchedule(),token))
        ];

        Menu = new SkillMenu([new("scheduling-v1", "Discover planning agents and manage inactive weekly drafts.")
        {
            DeferredTools = [.. Tools.Select(t => t.Name)]
        }], (context, _) => context.ThreadId == thread && allowed(""))
        {
            MayDisclose = (context, name) => context.ThreadId == thread && allowed("") && Tools.Any(t => t.Name == name)
        };

        ITool Tool<T>(string name, string description, Func<T, CancellationToken, Task<Reply>> run) =>
            new Native<T>(name, description, async (request, context, token) =>
            {
                try
                {
                    if (context.ThreadId != thread || !allowed("") || !await ledger.ExecutingAsync(context, caller, name, token))
                        throw new UnauthorizedAccessException();
                    var reply = await run(request, token);
                    Check(reply.Draft?.Agent ?? "");
                    foreach (var target in reply.PlanningOnly ?? []) Check(target.Id);
                    return reply;
                }
                catch (Exception e) when (e is UnauthorizedAccessException or KeyNotFoundException)
                { return new("unavailable_check_access"); }
                catch (Exception e) when (e is ArgumentException or FormatException)
                { return new("invalid_check_plan"); }
                catch (InvalidOperationException) { return new("conflict_refresh_before_acting"); }
            });
    }

    public IReadOnlyList<ITool> Tools { get; }
    public SkillMenu Menu { get; }

    private sealed class Native<T>(string name, string description, Func<T, ToolContext, CancellationToken, Task<Reply>> execute) : ITool<T, Reply>, IDeferredTool
    {
        public string Name => name;
        public string Description => description;
        public async ValueTask<Reply> ExecuteAsync(T input, ToolContext context, CancellationToken cancellationToken)
            => await execute(input, context, cancellationToken);
    }

    private void Check(string agent)
    {
        if (!allowed(agent)) throw new UnauthorizedAccessException();
    }

    private Guid Id(Guid operation) => new(SHA256.HashData([.. "draft-v1"u8, .. owner.ToByteArray(), .. Encoding.UTF8.GetBytes(caller), .. operation.ToByteArray()]).AsSpan(0, 16));

    private async Task<Reply> Add(Create input, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Agent);
        Check(input.Agent);
        var address = new ScheduleAddress(owner, Id(input.Operation));
        await ledger.CreateDraftAsync(address, input.Operation, new(input.Agent, SqliteScheduleLedger.PlanningBinding(input.Agent), input.Plan.Definition()),
            clock.GetUtcNow(), token, () => Check(input.Agent));
        return Show(await Get(address.Schedule, token));
    }

    private async Task<ScheduleSnapshot> Get(Guid id, CancellationToken token)
    {
        var address = new ScheduleAddress(owner, id);
        var state = await ledger.ReadAsync(address, token);
        Check(state.Root.Agent);
        // Provision + confirmation, one event per revision after that, optional archive.
        // Any planning, admission or pause takes the draft out of this scope forever.
        if (state.Root.Binding != SqliteScheduleLedger.PlanningBinding(state.Root.Agent) ||
            state.State is not (ScheduleState.Paused or ScheduleState.Archived) || state.Permit != null ||
            state.Definition.Cadence is not Weekly { Gap: GapPolicy.FirstValidMinute, Repeat: RepeatPolicy.Earlier } ||
            state.Version != state.Revision + (state.State == ScheduleState.Archived ? 2 : 1) ||
            Id((await ledger.HistoryAsync(address, 0, 1, token)).Single().Operation) != id) throw new UnauthorizedAccessException();
        return state;
    }

    private async Task<Reply> List(Page page, CancellationToken token)
    {
        var rows = await ledger.ListAsync(owner, page.Offset, 21, token);
        List<Draft> drafts = [];
        foreach (var row in rows.Take(20))
        {
            try { drafts.Add(Show(await Get(row.Id, token)).Draft!); }
            catch (UnauthorizedAccessException) { }
        }
        return new("ok", Ids: [.. drafts.Where(d => allowed(d.Agent)).Select(d => d.Id)], Next: rows.Count > 20 ? checked(page.Offset + 20) : null);
    }

    private async Task<Reply> Change(Guid id, long version, Guid operation, ScheduleCommand command, CancellationToken token)
    {
        var state = await Get(id, token);
        if (version != state.Version && (version < 1 || version >= state.Version ||
            (await ledger.HistoryAsync(state.Address, version, 1, token)).Single().Operation != operation))
            throw new InvalidOperationException();
        if (command is EditSchedule edit) _ = edit.Definition.Cadence.Rule(id).Preview(clock.GetUtcNow());
        await ledger.ApplyCheckedAsync(state.Address, version, operation, command, clock.GetUtcNow(), token, () => Check(state.Root.Agent));
        return Show(await Get(id, token));
    }

    private static Reply Show(ScheduleSnapshot state)
    {
        var d = state.Definition;
        var w = (Weekly)d.Cadence;
        return new("ok", Draft: new(state.Address.Schedule, state.Root.Agent, state.Version, state.Revision, state.State.ToString(),
            new(d.Title, d.Instruction, w.Zone, w.Minute.ToString("HH:mm", CultureInfo.InvariantCulture), [.. w.Days.Select(day => (int)day)], d.TimeoutMinutes, d.CatchUpMinutes)));
    }
}
