using AgentFletch;
using AgentFletch.ChatFixture;
using AgentFletch.ChatFixtureTests;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Workers;

if (args is ["--phase-d-test"] or ["--live", "ollama", "--model", PhaseA.OllamaModel or OllamaPhase.Kimi, "--phase", "D"])
{
    Environment.ExitCode = await PhaseD.Start(args.Length == 1 ? null : args[3]);
    return;
}

if (args is ["--phase-c3-test"] or ["--live", "ollama", "--model", PhaseA.OllamaModel, "--phase", "C3"])
{
    Environment.ExitCode = await PhaseC3.Start(args.Length == 1);
    return;
}

if (args is ["--phase-c2-test"] or ["--live", "ollama", "--model", PhaseA.OllamaModel, "--phase", "C2"])
{
    Environment.ExitCode = await PhaseC2.Start(args.Length == 1);
    return;
}

if (args is ["--phase-c1-test"] or ["--live", "ollama", "--model", PhaseA.OllamaModel, "--phase", "C1" or "C1-probe"])
{
    Environment.ExitCode = await PhaseC1.Start(args.Length == 1, args[^1] == "C1-probe");
    return;
}

if (args is ["--phase-b-test", _] or ["--live", "ollama", "--model", PhaseA.OllamaModel, "--phase", "B", _])
{
    Environment.ExitCode = await PhaseB.Start(args[^1], args[0] == "--phase-b-test");
    return;
}

if (args.Any(a => a.StartsWith("--live", StringComparison.Ordinal) || a == "--phase-a-test"))
{
    Environment.ExitCode = await PhaseA.Start(args);
    return;
}

var audit = args.Contains("--audit");
var options = args.Where(a => a != "--audit").ToArray();
var open = options is ["--open", _];
if (!open && options.Length != 0)
    throw new ArgumentException("Usage: Delegation [--open ROOT] [--audit]");
var sessions = Path.Combine(AppContext.BaseDirectory, "sessions");
var session = open ? Guid.Parse(File.ReadAllText(Path.Combine(sessions, Guid.Parse(options[1]) + ".session"))) : Guid.NewGuid();
var directory = Path.Combine(sessions, session.ToString());
if (open && !File.Exists(Path.Combine(directory, "owner")))
    throw new UnauthorizedAccessException();
var store = await SqliteAgentStore.OpenAsync(directory);
var scenario = new Scenario(audit);
await using var server = await ChatServer.StartAsync([], route: scenario.Route);
using var http = Loopback.Connect(server.Endpoint);
using var model = Loopback.Adapt(http);
var lead = new AgentDefinition("lead", "", model);
var reviewer = new AgentDefinition("reviewer", "", model,
    [new LocalTool("lookup", directory, audit), new LocalTool("mark", directory, audit)]);
var runner = AgentRunner.CreateDelegating(store, new([new(lead, ["reviewer"]), new(reviewer)]),
    [new("lead", "reviewer")], [new("lead", "reviewer")], handoffs: [new("lead", "reviewer", 0, 0)]);

Guid root;
if (open)
{
    root = Guid.Parse(options[1]);
    if (File.ReadAllText(Path.Combine(directory, "owner")) != root.ToString())
        throw new UnauthorizedAccessException();
    await runner.AttachTaskRootAsync(root);
}
else
{
    root = (await runner.CreateThreadAsync("lead")).Id;
    File.WriteAllText(Path.Combine(directory, "owner"), root.ToString());
    File.WriteAllText(Path.Combine(sessions, root + ".session"), session.ToString());
}
Console.WriteLine($"Root {root}");
Console.WriteLine("Synthetic HTTP + SQLite. Try linked, continue, detach, clarify, transfer or status.");
Console.WriteLine("Lima | release NAME | observe TASK | read | revoke | cancel TASK | abort | resume | quit");
var inspection = new Inspection(store, runner, root, directory, reviewer);
await using var worker = new DelegationWorker(runner, 2);
using var stop = new CancellationTokenSource();
TaskCompletionSource? hintGate = null;
Task host = Task.CompletedTask;
Task prompt = Task.CompletedTask;
Guid target = root;
Guid? grant = null;
ITaskObservation? view = null;

async Task Start()
{
    if (await inspection.Blocked())
    {
        Console.WriteLine("Blocked. Inspect before recover or clear.");
        return;
    }
    await worker.StartAsync();
    host = Pump(stop.Token);
    Console.WriteLine("Dispatch active");
}

async Task Consume(IAsyncEnumerable<AgentEvent> stream, Guid visibleThread, TaskCompletionSource? admitted = null)
{
    // This package exposes admission conflicts as InvalidOperationException.
    // Match only the known rejections before the first event. Never suppress
    // a failure from an admitted run, a write, disposal or the worker.
    await using var events = stream.GetAsyncEnumerator();
    try
    {
        if (!await events.MoveNextAsync())
            return;
    }
    catch (InvalidOperationException error) when (admitted != null && error.Message == "Delivery is not eligible.")
    {
        // Pump returns to WaitForHostWorkAsync, which rescans and parks if idle.
        Console.WriteLine("Stale host hint");
        return;
    }
    catch (InvalidOperationException error) when (admitted == null && visibleThread == root &&
        error.Message == "Incompatible parent admission.")
    {
        Console.WriteLine("Denied");
        return;
    }

    bool visible = false;
    do
    {
        var e = events.Current;
        if (e is RunStarted start)
        {
            admitted?.TrySetResult();
            visible = start.Run.ThreadId == visibleThread;
            if (visible)
                Console.WriteLine($"Begin {e.RunId} {start.Run.ThreadId}");
        }
        if (!visible)
            continue;
        if (e is ToolStarted tool)
            Console.WriteLine($"Tool {tool.Name} {tool.CallId}");
        if (e is RunEnded end)
        {
            if (end.Result.Handoff is { } change)
                Console.WriteLine($"Owner {change.FromId} -> {change.ToId}");
            foreach (var block in end.Result.Messages.Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content).OfType<TextBlock>())
                Console.WriteLine($"Reply {block.Text}");
            if (end.Result.DetachedTaskId is Guid id)
                Console.WriteLine($"Detached {id}");
            Console.WriteLine($"End {e.RunId} {end.Result.Run.Status}");
        }
    } while (await events.MoveNextAsync());
}

// Wait for admission before looking for another destination. A blocked child
// must not occupy the only consumer of ContinueParent.
async Task Pump(CancellationToken token)
{
    List<Task> running = [];
    try
    {
        while (true)
        {
            foreach (var done in running.Where(t => t.IsCompleted).ToArray())
            {
                running.Remove(done);
                await done;
            }
            if (running.Count == 5)
            {
                await Task.WhenAny(running);
                continue;
            }
            var next = runner.WaitForHostWorkAsync(root, token).AsTask();
            while (!next.IsCompleted && running.Count > 0)
            {
                var completed = await Task.WhenAny(running.Append(next));
                if (completed == next)
                    break;
                running.Remove(completed);
                await completed;
            }
            var hint = await next;
            if (Volatile.Read(ref hintGate) is { } gate)
            {
                Console.WriteLine($"Gate hint {hint.DeliveryId}");
                await gate.Task.WaitAsync(token);
            }
            if (hint.DeliveryId == null)
                Console.WriteLine("Host queued input");
            var stream = hint.DeliveryId is Guid id ? runner.DeliverAsync(root, id) : runner.DrainReadyAsync(lead, root);
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = Consume(stream, root, admitted);
            running.Add(work);
            var boundary = await Task.WhenAny(admitted.Task, work);
            await boundary;
        }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    finally { await Task.WhenAll(running); }
}

bool quit = false;
try
{
    await Start();
    while (true)
    {
        Console.WriteLine("Ready");
        var input = Task.Run(Console.ReadLine);
        if (worker.State != WorkerState.Stopped)
        {
            var first = await Task.WhenAny(input, worker.Completion, host);
            if (first != input)
            {
                await first;
                throw new InvalidOperationException("Unexpected dispatch stop.");
            }
        }
        var line = await input;
        quit = line == "quit";
        if (line == null || quit)
            break;
        if (line == "status" || audit && line == "audit")
        {
            await inspection.Show(line == "audit");
            continue;
        }
        if (worker.State == WorkerState.Stopped)
        {
            if (audit && open && line.Split(' ') is ["recover-wake", var run, "confirmed"] &&
                Guid.TryParse(run, out var receivingRun) && await inspection.RecoverWake(receivingRun))
                await Start();
            else if (audit && open && (line is "recover" or "clear") && await inspection.CanReconcile(line))
            {
                await inspection.Reconcile(line);
                await Start();
            }
            else
                Console.WriteLine("Denied");
            continue;
        }
        if (prompt.IsCompleted)
        {
            await prompt;
            target = root;
        }
        switch (line.Split(' '))
        {
            case ["transfer"] when prompt.IsCompleted:
                target = (await runner.CreateHandoffRootAsync("lead")).Id;
                prompt = Consume(runner.StreamAsync(lead, target, line), target);
                break;
            case ["backlog" or "linked" or "continue" or "detach" or "clarify" or "one" or "two" or "fail" or "busy" or "Lima" or "marker"]
                when prompt.IsCompleted && (line != "marker" || audit) && await inspection.CanPrompt(line):
                target = root;
                prompt = Consume(runner.StreamAsync(lead, root, line), root);
                break;
            case ["join"]:
                await prompt;
                break;
            case ["hold-hint"] when audit && hintGate == null:
                Volatile.Write(ref hintGate, new(TaskCreationOptions.RunContinuationsAsynchronously));
                break;
            case ["release", "hint"] when audit && hintGate != null:
                Interlocked.Exchange(ref hintGate, null)!.SetResult();
                break;
            case ["release", var name] when scenario.Release(name):
                break;
            case ["queue"] when target == root && (await store.ReadAsync(root, default)).Thread.ActiveRunId != null:
                try { await runner.EnqueueAsync(lead, root, QueuedInputKind.FollowUp, "queued"); }
                catch (InvalidOperationException error) when (error.Message is
                    "Queue or owner changed." or "Expected an active thread for this agent.")
                {
                    Console.WriteLine("Denied");
                }
                break;
            case ["abort"] when target != root:
                Console.WriteLine("Denied during handoff");
                break;
            case ["abort"] when await inspection.CanAbort():
                Console.WriteLine($"Abort {await runner.AbortLinkedAsync(root)}");
                break;
            case ["resume"] when target == root && prompt.IsCompleted && await inspection.CanResume():
                prompt = Consume(runner.DrainAsync(lead, root), root);
                break;
            case ["manual"]:
                await runner.SetWakeAsync(root, new(false, false));
                break;
            case ["wake", var key] when Guid.TryParse(key, out var delivery) && await inspection.CanWake(delivery):
                Console.WriteLine($"Wake {await runner.RequestWakeAsync(root, delivery)}");
                break;
            case ["cancel", var key] when Guid.TryParse(key, out var id) && await inspection.CanCancel(id):
                Console.WriteLine($"Cancel {await runner.CancelDetachedAsync(root, id)}");
                break;
            case ["observe", var key] when Guid.TryParse(key, out var requested) && await inspection.Grant(requested) is { } link:
                view = await runner.ObserveAsync(root, requested, link.ChildThreadId);
                grant = requested;
                Console.WriteLine("Granted");
                break;
            case ["read"] when view != null && grant is Guid allowed && await inspection.Grant(allowed) != null:
                await Inspection.Display(view);
                break;
            case ["revoke"]:
                view = null;
                grant = null;
                break;
            case ["probe"] when audit:
                await inspection.Probe();
                break;
            case ["compete"] when audit && !prompt.IsCompleted:
                await Inspection.Rejected(async () => await runner.RunAsync(lead, target, "busy"));
                Console.WriteLine("Competing prompt rejected");
                break;
            default:
                Console.WriteLine("Denied");
                break;
        }
    }
}
finally
{
    stop.Cancel();
    await Task.WhenAll(host, prompt);
    if (!(await worker.StopAsync()).UnresolvedRunIds.IsEmpty)
        throw new InvalidOperationException("Unresolved runs.");
}
if (quit)
    Console.WriteLine("Bye");
