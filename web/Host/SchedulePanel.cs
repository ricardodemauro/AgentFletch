using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using AgentFletch.Scheduling;
using AgentFletch.Scheduling.Sqlite;
using AgentFletch.Storage.Sqlite;

// Optional local scheduling session or isolated fixed-clock rehearsal.
internal interface IScheduleSample : IAsyncDisposable
{
    bool Scripts => false;
    bool Allows(string agent) => true;
    Guid? Interrupted(Guid schedule) => null;
    Guid Id { get; }
    TimeProvider Clock { get; }
    TimeProvider PreviewClock => Clock;
    Task MapAsync(RouteGroupBuilder group, SqliteScheduleLedger ledger, SqliteAgentStore store, Guid owner);
    Task<string?> ResultAsync(RunEvidence evidence, CancellationToken token);
}

// The planning-only default cannot authorize execution.
internal sealed class SchedulePanel(SqliteScheduleLedger ledger, Guid ownerId, Models models, IScheduleSample? sample)
{
    private bool Scripts => sample?.Scripts == true;
    private TimeProvider Clock(Guid id) => sample != null && (Scripts || sample.Id == id) ? sample.Clock : TimeProvider.System;
    private async Task<RunEvidence> Evidence(ScheduleAddress address, Guid run, CancellationToken token)
    {
        var evidence = await ledger.ReadRunAsync(address, run, Clock(address.Schedule), token);
        if (evidence.Status != WakeStatus.Running) return evidence;
        if (sample?.Interrupted(address.Schedule) == run) return evidence with { Status = WakeStatus.RecoveryRequired };
        // A disabled local agent has no execution owner in this exclusive host.
        var root = (await ledger.ReadAsync(address, token)).Root;
        return root.Binding == ScriptPermit.Profile && !Available(root)
            ? evidence with { Status = WakeStatus.RecoveryRequired }
            : evidence;
    }

    private string Binding(string agent) => Scripts ? ScriptPermit.Profile : SqliteScheduleLedger.PlanningBinding(agent);
    private bool Eligible(string agent) => sample?.Allows(agent) ?? true;
    private bool Available(ScheduleRoot root) =>
        Eligible(root.Agent) &&
        models.DraftAgents.ContainsKey(root.Agent) && root.Binding == Binding(root.Agent);

    internal static async Task<Guid> IdentityAsync(string directory, SqliteScheduleLedger ledger)
    {
        var path = Path.Combine(directory, "schedule-owner");
        var marker = new FileInfo(path);
        if (marker.LinkTarget != null) throw new InvalidDataException("Invalid schedule owner link.");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (!marker.Exists)
        {
            if (await ledger.HasSchedulesAsync()) throw new InvalidDataException("Restore schedule-owner with the database.");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = mode;
            using var file = new FileStream(path, options);
            var id = Guid.NewGuid();
            file.Write(id.ToByteArray());
            file.Flush(true);
            return id;
        }
        if (marker.Length != 16 || !OperatingSystem.IsWindows() && File.GetUnixFileMode(path) != mode)
            throw new InvalidDataException("Invalid schedule owner marker.");
        var existing = new Guid(File.ReadAllBytes(path));
        if (existing == Guid.Empty || await ledger.HasSchedulesAsync() && (await ledger.ListAsync(existing, 0, 1)).Count == 0)
            throw new InvalidDataException("Schedule owner mismatch.");
        return existing;
    }

    internal static async Task MapAsync(WebApplication app, string directory, Owner owner, SqliteAgentStore store, Models models, IScheduleSample? sample)
    {
        var ledger = new SqliteScheduleLedger(store);
        var identity = await IdentityAsync(directory, ledger);
        var panel = new SchedulePanel(ledger, identity, models, sample);
        var routes = app.MapGroup("/api/schedules");
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            if (!owner.Authorized(http, out var expiry)) return Results.Unauthorized();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(expiry, http.RequestAborted, app.Lifetime.ApplicationStopping);
            var caller = http.RequestAborted;
            try
            {
                http.RequestAborted = stop.Token;
                var result = await next(invocation);
                return owner.Authorized(http, out _) ? result : Results.Unauthorized();
            }
            catch (OperationCanceledException) when (expiry.IsCancellationRequested) { return Results.Unauthorized(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException) { return Results.BadRequest(); }
            catch (FormatException) { return Results.BadRequest(); }
            catch (InvalidOperationException) { return Results.Conflict(); }
            finally { http.RequestAborted = caller; }
        });
        // Removing an agent or the entire mode revokes even paused grants.
        await foreach (var plan in ledger.LocalPlans(identity))
            if (!panel.Available(plan.Root) && plan.Permit != null)
                await ledger.ApplyAsync(plan.Address, plan.Version, Guid.NewGuid(), new RevokeScript(plan.Permit.Id), DateTimeOffset.UtcNow);
        if (sample != null) await sample.MapAsync(routes, ledger, store, identity);
        routes.MapGet("/page/{offset:int}", (int offset, HttpContext c) => panel.List(offset, c.RequestAborted));
        routes.MapGet("/{id:guid}/history/{end:long}", (Guid id, long end, HttpContext c) =>
            panel.Detail(new(identity, id), end, c.RequestAborted));
        routes.MapGet("/{id:guid}/runs/{run:guid}", (Guid id, Guid run, HttpContext c) =>
            panel.RunDetail(new(identity, id), run, c.RequestAborted));
        routes.MapPost("/runs", (Search request, HttpContext c) => panel.Executions(request, c.RequestAborted));
        routes.MapPost("/preview", (Draft draft) => panel.Preview(draft)).WithMetadata(new ReviewBody());
        routes.MapPost("/save", (SaveDraft request, HttpContext c) => panel.Save(request, c.RequestAborted))
            .WithMetadata(new ReviewBody());
        routes.MapPost("/{id:guid}/{action}", (Guid id, string action, Change request, HttpContext c) =>
            panel.ChangeState(new(identity, id), action, request, c.RequestAborted));
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Search(Guid? Schedule, string? Agent, DateOnly? Day, bool? Manual, Guid? Before);

    private async Task<IResult> Executions(Search query, CancellationToken token)
    {
        var page = await ledger.RunsAsync(ownerId, query.Schedule, query.Agent, query.Day, query.Manual, query.Before, 21, token);
        var rows = new List<object>();
        foreach (var item in page.Take(20))
        {
            var address = new ScheduleAddress(ownerId, item.Schedule);
            var run = await Evidence(address, item.Run, token);
            var revision = await ledger.RevisionAsync(address, run.Revision, token);
            rows.Add(new { item.Schedule, item.Agent, revision.Title, item.Manual, item.Planned, run });
        }
        return Results.Ok(new { rows, before = page.Count > 20 ? page[19].Run : (Guid?)null });
    }

    private async Task<IResult> List(int offset, CancellationToken token)
    {
        var ids = await ledger.ListAsync(ownerId, offset, 21, token);
        var rows = new List<object>();
        foreach (var (id, lastRun) in ids.Take(20))
        {
            var state = await ledger.ReadAsync(new(ownerId, id), token);
            var last = lastRun is Guid run ? await Evidence(state.Address, run, token) : null;
            var d = Draft.From(state);
            rows.Add(new
            {
                id,
                d.Agent,
                d.Title,
                d.Interval,
                d.Zone,
                d.Days,
                d.Time,
                last,
                next = state.Next?.Resolved,
                state = state.State.ToString()
            });
        }
        return Results.Ok(new
        {
            rows,
            scripts = Scripts,
            more = ids.Count > 20,
            agents = models.DraftAgents.Values.Where(a => Eligible(a.Id)).Select(a => new { a.Id, minutes = a.Limits.Timeout.TotalMinutes }),
            zones = TimeZoneInfo.GetSystemTimeZones().Where(z => z.HasIanaId).Select(z => z.Id)
        });
    }

    private Task<string?> Briefing(ScheduleAddress address, ScheduleRoot root, RunEvidence? run, CancellationToken token) =>
        run?.Status == WakeStatus.Completed && (sample?.Id == address.Schedule || (Scripts && Available(root)))
            ? sample!.ResultAsync(run, token) : Task.FromResult<string?>(null);

    private async Task<IResult> RunDetail(ScheduleAddress address, Guid id, CancellationToken token)
    {
        var run = await Evidence(address, id, token);
        var state = await ledger.ReadAsync(address, token);
        return Results.Ok(new
        {
            run.Thread,
            run.Occurrence,
            run.Run,
            run.Revision,
            run.Admitted,
            run.Deadline,
            run.EffectiveDeadline,
            run.Status,
            run.ToolPending,
            run.EffectHold,
            run.ModelCalls,
            run.ToolCalls,
            briefing = await Briefing(address, state.Root, run, token)
        });
    }

    private async Task<IResult> Detail(ScheduleAddress address, long end, CancellationToken token)
    {
        var state = await ledger.ReadAsync(address, token);
        if (end < 0 || end > state.Version) return Results.BadRequest();
        if (end == 0) end = state.Version;
        var start = Math.Max(0, end - 20);
        var events = await ledger.HistoryAsync(address, start, (int)(end - start), token);
        var scripted = Scripts && Available(state.Root);
        var history = new List<object>();
        foreach (var e in events.Reverse())
        {
            var run = e.RunId is Guid runId ? await Evidence(address, runId, token) : null;
            history.Add(new
            {
                e.Action,
                e.Recorded,
                e.Revision,
                e.RunId,
                e.Version,
                run,
                briefing = await Briefing(address, state.Root, run, token),
                slots = e.Changes.Select(s => new { state = s.State.ToString(), s.Resolved }),
                e.Misses
            });
        }
        return Results.Ok(new
        {
            state.Version,
            state.Revision,
            state = state.State.ToString(),
            state.Root.ThreadId,
            rehearsal = sample?.Id == address.Schedule,
            script = scripted ? new
            {
                reserved = state.Permit?.Reserved ?? 0,
                limit = ScriptPermit.RunLimit,
                blocked = sample?.Interrupted(address.Schedule) != null,
                now = Clock(address.Schedule).GetUtcNow(),
                permit = state.Permit?.Id,
                expires = state.Permit?.Expires,
                valid = state.Permit?.Matches(address, state.Root, state.Revision, Clock(address.Schedule).GetUtcNow()) == true
            } : null,
            available = Available(state.Root),
            draft = Draft.From(state),
            earlier = start,
            history
        });
    }

    private IResult Preview(Draft draft)
    {
        if (!Eligible(draft.Agent) || !models.DraftAgents.TryGetValue(draft.Agent, out var agent)) return Results.BadRequest();
        var definition = draft.Definition();
        var slots = definition.Cadence.Rule(Guid.NewGuid()).Preview((sample?.PreviewClock ?? TimeProvider.System).GetUtcNow());
        return Results.Ok(new
        {
            effective = Math.Min(agent.Limits.Timeout.TotalMinutes, definition.TimeoutMinutes),
            slots = slots.Select(s => new
            {
                s.Resolved,
                intended = s.Intended?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                local = s.Resolved.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture),
                utc = s.Resolved.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                adjustment = s.Adjustment.ToString()
            })
        });
    }

    private async Task<IResult> Save(SaveDraft request, CancellationToken token)
    {
        if (request.Draft == null || request.Id != null && request.Draft.CatchUp == null || request.Operation == Guid.Empty ||
            !Eligible(request.Draft.Agent) || !models.DraftAgents.ContainsKey(request.Draft.Agent)) return Results.BadRequest();
        var definition = request.Draft.Definition();
        var now = Clock(Guid.Empty).GetUtcNow();
        if (request.Id is Guid id)
        {
            _ = definition.Cadence.Rule(id).Preview(now);
            var address = new ScheduleAddress(ownerId, id);
            var existing = await ledger.ReadAsync(address, token);
            if (!Available(existing.Root) || existing.Root.Agent != request.Draft.Agent || existing.State != ScheduleState.Paused)
                return Results.Conflict();
            await ledger.ApplyAsync(address, request.Version, request.Operation, new EditSchedule(definition), now, token);
            return Results.Ok(new { id });
        }
        if (request.Version != 0) return Results.BadRequest();
        // A repeated create operation resolves the same root even if the reply was lost.
        var key = new Guid(SHA256.HashData([.. ownerId.ToByteArray(), .. request.Operation.ToByteArray()]).AsSpan(0, 16));
        var target = new ScheduleAddress(ownerId, key);
        var agent = request.Draft.Agent;
        await ledger.CreateDraftAsync(target, request.Operation, new(agent, Binding(agent), definition), now, token);
        return Results.Ok(new { id = key });
    }

    private async Task<IResult> ChangeState(ScheduleAddress address, string action, Change request, CancellationToken token)
    {
        var current = await ledger.ReadAsync(address, token);
        if (!Available(current.Root)) return Results.Conflict();
        if (Scripts && current.State == ScheduleState.Planning) return Results.Conflict();
        ScheduleCommand command = action switch
        {
            "confirm" => new ConfirmRoot(current.Root),
            "pause" => new PausePlanning(),
            "archive" => new ArchiveSchedule(),
            _ => throw new ArgumentException()
        };
        await ledger.ApplyAsync(address, request.Version, request.Operation, command, Clock(address.Schedule).GetUtcNow(), token);
        return Results.NoContent();
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal record Change(Guid Operation, long Version);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal record SaveDraft(Guid Operation, long Version, Guid? Id, Draft Draft);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal record Draft(string Title, string Instruction, string Agent, int Timeout, string Zone,
        string Time, DayOfWeek[] Days, string Gap, string Repeat, int Interval, string Anchor, int? CatchUp = null)
    {
        public ScheduleDefinition Definition()
        {
            if (string.IsNullOrWhiteSpace(Agent) || Timeout is < 1 or > 1440 || Interval is < 0 or > 525600 || Days == null || CatchUp is < 0 or > 1440)
                throw new ArgumentException();
            Cadence cadence = Interval == 0
                ? SqliteScheduleLedger.LocalWeek(Zone, Time, Days,
                    Gap switch { "skip" => GapPolicy.Skip, "shift" => GapPolicy.FirstValidMinute, _ => throw new ArgumentException() },
                    Repeat switch { "earlier" => RepeatPolicy.Earlier, "later" => RepeatPolicy.Later, _ => throw new ArgumentException() })
                : new Elapsed(DateTimeOffset.ParseExact(Anchor, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal), Interval);
            return new(Title, Instruction, cadence, CatchUp ?? 60, Timeout);
        }

        public static Draft From(ScheduleSnapshot state)
        {
            var d = state.Definition;
            var w = d.Cadence as Weekly;
            var e = d.Cadence as Elapsed;
            return new(d.Title, d.Instruction, state.Root.Agent, d.TimeoutMinutes, w?.Zone ?? "UTC",
                w?.Minute.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "09:00", w?.Days.ToArray() ?? [],
                w?.Gap == GapPolicy.FirstValidMinute ? "shift" : "skip", w?.Repeat == RepeatPolicy.Later ? "later" : "earlier",
                e?.Minutes ?? 0, e?.Anchor.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture) ?? "", d.CatchUpMinutes);
        }
    }
}
