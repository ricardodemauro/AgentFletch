using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static PhaseA;
using Gate = PhaseC1.Gate;
using Reason = PhaseC1.Reason;

internal sealed class PhaseFixture
{
    private PhaseFixture() { }
    private CancellationTokenSource stop = null!;
    internal Uri Address { get; private set; } = null!;
    private PhaseA phase = null!;
    private int gets, posts, pauses, sample;

    internal Task Pause(CancellationToken token)
    {
        pauses++;
        if (fault == "ollama-cancel") stop.Cancel();
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
    private string fault = "";
    private string? fileTask;
    private bool kimi;
    internal TimeSpan GetTimeout => fault == "ollama-timeout" && posts == 1
        ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10);
    private static readonly Dictionary<string, string> Failures = new()
    {
        ["ollama-timeout"] = "usage status=0 reason=timeout",
        ["ollama-limit"] = "usage status=429 reason=rate-limit",
        ["ollama-http"] = "balance status=403 reason=http",
        ["ollama-media"] = "balance status=200 reason=non-json",
        ["ollama-json"] = "usage status=200 reason=malformed-json"
    };
    private const string Sentinel = "fixture-private-header";
    private static readonly string[] LookupAccounting =
        ["cost", "byok", "conflict", "paid-server", "paid-details", "paid-fee", "paid-deferred"];

    private static readonly OllamaApproval Evidence = new("synthetic", 131072, 0.050m, 0.15m, 0.014m, 0.60m);
    private bool Ollama => fault.StartsWith("ollama", StringComparison.Ordinal);
    private bool Paid => fault.StartsWith("paid", StringComparison.Ordinal);
    private string Selected => kimi ? OllamaPhase.Kimi : Ollama ? OllamaModel : Paid ? PaidModel : Model;
    private string Provider => Ollama ? "Ollama" : Paid ? "CoreWeave" : "Google AI Studio";
    private string Slug => Ollama ? "ollama.com" : Paid ? "coreweave/fp4" : "google-ai-studio";

    internal static async Task Pi(string terminal, string hash)
    {
        Check(!PhaseB.Answer("Shipment test has 143 crates.", "test", false) &&
            !PhaseB.Answer("Shipment test unloaded 35 crates and has 8 remaining.", "test", true) &&
            !PhaseB.Answer("Shipment other has 35 crates.", "test", true));
        await PiCase(terminal, hash, true);
        await PiCase(terminal, hash, false);
    }

    private static async Task PiCase(string terminal, string hash, bool invalid)
    {
        var fixture = new PhaseFixture { phase = new(), fault = invalid ? "ollama-pi-wrong" : "ollama-pi" };
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.Run(fixture.Handle);
        await app.StartAsync();
        fixture.Address = new(app.Urls.Single());
        string path = Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var approval = new PhaseApproval(Build, OllamaModel, "ollama.com", "Ollama", fixture.Address,
                DateTimeOffset.UtcNow.AddMinutes(5), 0.05m, "offline", true, true, false, Evidence with { PriorReservedUsd = 0m }, hash);
            File.WriteAllText(path, JsonSerializer.Serialize(approval));
            try { using var wrong = new PhaseLedger(path, OllamaModel); throw new Exception("Phase mismatch"); }
            catch (InvalidDataException) { }
            using var ledger = new PhaseLedger(path, OllamaModel, hash);
            using var wire = new PhaseWire(fixture.phase, ledger, fixture);
            var driver = new PhaseB(terminal, wire);
            if (invalid)
            {
                try { await driver.Run(); throw new Exception("Incorrect count accepted"); }
                catch (InvalidDataException) when (driver.RejectedAnswer) { }
                Check(fixture.gets == 1 && fixture.posts == 1);
                ledger.Dispose();
                Check(File.ReadLines(path).Last().StartsWith("POST 512 usd=0.025 "));
                Console.WriteLine("Rejected wrong terminal answer before second request");
                return;
            }
            await driver.Run();
            Check(fixture.gets == 2 && fixture.posts == 2);
            try { ledger.Reserve(false); throw new Exception("Third terminal request accepted"); }
            catch (InvalidDataException) { }
        }
        finally { File.Delete(path); }
    }

    internal static async Task Files()
    {
        foreach (var gate in new[] { StreamGate.Media, StreamGate.Size, StreamGate.Framing, StreamGate.Json,
            StreamGate.Done, StreamGate.Truncated, StreamGate.ProviderError, StreamGate.Identity,
            StreamGate.ChunkFields, StreamGate.Choices, StreamGate.ChoiceFields, StreamGate.Delta,
            StreamGate.ToolCount, StreamGate.RepeatedIdentity, StreamGate.Finish, StreamGate.Arguments,
            StreamGate.TimingsExtension, StreamGate.Usage })
            await DelegationCase("ollama-d-sse-" + gate, 1, fileTask: CreatorAcceptance.TaskName, kimi: true);
        await DelegationCase("ollama-d-sse-unknown", 1, kimi: true);
        await DelegationCase("ollama-d-sse-after-tool", 1, fileTask: CreatorAcceptance.TaskName, kimi: true);
        await DelegationCase("ollama-d-sse-second", 2, fileTask: CreatorAcceptance.TaskName, kimi: true);
        foreach (string task in PhaseD.Names)
            await DelegationCase("ollama-d-stage", task == "edit_file" ? 3 : 2, fileTask: task);
        await DelegationCase("ollama-d-stage", 2, fileTask: "grep", kimi: true);
        await DelegationCase("ollama-d-stage", 2, fileTask: "write_file", kimi: true);
        await DelegationCase("ollama-d-stage", 2, fileTask: CreatorAcceptance.TaskName, kimi: true);
        await DelegationCase("ollama-d-author-deny-review", 2, fileTask: CreatorAcceptance.TaskName, kimi: true);
        await DelegationCase("ollama-d-author-path", 1, fileTask: CreatorAcceptance.TaskName, kimi: true);
        await DelegationCase("ollama-d-author-extra", 1, fileTask: CreatorAcceptance.TaskName, kimi: true);
        await DelegationCase("ollama-d", 6, kimi: true);
        await DelegationCase("ollama-d", 6, fileTask: PhaseD.Integrated);
        await DelegationCase("ollama-d-integrated-offset", 3, fileTask: PhaseD.Integrated);
        await DelegationCase("ollama-d-integrated-batch", 3, fileTask: PhaseD.Integrated);
        await DelegationCase("ollama-d-integrated-size", 1, fileTask: PhaseD.Integrated);
        await DelegationCase("ollama-d-cross-grant", 1, fileTask: "read_file");
        await DelegationCase("ollama-d", 6);
        await DelegationCase("ollama-d-wide", 8);
        await DelegationCase("ollama-d-browse", 6);
        await DelegationCase("ollama-d-grant", 1);
        await DelegationCase("ollama-d-unfiltered", 6);
        await DelegationCase("ollama-d-null-filter", 5);
        await DelegationCase("ollama-d-broad", 6);
        await DelegationCase("ollama-d-substring", 6);
        await DelegationCase("ollama-d-missing-text", 2);
        await DelegationCase("ollama-d-text-type", 2);
        await DelegationCase("ollama-d-pattern-type", 2);
        await DelegationCase("ollama-d-extra", 2);
        await DelegationCase("ollama-d-decoy", 4);
        await DelegationCase("ollama-d-traverse", 3);
        await DelegationCase("ollama-d-stale", 4);
        await DelegationCase("ollama-d-convention", 4);
        await DelegationCase("ollama-d-write-order", 6);
        await DelegationCase("ollama-d-create-first", 6);
        await DelegationCase("ollama-d-read-null-offset", 3);
        await DelegationCase("ollama-d-read-null-limit", 3);
        await DelegationCase("ollama-d-no-marker", 4);
        await DelegationCase("ollama-d-dot", 3);
        await DelegationCase("ollama-d-occurrence", 4);
        await DelegationCase("ollama-d-duplicate", 5);
        await DelegationCase("ollama-d-repeat-edit", 5);
        await DelegationCase("ollama-d-incomplete", 5);
        await DelegationCase("ollama-d-wrong-answer", 6);
        await DelegationCase("ollama-d-write-path", 5);
        await DelegationCase("ollama-d-write-content", 5);
        await DelegationCase("ollama-d-write-extra-field", 5);
        await DelegationCase("ollama-d-write-create-revision", 5);
        await DelegationCase("ollama-d-overwrite", 5);
    }

    internal static async Task Detached()
    {
        await DelegationCase("ollama-c3", 4);
        await DelegationCase("ollama-c3-length", 1);
        await DelegationCase("ollama-c3-incomplete", 1);
        await DelegationCase("ollama-c3-unknown", 1);
        await DelegationCase("ollama-c3-over", 1);
        await DelegationCase("ollama-c3-route", 1);
        await DelegationCase("ollama-c3-early", 2);
        await DelegationCase("ollama-c3-child", 3);
        await DelegationCase("ollama-c3-wake", 4);
    }

    internal static async Task Linked()
    {
        await DelegationCase("ollama-c2", 5);
        await DelegationCase("ollama-c2-leak", 1);
        await DelegationCase("ollama-c2-question", 2);
        await DelegationCase("ollama-c2-seal", 2);
        await DelegationCase("ollama-c2-crossed", 3);
        await DelegationCase("ollama-c2-unauthorized", 3);
        await DelegationCase("ollama-c2-label", 4);
        await DelegationCase("ollama-c2-summary", 5);
    }

    private static async Task DelegationCase(string mode, int expected, Gate gate = Gate.None, Reason reason = Reason.Invalid, bool probe = false, string? fileTask = null, bool kimi = false)
    {
        bool fileSuccess = mode is "ollama-d-stage" or "ollama-d-write-order" or "ollama-d-create-first" or "ollama-d" or "ollama-d-browse" or "ollama-d-wide" or "ollama-d-unfiltered" or "ollama-d-null-filter" or "ollama-d-broad" or "ollama-d-substring";
        bool files = mode.StartsWith("ollama-d-", StringComparison.Ordinal) || mode == "ollama-d";
        bool detached = mode.StartsWith("ollama-c3", StringComparison.Ordinal);
        bool linked = mode.StartsWith("ollama-c2", StringComparison.Ordinal);
        var fixture = new PhaseFixture { phase = new(), fault = mode, fileTask = fileTask, kimi = kimi };
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.Run(fixture.Handle);
        await app.StartAsync();
        fixture.Address = new(app.Urls.Single());
        string path = Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var evidence = kimi ? new OllamaApproval("https://ollama.com/library/kimi-k2.7-code", 262144, 0m, 0.95m, 0.19m, 4m)
                : Evidence with { PriorReservedUsd = 0m };
            var approval = new PhaseApproval(Build, fixture.Selected, "ollama.com", "Ollama", fixture.Address,
                DateTimeOffset.UtcNow.AddMinutes(5), files ? PhaseD.Limit(fileTask) * (kimi ? 0.26m : 0.025m) : detached ? 0.10m : linked ? 0.125m : probe ? 0.025m : 0.075m, "offline", true, true, false, evidence, Handoff: !files && !linked && !detached, Diagnostic: probe, Linked: linked, Detached: detached, Files: files, FileTask: fileTask);
            if (kimi)
            {
                Check(!OllamaPhase.Approved(approval with { Files = false }) &&
                    !OllamaPhase.Approved(approval with { FileTask = "edit_file" }) &&
                    !OllamaPhase.Approved(approval with { Evidence = evidence with { InputPerMillion = 0.15m } }) &&
                    !OllamaPhase.Approved(approval with { Evidence = evidence with { CachedPerMillion = 0.014m } }) &&
                    !OllamaPhase.Approved(approval with { Evidence = evidence with { OutputPerMillion = 0.60m } }) &&
                    !OllamaPhase.Approved(approval with { Evidence = evidence with { ContextEstimate = 131072 } }));
            }
            File.WriteAllText(path, JsonSerializer.Serialize(approval));
            try { using var wrong = new PhaseLedger(path, fixture.Selected); throw new Exception("Phase mismatch"); }
            catch (InvalidDataException) { }
            if (probe)
            {
                try { using var wrong = new PhaseLedger(path, fixture.Selected, handoff: true); throw new Exception("Probe reused"); }
                catch (InvalidDataException) { }
            }
            using var ledger = new PhaseLedger(path, fixture.Selected, handoff: !files && !linked && !detached, diagnostic: probe, linked: linked, detached: detached, files: files);
            using var wire = new PhaseWire(fixture.phase, ledger, fixture);
            bool passed = false;
            try { await fixture.phase.Run(wire); passed = true; }
            catch (InvalidDataException) when (mode.StartsWith("ollama-d-sse-", StringComparison.Ordinal))
            {
                var category = mode["ollama-d-sse-".Length..];
                var target = category switch
                {
                    "unknown" or "after-tool" => StreamGate.Finish,
                    "second" => StreamGate.Truncated,
                    _ => Enum.Parse<StreamGate>(category)
                };
                var terminal = category switch
                {
                    "unknown" => PhaseC3.Finish.Unknown,
                    "Finish" or "after-tool" => PhaseC3.Finish.Length,
                    "Arguments" or "TimingsExtension" or "Usage" => PhaseC3.Finish.ToolCalls,
                    _ => PhaseC3.Finish.Missing
                };
                if (target == StreamGate.Finish)
                    Check(wire.Stage == (category == "after-tool" ? "model-proposal" : "response-validation"));
                string report = wire.Files!.Failure(wire);
                Check(wire.Files.StoppedSafely && wire.StreamCheck == target && wire.Terminal == terminal &&
                    report.Contains($"check=stream stream={target} finish={terminal} permitted={expected - 1} ") &&
                    !report.Contains(Sentinel));
            }
            catch (InvalidDataException) when (mode == "ollama-d-integrated-batch")
            {
                Check(wire.Files!.StoppedSafely && wire.Files.Failure(wire).Contains(
                    "stage=model-proposal check=stream stream=ToolCount finish=Missing permitted=2 "));
            }
            catch (InvalidDataException) when (files && !fileSuccess)
            {
                if (mode == "ollama-d-integrated-offset")
                    Check(wire.Files!.Failure(wire).Contains("stage=model-proposal check=read-offset stream=Contract finish=ToolCalls permitted=2 "));
                if (mode == "ollama-d-integrated-size")
                    Check(wire.Number == 2 && wire.Stage == "outbound-validation" && wire.PostLimit == 6);
                if (mode == "ollama-d-author-path")
                    Check(wire.Files!.Failure(wire).Contains("check=write-path stream=Contract finish=ToolCalls permitted=0 "));
                Check(wire.Files!.StoppedSafely && wire.Files.Step == (mode switch
                {
                    "ollama-d-integrated-offset" => "read-offset",
                    "ollama-d-integrated-size" => "request-size",
                    "ollama-d-author-deny-review" => "draft-confirmation",
                    "ollama-d-author-path" => "write-path",
                    "ollama-d-author-extra" => "draft-contract",
                    "ollama-d-cross-grant" => "tool-name",
                    "ollama-d-grant" => "grant",
                    "ollama-d-missing-text" => "contract-grep-text-missing",
                    "ollama-d-text-type" => "contract-grep-text-type",
                    "ollama-d-pattern-type" => "contract-discovery-pattern-type",
                    "ollama-d-extra" => "contract-discovery-extra-field",
                    "ollama-d-traverse" or "ollama-d-dot" => "read-path",
                    "ollama-d-read-null-offset" => "read-offset",
                    "ollama-d-read-null-limit" => "read-limit",
                    "ollama-d-no-marker" => "edit-before-read",
                    "ollama-d-occurrence" => "edit-occurrence",
                    "ollama-d-duplicate" => "write-duplicate",
                    "ollama-d-repeat-edit" => "edit-duplicate",
                    "ollama-d-incomplete" => "objective",
                    "ollama-d-wrong-answer" => "answer-command",
                    "ollama-d-stale" => "revision",
                    "ollama-d-convention" => "edit-result",
                    "ollama-d-decoy" => "edit-path",
                    "ollama-d-write-path" => "write-path",
                    "ollama-d-write-content" => "write-content",
                    "ollama-d-write-extra-field" => "write-extra-field",
                    "ollama-d-write-create-revision" => "write-create-revision",
                    "ollama-d-overwrite" => "write-mode",
                    _ => throw new InvalidDataException()
                }));
            }
            catch (InvalidDataException) when (detached && mode != "ollama-c3")
            {
                var c3 = wire.Detached!;
                if (expected == 1)
                {
                    Check(c3.NoDispatch && c3.Terminal(1) == (mode switch
                    {
                        "ollama-c3-length" => PhaseC3.Finish.Length,
                        "ollama-c3-unknown" => PhaseC3.Finish.Unknown,
                        _ => PhaseC3.Finish.ToolCalls
                    }));
                    if (mode == "ollama-c3-incomplete") Check(wire.Gates!.Field == Gate.ArgumentsJson);
                    if (mode is "ollama-c3-length" or "ollama-c3-unknown") Check(wire.Gates!.Field == Gate.FinishReason);
                    if (mode == "ollama-c3-route") Check(wire.Gates!.Field == Gate.Target);
                    if (mode == "ollama-c3-over") Check(wire.Gates!.Field == Gate.Validated && wire.Output == 0);
                }
                else Check(c3.Step == (expected switch { 2 => "pending-status", 3 => "child-label", _ => "wake-label" }));
            }
            catch (InvalidDataException) when (linked && mode != "ollama-c2")
            {
                Check(wire.Linked!.Step == (mode switch
                {
                    "ollama-c2-leak" => "assignment",
                    "ollama-c2-question" => "clarification",
                    "ollama-c2-seal" => "question-isolation",
                    "ollama-c2-crossed" => "answer-correlation",
                    "ollama-c2-unauthorized" => "authorized-answer",
                    _ => "label"
                }));
                if (mode == "ollama-c2-leak") Check(wire.Gates!.Field == Gate.Code && wire.Gates.Detail == Reason.Mismatch);
            }
            catch (InvalidDataException) when (!files && !linked && !detached && mode != "ollama-c1")
            {
                Check(wire.Stage == (expected == 3 ? "answer" : gate == Gate.Validated ? "probe-validated" : "model-proposal"));
                if (gate != Gate.None)
                {
                    var transfer = wire.Transfer!;
                    Check(transfer.Field == gate && transfer.Detail == reason && transfer.NoDispatch);
                    Check(transfer.Report == $"schema=c1-v1 gate={gate} reason={reason} no_dispatch_verified=True");
                }
                if (probe)
                {
                    Check(wire.PostLimit == 1);
                    try { ledger.Reserve(false); throw new Exception("Second probe admitted"); }
                    catch (InvalidDataException) { }
                }
            }
            Check(passed == (mode is "ollama-c1" or "ollama-c2" or "ollama-c3" || fileSuccess) && fixture.posts == expected && fixture.gets == expected);
            if (!passed) return;
            if (detached)
                Check(wire.Detached!.Terminal(1) == PhaseC3.Finish.ToolCalls &&
                    Enumerable.Range(2, 3).All(i => wire.Detached.Terminal(i) == PhaseC3.Finish.Stop) && wire.Output == 1536);
            if (files && expected < wire.PostLimit) return;
            try { ledger.Reserve(false); throw new Exception("Extra request accepted"); }
            catch (InvalidDataException) { }
        }
        finally { File.Delete(path); }
    }

    internal static async Task Handoff()
    {
        await DelegationCase("ollama-c1", 3);
        await DelegationCase("ollama-c1-objective", 1, Gate.Objective, Reason.Missing);
        await DelegationCase("ollama-c1-weight", 1, Gate.Weight, Reason.Mismatch);
        await DelegationCase("ollama-c1-target", 1, Gate.Target, Reason.Mismatch);
        await DelegationCase("ollama-c1-probe", 1, Gate.Validated, Reason.Passed, true);
        await DelegationCase("ollama-c1-empty", 1, Gate.PriorDecisions, Reason.Blank, true);
        await DelegationCase("ollama-c1-absent", 1, Gate.PriorDecisions, Reason.Missing, true);
        await DelegationCase("ollama-c1-string", 1, Gate.BriefObject, Reason.WrongType, true);
        await DelegationCase("ollama-c1-repeated", 1, Gate.RepeatedIdentity, probe: true);
        await DelegationCase("ollama-c1-history", 1, Gate.History, Reason.Limit, true);
        await DelegationCase("ollama-c1-bad-json", 1, Gate.ArgumentsJson, probe: true);
        await DelegationCase("ollama-c1-stop", 1, Gate.FinishReason, probe: true);
        await DelegationCase("ollama-c1-id", 2, Gate.DuplicateCall);
        await DelegationCase("ollama-c1-context", 2, Gate.Code, Reason.Mismatch);
        await DelegationCase("ollama-c1-answer", 3);
    }

    internal static async Task Verify()
    {
        var fixture = new PhaseFixture();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.Run(fixture.Handle);
        await app.StartAsync();
        fixture.Address = new(app.Urls.Single());
        fixture.CheckApproval();
        // Each web turn included a proposal and its continuation. Even with
        // matching meters, the observed combined debit must stop admission.
        static void BrowserTurn((int Input, int Cached, int Output) first,
            (int Input, int Cached, int Output) second, decimal expected, decimal debit)
        {
            var total = OllamaPhase.Estimate(OllamaModel, first.Input + second.Input,
                first.Cached + second.Cached, first.Output + second.Output);
            Check(total == expected && total ==
                OllamaPhase.Estimate(OllamaModel, first.Input, first.Cached, first.Output) +
                OllamaPhase.Estimate(OllamaModel, second.Input, second.Cached, second.Output));
            Check(!OllamaPhase.Matches(total, debit, debit));
        }
        BrowserTurn((182, 64, 40), (217, 160, 9), 0.000058786m, 0.00007m); // Directory
        BrowserTurn((285, 64, 121), (389, 224, 25), 0.000149532m, 0.00016m); // Cloud checklist

        const decimal estimate = 0.000173622m;
        Check(OllamaPhase.Matches(estimate, 0.00018m, 0.00018m));
        foreach (var sign in new[] { -1m, 1m })
        {
            decimal edge = estimate + sign * 0.00001m;
            decimal outside = edge + sign * 0.000000000001m;
            Check(OllamaPhase.Matches(estimate, edge, edge) && !OllamaPhase.Matches(estimate, outside, outside));
        }
        Check(!OllamaPhase.Matches(estimate, estimate, 0.00018m) && !OllamaPhase.Matches(0.00000404m, 0, 0));
        Check(PhaseWire.Remaining(TimeSpan.Zero) * 10 > TimeSpan.FromMinutes(1) &&
            PhaseWire.Remaining(TimeSpan.FromSeconds(5)) == TimeSpan.FromMilliseconds(1250) &&
            PhaseWire.Remaining(TimeSpan.FromSeconds(7)) < TimeSpan.Zero);
        foreach (var fault in new[] { "", "paid", "paid-price", "paid-cost", "paid-route", "split", "price", "discount", "redirect", "identity", "model", "choice", "finish",
            "separator", "truncated", "usage", "duplicate", "argument", "disconnect", "cancel", "dispose",
            "ollama", "ollama-lag", "ollama-cancel", "ollama-regress", "ollama-lookup-lag", "ollama-concurrent", "ollama-count", "ollama-price", "ollama-norecall", "ollama-stale", "ollama-usage", "ollama-over", "ollama-input", "ollama-legacy",
            "ollama-cached", "ollama-debit", "ollama-tool", "ollama-model", "ollama-duplicate", "ollama-extra",
            "ollama-route", "ollama-reasoning", "ollama-window", "ollama-baseline", "ollama-funds", "ollama-other", "ollama-total", "ollama-server" }.Concat(LookupAccounting).Concat(Failures.Keys))
        {
            using var capture = new StringWriter();
            var stdout = Console.Out;
            var stderr = Console.Error;
            try
            {
                Console.SetOut(capture);
                Console.SetError(capture);
                await fixture.Case(fault);
            }
            finally
            {
                Console.SetOut(stdout);
                Console.SetError(stderr);
            }
            var log = capture.ToString();
            Check(!log.Contains(Sentinel) && !log.Contains("fixture-only") &&
                !log.Contains("authorization", StringComparison.OrdinalIgnoreCase) && !log.Contains(fixture.phase.Reference));
            if (Failures.TryGetValue(fault, out var failure))
                Check(log.Split(Environment.NewLine).Single(line => line.StartsWith("GET operation=")) ==
                    "GET operation=" + failure && !log.Contains("Phase A verified"));
            if (fault is "" or "paid" or "ollama") Console.Write(log);
            if (fault is "ollama-stale" or "ollama-cancel")
                Check(log.Contains("Streaming frames=") && log.Contains("Response and SQLite verified turn=1") &&
                    !log.Contains("Phase A verified"));
            if (LookupAccounting.Contains(fault))
                Console.WriteLine($"Rejected lookup accounting={fault} posts={fixture.posts} native={fixture.phase.Calls}");
        }
        await Replay();
        await OllamaContract.Verify();
        Console.WriteLine("Phase A offline checks passed");
    }

    private void CheckApproval()
    {
        var approval = new PhaseApproval(Build, PaidModel, "coreweave/fp4", "CoreWeave", Address,
            DateTimeOffset.UtcNow.AddMinutes(5), 0.02m, "offline", true, true, true);
        var path = Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var cloud = approval with
            {
                Model = OllamaModel,
                MaxUsd = 0.15m,
                Slug = "ollama.com",
                Provider = "Ollama",
                ManagedHostPlaceholder = false,
                Evidence = Evidence
            };
            foreach (var invalid in new[] { cloud with { MaxUsd = 0.02m }, cloud with { Evidence = null }, cloud with { ManagedHostPlaceholder = true },
                cloud with { Evidence = Evidence with { ContextReference = "" } },
                cloud with { Evidence = Evidence with { PriorReservedUsd = null } },
                cloud with { Evidence = Evidence with { PriorReservedUsd = 0.025m } },
                cloud with { Evidence = Evidence with { OutputPerMillion = 0.59m } },
                cloud with { Evidence = Evidence with { ContextEstimate = 32000 } } })
            {
                File.WriteAllText(path, JsonSerializer.Serialize(invalid));
                try { using var ledger = new PhaseLedger(path, OllamaModel); throw new Exception("Unsafe Ollama approval"); }
                catch (InvalidDataException) { }
            }
            foreach (var invalid in new[] {
                approval with { MaxUsd = 0.021m }, approval with { NoApplicableByok = false },
                approval with { NoEnforcedExtras = false }, approval with { ManagedHostPlaceholder = false },
                approval with { ReviewReference = "" }, approval with { Slug = "coreweave" } })
            {
                File.WriteAllText(path, JsonSerializer.Serialize(invalid));
                try { using var ledger = new PhaseLedger(path, PaidModel); throw new Exception("Accepted unsafe approval"); }
                catch (InvalidDataException) { }
            }
            File.WriteAllText(path, JsonSerializer.Serialize(approval));
            using var pending = new PhaseLedger(path, PaidModel);
            pending.Reserve(false);
            pending.Reserve(true);
            try { pending.Reserve(false); throw new Exception("Missing receipt accepted"); }
            catch (InvalidDataException) { }
        }
        finally { File.Delete(path); }
        Console.WriteLine("Approval and unsettled reservation checks passed");
    }

    private async Task Case(string mode)
    {
        using var cancellation = new CancellationTokenSource();
        stop = cancellation;
        phase = new();
        fault = mode;
        gets = posts = pauses = sample = 0;
        var path = Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(path, JsonSerializer.Serialize(new PhaseApproval(Build, Selected, Slug, Provider,
                Address, DateTimeOffset.UtcNow.AddMinutes(5), Ollama ? 0.15m : Paid ? 0.02m : 0m, "offline", true, true, !Ollama, Ollama ? Evidence : null)));
            using (var ledger = new PhaseLedger(path, Selected))
            using (var wire = new PhaseWire(phase, ledger, this))
            {
                if (mode == "")
                {
                    try { using var second = new PhaseLedger(path, Selected); throw new Exception("Concurrent ledger owner"); }
                    catch (IOException) { }
                }
                if (mode == "ollama")
                {
                    var oversized = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        model = Selected,
                        stream = true,
                        stream_options = new { include_usage = true },
                        messages = new[] { new { role = "system", content = SystemText("chat") }, new { role = "user", content = phase.Reference + new string('x', 4096) } }
                    });
                    try { wire.Prepare(oversized); throw new Exception("Oversize request"); }
                    catch (InvalidDataException) { }
                }
                bool passed = false;
                if (mode == "dispose") await DisposeEarly(wire);
                else
                {
                    try { await phase.Run(wire, stop.Token); passed = true; }
                    catch (InvalidDataException) when (fault != "") { }
                    catch (OperationCanceledException) when (fault is "cancel" or "ollama-cancel") { }
                }
                Check(passed == (fault is "" or "split" or "paid" or "ollama" or "ollama-lag"));
                if (LookupAccounting.Contains(fault))
                    Check(phase.CallId == "call_a" && wire.Settled.IsFaulted && wire.Stage == "accounting");
                var expected = fault switch
                {
                    "" or "split" or "paid" => (4, 4, 1),
                    "ollama" or "ollama-extra" or "ollama-lag" => (4, 4, 1),
                    "ollama-duplicate" or "ollama-lookup-lag" => (3, 3, 0),
                    "price" or "discount" or "paid-price" or "paid-route" or "ollama-route" or "ollama-baseline" or "ollama-funds" => (1, 0, 0),
                    "ollama-norecall" or "ollama-other" or "ollama-stale" or "ollama-debit" => (2, 2, 0),
                    _ when fault is "argument" or "duplicate" || LookupAccounting.Contains(fault) => (3, 3, 0),
                    _ => (1, 1, 0)
                };
                Check((gets, posts, phase.Calls) == expected);
                Check(pauses == fault switch
                {
                    "ollama-lag" => 4 * (OllamaPhase.Samples - 1),
                    "ollama-stale" or "ollama-lookup-lag" => OllamaPhase.Samples - 1,
                    "ollama-regress" or "ollama-cancel" => 1,
                    _ => 0
                });
                if (passed)
                {
                    Check(wire.Settled.IsCompletedSuccessfully);
                    var calls = new[] { new { type = "function", id = phase.CallId, function = new { name = Tool, arguments = "{\"id\":7}" } } };
                    List<object> messages = [new { role = "system", content = SystemText("directory") }];
                    messages.Add(new { role = "user", content = "lookup" });
                    messages.Add(new { role = "assistant", tool_calls = calls });
                    messages.Add(new { role = "tool", tool_call_id = phase.CallId, content = JsonSerializer.Serialize(phase.Code) });
                    var continuation = new
                    {
                        model = Selected,
                        stream = true,
                        stream_options = new { include_usage = true },
                        tools = new[] { new { type = "function", function = new { name = Tool } } },
                        messages
                    };
                    wire.Prepare(JsonSerializer.SerializeToUtf8Bytes(continuation));
                    if (Ollama)
                    {
                        var original = messages[1];
                        messages[1] = new { role = "user", content = "lookup", tool_calls = calls };
                        try { wire.Prepare(JsonSerializer.SerializeToUtf8Bytes(continuation)); throw new Exception("Extra historical call"); }
                        catch (InvalidDataException) { }
                        messages[1] = original;
                    }
                    messages[^1] = new { role = "tool", tool_call_id = phase.CallId, content = "wrong" };
                    try { wire.Prepare(JsonSerializer.SerializeToUtf8Bytes(continuation)); throw new Exception("Mismatched result"); }
                    catch (InvalidDataException) { }
                    try { ledger.Reserve(false); throw new Exception("Attempt overflow"); }
                    catch (InvalidDataException) { }
                }
            }
            var lines = File.ReadAllLines(path);
            Check(lines.Count(line => line.StartsWith("POST 512 ")) == posts && lines.Count(line => line == "GET") == gets);
            if (Failures.ContainsKey(mode))
                Check(lines.Count(line => line == "account-get") == (mode is "ollama-http" or "ollama-media" ? 4 : 3)
                    && !lines.Any(line => line.StartsWith("post=")));
            if (mode is "cancel" or "dispose" or "truncated" || LookupAccounting.Contains(mode))
                Check(lines.Last().StartsWith("POST 512 "));
            if (Paid && LookupAccounting.Contains(mode))
                Check(lines.Last() == "POST 512 usd=0.005 reserved=0.015" && lines.Count(l => l.StartsWith("post=")) == 2);
            if (mode is "ollama" or "ollama-lag")
                Check(lines.Count(l => l == "account-get") == 10 + 2 * pauses &&
                    lines.Count(l => l.StartsWith("POST 512 usd=0.025 ")) == 4 &&
                    lines.First(l => l.StartsWith("POST ")).EndsWith("reserved=0.075") &&
                    lines.Last(l => l.StartsWith("POST ")).EndsWith("reserved=0.150") &&
                    lines.Count(l => l.Contains("correlated_account_delta_usd=0.00018")) == 4);
            if (mode == "paid")
                Check(lines.Count(l => l.StartsWith("POST 512 usd=0.005 ")) == 4 &&
                    lines.Last(l => l.StartsWith("POST ")).EndsWith("reserved=0.020") &&
                    lines.Last().EndsWith("spent=0.00000184"));
            try { using var reuse = new PhaseLedger(path, Selected); throw new Exception("Reused ledger"); }
            catch (JsonException) { }
        }
        finally { File.Delete(path); }
    }

    // Close the response reader before releasing the peer. No cancellation
    // token is signalled. The next write must fail and leave the POST spent.
    private async Task DisposeEarly(PhaseWire wire)
    {
        using var invoker = new HttpMessageInvoker(wire, false);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai:443/api/v1/chat/completions")
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
            {
                model = Selected,
                stream = true,
                stream_options = new { include_usage = true },
                messages = new[] { new { role = "system", content = SystemText("chat") }, new { role = "user", content = phase.Reference } }
            }))
        };
        using (var response = await invoker.SendAsync(request, CancellationToken.None))
        {
            var stream = await response.Content.ReadAsStreamAsync();
            Check(await stream.ReadAsync(new byte[1]) == 1);
        }
        phase.FirstDelta.SetResult();
        try { await wire.Settled.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("Accepted early disposal"); }
        catch (InvalidDataException) { }
        Check(wire.Settled.IsFaulted && !stop.IsCancellationRequested);
        try { await wire.Close(); }
        catch (InvalidDataException) { }
    }

    private async Task Handle(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var token = context.RequestAborted;
        bool files = fault.StartsWith("ollama-d-", StringComparison.Ordinal) || fault == "ollama-d";
        bool detached = fault.StartsWith("ollama-c3", StringComparison.Ordinal);
        int generatedTokens = fault == "ollama-c3-over" ? 1537 : detached ? 1536 : 275;
        if (Ollama && request.Method == "GET")
        {
            Check(request.Headers.Authorization == "Bearer fixture-only");
            if (posts == 1 && Failures.ContainsKey(fault) &&
                request.Path == (fault is "ollama-http" or "ollama-media" ? "/api/balance" : "/api/usage"))
            {
                if (fault == "ollama-timeout") await Task.Delay(Timeout.Infinite, token);
                response.StatusCode = fault switch { "ollama-limit" => 429, "ollama-http" => 403, _ => 200 };
                response.Headers["X-Fixture"] = Sentinel;
                response.ContentType = fault == "ollama-media" ? "text/html" : "application/json";
                await response.WriteAsync(Sentinel, token);
                return;
            }
            if (request.Path == "/api/usage") sample++;
            bool delayed = posts > 0 && (fault == "ollama-stale" && posts == 2 ||
                fault == "ollama-lookup-lag" && posts == 3 || fault == "ollama-cancel" ||
                fault == "ollama-lag" && sample < OllamaPhase.Samples || fault == "ollama-regress" && sample == 1);
            int count = delayed && request.Path == "/api/usage" ? posts - 1 : posts;
            var group = new
            {
                model = fault == "ollama-model" && posts > 0 ? "other" : Selected,
                request_count = fault == "ollama-concurrent" ? count * 2 : count,
                input_tokens = count * (fault == "ollama-count" ? 102 : 101),
                cached_input_tokens = count * 48,
                output_tokens = count * generatedTokens,
                usage_usd = count * (kimi ? 0.00116m : detached ? 0.00093m : fault == "ollama-price" ? 0.00019m : 0.00018m)
            };
            switch (request.Path + request.QueryString.Value)
            {
                case "/api/tags":
                    sample = 0;
                    Check(++gets == posts + 1);
                    await response.WriteAsJsonAsync(new { models = new[] { new { name = fault == "ollama-route" ? "other" : Selected } } }, token);
                    break;
                case "/api/balance":
                    await response.WriteAsJsonAsync(new
                    {
                        included = new { balance_usd = 0, allowance_usd = 0 },
                        purchased = new { balance_usd = fault == "ollama-funds" ? 0.099m : (kimi ? 3m : 1m) - (fault == "ollama-debit" && posts == 2 || fault == "ollama-regress" && sample == 2 ? 0m : group.usage_usd) }
                    }, token);
                    break;
                case "/api/usage?range=24h&scope=self&group_by=model":
                    var other = group with
                    {
                        model = kimi ? OllamaModel : fault == "ollama-other" && posts == 2 ? "changed" : "prior",
                        request_count = 1,
                        input_tokens = 20,
                        cached_input_tokens = 10,
                        output_tokens = 4,
                        usage_usd = 0.00000404m
                    };
                    await response.WriteAsJsonAsync(new
                    {
                        scope = "self",
                        range = "24h",
                        group_by = "model",
                        from = DateTimeOffset.UnixEpoch.AddHours(fault == "ollama-window" ? posts : 0),
                        totals = new
                        {
                            request_count = group.request_count + (fault == "ollama-baseline" ? 0 : other.request_count),
                            input_tokens = group.input_tokens + other.input_tokens,
                            cached_input_tokens = group.cached_input_tokens + other.cached_input_tokens,
                            output_tokens = group.output_tokens + other.output_tokens,
                            usage_usd = group.usage_usd + other.usage_usd,
                            groups = new[] { group, other }
                        }
                    }, token);
                    break;
                default: throw new InvalidDataException();
            }
            return;
        }
        if (request.Method == "GET")
        {
            Check(request.Path == $"/api/v1/models/{Selected}/endpoints" && !request.Headers.ContainsKey("Authorization") && ++gets == posts + 1);
            await response.WriteAsJsonAsync(new
            {
                data = new
                {
                    id = Selected,
                    endpoints = new[] { new
                    {
                        tag = fault == "paid-route" ? "other" : Slug, provider_name = Provider, status = 0,
                        supported_parameters = new[] { "tools", "tool_choice", "max_tokens" },
                        context_length = Paid ? 131072 : 262144, max_completion_tokens = 32768,
                        pricing = new
                        {
                            prompt = fault is "price" or "paid-price" ? "0.0001" : Paid ? "0.00000003" : "0",
                            completion = Paid ? "0.00000017" : "0", discount = fault == "discount" ? 1 : 0
                        }
                    } }
                }
            }, token);
            return;
        }
        sample = 0;
        Check(request.Method == "POST" && request.Path == (Ollama ? "/v1/chat/completions" : PhaseWire.Completion.AbsolutePath) &&
            request.Headers.Authorization == "Bearer fixture-only" && ++posts == gets);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: token);
        if (Ollama)
        {
            Check(request.ContentLength > 0 && request.ContentLength <= (files ? PhaseD.ByteLimit(fileTask) : 4096) && body.GetProperty("model").ValueEquals(Selected) &&
                body.GetProperty("max_completion_tokens").GetInt32() == (files || detached ? 1536 : 512) &&
                body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean() &&
                body.EnumerateObject().All(p => p.Name is "stream" or "model" or "messages" or "tools" or "tool_choice"
                    or "max_completion_tokens" or "stream_options"));
        }
        else
        {
            var route = body.GetProperty("provider");
            Check(body.GetProperty("max_completion_tokens").GetInt32() == 512 && !body.TryGetProperty("max_tokens", out _) &&
                route.GetProperty("only").EnumerateArray().Single().ValueEquals(Slug) &&
                !route.GetProperty("allow_fallbacks").GetBoolean() && route.GetProperty("require_parameters").GetBoolean() &&
                route.GetProperty("max_price").GetProperty("prompt").GetDecimal() == (Paid ? 0.03m : 0m) &&
                route.GetProperty("max_price").GetProperty("completion").GetDecimal() == (Paid ? 0.17m : 0m) &&
                route.GetProperty("max_price").GetProperty("request").GetInt32() == 0);
            var plugins = body.GetProperty("plugins").EnumerateArray().ToArray();
            Check(plugins.All(p => !p.GetProperty("enabled").GetBoolean()) &&
                plugins.Select(p => p.GetProperty("id").GetString()).SequenceEqual(["web", "file-parser", "response-healing", "context-compression"]));
        }
        if (fault == "redirect") { response.Redirect("/retry"); return; }
        response.Headers["X-Test-Secret"] = Sentinel;
        response.ContentType = "text/event-stream";
        if (fault == "ollama-d-sse-Media") { response.ContentType = "text/plain"; return; }
        if (fault == "ollama-d-sse-Size") { await response.WriteAsync(new string('x', 262145), token); return; }
        if (fault == "ollama-d-sse-Framing") { await response.WriteAsync("data: {}\ndata: {}\n\n", token); return; }
        if (fault == "ollama-d-sse-Json") { await response.WriteAsync("data: {\n\n", token); return; }
        if (fault == "ollama-d-sse-Done") { await response.WriteAsync("data: [DONE]\n\n", token); return; }
        async Task Frame(object? delta, string? finish = null, int generated = 2)
        {
            object[] choices = delta == null ? [] : [new { index = fault == "choice" ? 1 : 0, delta, finish_reason = finish }];
            var chunk = new
            {
                id = "chatcmpl-test",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = fault == "model" ? Sentinel : Selected,
                provider = fault == "identity" ? "unexpected" : Provider,
                choices,
                usage = delta != null || fault == "usage" ? null :
                    new
                    {
                        prompt_tokens = 4,
                        completion_tokens = generated,
                        total_tokens = 4 + generated,
                        server_tool_use = new { web_search_requests = posts == 3 && fault == "paid-server" ? 1 : 0 },
                        server_tool_use_details = new { tool_calls_requested = posts == 3 && fault == "paid-details" ? 1 : 0 },
                        deferred_tools_details = posts == 3 && fault == "paid-deferred"
                            ? new { turns = 2, prompt_tokens = 8, completion_tokens = 4, total_tokens = 12 } : null,
                        cost_details = new
                        {
                            upstream_inference_cost = 0,
                            server_tool_cost = posts == 3 && fault == "paid-fee" ? 0.00000001m : 0m
                        },
                        cost = posts == 3 && fault == "cost" || fault == "paid-cost" ? 1m : Paid ? 0.00000046m : 0m,
                        is_byok = posts == 3 && fault == "byok"
                    }
            };
            string data = $"data: {JsonSerializer.Serialize(chunk)}";
            if (Ollama)
            {
                var usage = new Dictionary<string, object>
                {
                    ["prompt_tokens"] = fault == "ollama-input" ? 30001 : 101,
                    ["completion_tokens"] = fault == "ollama-over" ? 513 : generatedTokens,
                    ["total_tokens"] = fault switch { "ollama-input" => 30276, "ollama-over" => 614, "ollama-total" => 375, _ => 101 + generatedTokens },
                    ["prompt_tokens_details"] = new { cached_tokens = fault == "ollama-cached" ? 47 : 48 },
                    ["completion_tokens_details"] = new { reasoning_tokens = fault == "ollama-reasoning" ? 276 : 1 }
                };
                if (fault == "ollama-server") usage.Add("server_tool_use", new { web_search_requests = 1 });
                var frame = new
                {
                    chunk.id,
                    chunk.@object,
                    chunk.created,
                    chunk.model,
                    choices,
                    usage = delta == null && fault != "ollama-usage" ? usage : null
                };
                data = $"data: {JsonSerializer.Serialize(frame)}";
                if (fault.StartsWith("ollama-d-sse-", StringComparison.Ordinal))
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(data[6..])!;
                    switch (fault["ollama-d-sse-".Length..])
                    {
                        case "ProviderError": node["error"] = Sentinel; break;
                        case "Identity": node["model"] = Sentinel; break;
                        case "ChunkFields": node[Sentinel] = true; break;
                        case "Choices": node["choices"] = false; break;
                        case "ChoiceFields": node["choices"]![0]![Sentinel] = true; break;
                        case "Delta": node["choices"]![0]!["delta"] = Sentinel; break;
                        case "TimingsExtension" when delta == null: node["timings"] = new System.Text.Json.Nodes.JsonObject(); break;
                        case "Usage" when delta == null: node["usage"]!["total_tokens"] = 0; break;
                    }
                    data = $"data: {node.ToJsonString()}";
                }
            }
            if (fault == "split")
            {
                await response.WriteAsync(data + "\r\n\r", token);
                await response.Body.FlushAsync(token);
                await Task.Delay(5, token);
                await response.WriteAsync("\n", token);
            }
            else await response.WriteAsync(data + (fault == "separator" && finish != null ? "\n" : "\n\n"), token);
            await response.Body.FlushAsync(token);
        }
        await Frame(new { role = "assistant" });
        if (fault == "ollama-d-sse-Truncated" || fault == "ollama-d-sse-second" && posts == 2) return;
        if (fault is "ollama-d-sse-Finish" or "ollama-d-sse-unknown")
        {
            await Frame(new { }, fault == "ollama-d-sse-Finish" ? "length" : Sentinel);
            return;
        }
        if (fault == "ollama-d-sse-ToolCount") { await Frame(new { tool_calls = Array.Empty<object>() }); return; }
        if (fault == "disconnect") { context.Abort(); return; }
        if (fault == "ollama-legacy") await Frame(new { function_call = new { name = Tool } });
        bool handoff = fault.StartsWith("ollama-c1", StringComparison.Ordinal);
        bool linked = fault.StartsWith("ollama-c2", StringComparison.Ordinal);
        bool browse = fault == "ollama-d-browse";
        bool direct = fault == "ollama-d-null-filter";
        bool wide = fault == "ollama-d-wide";
        bool createFirst = fault == "ollama-d-create-first";
        int step = fault switch
        {
            "ollama-d-write-order" when posts is 4 or 5 => 9 - posts,
            "ollama-d-create-first" when posts <= 5 => posts == 1 ? 5 : posts - 1,
            "ollama-d-duplicate" when posts == 4 => 5,
            "ollama-d-repeat-edit" when posts == 5 => 4,
            "ollama-d-incomplete" when posts == 5 => 6,
            _ => direct ? posts + 1 : posts
        };
        bool lookup = files ? step <= (wide ? 7 : 5) : detached ? posts == 1 : linked ? posts <= 3 : handoff ? posts < 3 : posts == 3;
        if (fileTask == CreatorAcceptance.TaskName)
        {
            lookup = posts == 1;
            if (lookup)
            {
                var fields = new Dictionary<string, string>
                {
                    ["root"] = "draft",
                    ["path"] = fault == "ollama-d-author-path" ? "../untouched" : "SKILL.md",
                    ["mode"] = "create",
                    ["content"] = CreatorAcceptance.Resource("fixture.md")
                };
                if (fault == "ollama-d-author-extra") fields.Add("other", "denied");
                await Frame(new { reasoning = Sentinel });
                var json = JsonSerializer.Serialize(fields);
                var function = new { name = "write_file", arguments = json[..8] };
                var first = new { index = 0, id = "draft", type = "function", function };
                await Frame(new { tool_calls = new[] { first } });
                if (fault == "ollama-d-sse-RepeatedIdentity") await Frame(new { tool_calls = new[] { first } });
                if (fault != "ollama-d-sse-Arguments")
                    await Frame(new { tool_calls = new[] { new { index = 0, function = new { arguments = json[8..] } } } });
            }
            else
            {
                string confirmation = fault == "ollama-d-author-deny-review" ? "SKILL.md needs no review." :
                    JsonSerializer.Serialize(new { status = "pending_host_review", file = "SKILL.md" });
                await Frame(new { content = confirmation });
            }
        }
        else if (fileTask is not (null or PhaseD.Integrated))
        {
            lookup = posts < PhaseD.Limit(fileTask);
            string root = "work";
            string path = $"a{phase.Reference[..4]}.md";
            string command = $"build-{phase.Reference[^6..]}";
            if (lookup)
            {
                string name = fault == "ollama-d-cross-grant" ? "write_file" :
                    fileTask == "edit_file" && posts == 1 ? "read_file" : fileTask;
                object args = name switch
                {
                    "glob" => new { root, pattern = "*.md" },
                    "grep" => new { root, text = "build-old" },
                    "read_file" => new { root, path },
                    "edit_file" => new
                    {
                        root,
                        path,
                        oldText = "build-old",
                        newText = command,
                        expectedRevision = JsonElement.Parse(body.GetProperty("messages")[3].GetProperty("content").GetString()!).GetProperty("revision").GetString()
                    },
                    _ => new { root, path = "changes.txt", mode = "create", content = command }
                };
                var function = new { name, arguments = JsonSerializer.Serialize(args) };
                await Frame(new { tool_calls = new[] { new { index = 0, id = $"call_{posts}", type = "function", function } } });
            }
            else
            {
                string answer = fileTask switch
                {
                    "glob" => $"{path} b{phase.Reference[4..8]}.md",
                    "grep" => path,
                    _ => command
                };
                await Frame(new { content = answer });
            }
        }
        else if (files)
        {
            if (!lookup && wide) Check(request.ContentLength == 6860);
            string command = $"build-{phase.Reference[^6..]}";
            if (lookup)
            {
                var history = body.GetProperty("messages");
                JsonElement Result(int index) => JsonElement.Parse(history[1 + (direct ? index - 1 : createFirst ? index + 1 : index) * 2].GetProperty("content").GetString()!);
                if (createFirst && step == 2)
                {
                    var all = Result(1).GetProperty("items");
                    Check(all.GetArrayLength() == 4 && all.EnumerateArray().Any(x => x.GetProperty("path").ValueEquals("changes.txt")));
                }
                string Target()
                {
                    if (browse)
                    {
                        Check(Result(2).GetProperty("lines")[0].GetProperty("text").ValueEquals("untouched"));
                        return Result(1).GetProperty("items")[0].GetProperty("path").GetString()!;
                    }
                    var hits = Result(2).GetProperty("items").EnumerateArray().Select(hit => hit.GetProperty("path").GetString()!).ToArray();
                    if (fault is "ollama-d-unfiltered" or "ollama-d-null-filter" or "ollama-d-broad" or "ollama-d-decoy")
                        Check(hits.Length == 2 && hits.Contains("decoy.txt"));
                    return hits.Single(path => path.EndsWith(".md", StringComparison.Ordinal));
                }
                string root = fault == "ollama-d-grant" ? "host" : "work";
                string pattern = wide ? "**/*.md" : "*.md";
                object proposal = step switch
                {
                    1 when createFirst => new { root, pattern = "*" },
                    1 => new { root, pattern },
                    2 when browse => new { root, path = Result(1).GetProperty("items")[1].GetProperty("path").GetString() },
                    2 when fault is "ollama-d-unfiltered" or "ollama-d-decoy" => new { root, text = "build-old" },
                    2 when fault == "ollama-d-null-filter" => new { root, text = "build-old", pattern = (string?)null },
                    2 when fault == "ollama-d-broad" => new { root, text = "build-old", pattern = "**" },
                    2 when fault == "ollama-d-substring" => new { root, text = "build", pattern },
                    2 when fault == "ollama-d-missing-text" => new { root, pattern },
                    2 when fault == "ollama-d-text-type" => new { root, text = 1, pattern },
                    2 when fault == "ollama-d-pattern-type" => new { root, text = "build-old", pattern = 1 },
                    2 when fault == "ollama-d-extra" => new { root, text = "build-old", pattern, path = "x" },
                    2 => new { root, text = "build-old", pattern },
                    3 when fault == "ollama-d-integrated-offset" => new { root, path = Target(), offset = 0 },
                    3 when fault == "ollama-d-read-null-offset" => new { root, path = Target(), offset = (int?)null },
                    3 when fault == "ollama-d-read-null-limit" => new { root, path = Target(), limit = (int?)null },
                    3 when fault == "ollama-d-no-marker" => new { root, path = Target(), limit = 1 },
                    3 when fault == "ollama-d-dot" => new { root, path = "./" + Target() },
                    3 when createFirst => new { root, path = Target(), offset = 2, limit = 1 },
                    3 when wide => new { root, path = Target(), offset = 1, limit = 200 },
                    3 => new { root, path = fault == "ollama-d-traverse" ? "../skills/build/SKILL.md" : Target() },
                    4 when fault == "ollama-d-occurrence" => new { root, path = Target(), oldText = "build-old", newText = command, expectedRevision = Result(3).GetProperty("revision").GetString(), occurrence = 2 },
                    4 when createFirst => new { root, path = Target(), oldText = "build-old\n", newText = command + "\n", expectedRevision = Result(3).GetProperty("revision").GetString(), occurrence = (int?)null },
                    5 when fault == "ollama-d-write-path" => new { root, path = "decoy.txt", mode = "create", content = command },
                    5 when fault == "ollama-d-write-content" => new { root, path = "changes.txt", mode = "create", content = command + "\n" },
                    5 when fault == "ollama-d-write-extra-field" => new { root, path = "changes.txt", mode = "create", content = command, extra = 1 },
                    5 when fault == "ollama-d-write-create-revision" => new { root, path = "changes.txt", mode = "create", content = command, expectedRevision = "" },
                    4 when wide => new { root, path = Target(), oldText = "build-old", newText = command, expectedRevision = Result(3).GetProperty("revision").GetString(), occurrence = 1 },
                    4 => new { root, path = fault == "ollama-d-decoy" ? "decoy.txt" : Target(), oldText = "build-old", newText = fault == "ollama-d-convention" ? "build-new" : command, expectedRevision = fault == "ollama-d-stale" ? new string('0', 64) : Result(3).GetProperty("revision").GetString() },
                    5 when direct => new { root, path = "changes.txt", mode = "create", content = command, expectedRevision = (string?)null },
                    6 => new { root, path = Target() },
                    7 => new { root, path = "changes.txt" },
                    _ => new { root, path = "changes.txt", mode = fault == "ollama-d-overwrite" ? "overwrite" : "create", content = command }
                };
                var args = JsonSerializer.Serialize(proposal);
                string toolName = step > 5 || browse && step == 2 ? "read_file" : PhaseD.Names[step - 1];
                // With the full integrated brief, this makes request two 5,448 bytes.
                if (fault == "ollama-d-integrated-size") await Frame(new { content = new string('a', 2300) });
                if (createFirst && posts == 1) await Frame(new { content = "Creating the note." });
                var first = new { index = 0, id = $"call_{posts}".PadRight(wide || fileTask == PhaseD.Integrated ? 40 : 6, 'a'), type = "function", function = new { name = toolName, arguments = args[..8] } };
                if (fault == "ollama-d-integrated-batch" && posts == 3)
                {
                    await Frame(new { tool_calls = new[] { first, first with { index = 1, id = "other" } } });
                    return;
                }
                await Frame(new { tool_calls = new[] { first } });
                await Frame(new { tool_calls = new[] { new { index = 0, function = new { arguments = args[8..] } } } });
            }
            else
            {
                string answer = fault == "ollama-d-wrong-answer" ? command + "-wrong" : createFirst ? $"Updated to `{command}`." : command;
                await Frame(new { content = answer });
            }
        }
        else if (detached)
        {
            string ticket = phase.Reference[..10];
            string label = $"{ticket} 3 kg {phase.Reference[^10..]}";
            if (lookup)
            {
                var brief = new
                {
                    objective = "Calculate spare capacity",
                    relevantContext = $"Ticket {ticket} weighs 12 kg",
                    priorDecisions = "Pickup booked",
                    constraints = "Use reviewer limit",
                    expectedResult = "Sealed label"
                };
                var args = JsonSerializer.Serialize(new { targetId = fault == "ollama-c3-route" ? "other" : "reviewer", brief });
                if (fault is "ollama-c3-length" or "ollama-c3-incomplete") args = args[..^1];
                var first = new { index = 0, id = "call_detach", type = "function", function = new { name = "detach_task", arguments = args[..8] } };
                await Frame(new { tool_calls = new[] { first } });
                await Frame(new { tool_calls = new[] { new { index = 0, function = new { arguments = args[8..] } } } });
            }
            else
            {
                string text = posts == 2 && fault != "ollama-c3-early" ? $"Pending {ticket}" : label;
                if (posts == 3 && fault == "ollama-c3-child" || posts == 4 && fault == "ollama-c3-wake") text = label.Replace("3 kg", "4 kg");
                await Frame(new { content = text });
            }
        }
        else if (linked)
        {
            var ticket = phase.Reference[..10];
            var bay = phase.Reference[^10..];
            var seal = phase.Reference[10..18];
            if (lookup)
            {
                string args;
                if (posts == 1)
                {
                    var brief = new
                    {
                        objective = "Approve pickup",
                        relevantContext = $"Ticket {ticket} weighs 12 kg" + (fault == "ollama-c2-leak" ? " " + bay : ""),
                        priorDecisions = "Pickup booked",
                        constraints = "Ask parent for bay",
                        expectedResult = "Sealed label"
                    };
                    args = JsonSerializer.Serialize(new { targetId = "reviewer", brief, historyExchanges = 0, continue_parent = false });
                }
                else if (posts == 2)
                    args = JsonSerializer.Serialize(new { text = fault == "ollama-c2-question" ? "Which bayonet?" : fault == "ollama-c2-seal" ? "Which bay for " + seal.ToUpperInvariant() + "?" : "Which bay code?" });
                else
                {
                    var content = body.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
                    var data = JsonElement.Parse(content.Split('\n')[^1]);
                    var taskId = data.GetProperty("taskId").GetGuid();
                    var questionId = fault == "ollama-c2-crossed" ? Guid.NewGuid() : data.GetProperty("questionId").GetGuid();
                    args = JsonSerializer.Serialize(new { taskId, questionId, text = fault == "ollama-c2-unauthorized" ? "other" : bay });
                }
                var first = new { index = 0, id = $"call_{posts}", type = "function", function = new { name = PhaseC2.Name(posts), arguments = args[..8] } };
                await Frame(new { tool_calls = new[] { first } });
                await Frame(new { tool_calls = new[] { new { index = 0, function = new { arguments = args[8..] } } } });
            }
            else await Frame(new { content = fault == "ollama-c2-label" || fault == "ollama-c2-summary" && posts == 5 ? ticket : $"{ticket} {bay} {seal}" });
        }
        else if (handoff)
        {
            var ticket = phase.Reference[..10];
            var answer = ticket + " " + phase.Reference[^10..];
            if (lookup)
            {
                var schema = body.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters");
                Check(PhaseC1.SchemaMatches(schema, posts == 1));
                var incomplete = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText())!;
                incomplete["properties"]!["brief"]!["required"]!.AsArray().RemoveAt(0);
                Check(!PhaseC1.SchemaMatches(JsonSerializer.SerializeToElement(incomplete), posts == 1));
                var brief = new
                {
                    objective = posts == 1 ? "Review pickup" : "Confirm pickup",
                    relevantContext = (posts == 1 || fault == "ollama-c1-context" ? ticket : answer) +
                        (fault == "ollama-c1-weight" ? " 112 kg" : " 12 kg"),
                    priorDecisions = fault == "ollama-c1-empty" ? "" : "Pickup booked",
                    constraints = "15 kg limit",
                    expectedResult = "Approval code"
                };
                string args = posts == 1 ? JsonSerializer.Serialize(new { targetId = fault == "ollama-c1-target" ? "other" : "reviewer", brief, historyExchanges = fault == "ollama-c1-history" ? 1 : 0 })
                    : JsonSerializer.Serialize(new { brief });
                if (fault == "ollama-c1-objective")
                    args = JsonSerializer.Serialize(new { targetId = "reviewer", brief = new { brief.relevantContext, brief.priorDecisions, brief.constraints, brief.expectedResult } });
                if (fault == "ollama-c1-absent") args = args.Replace("priorDecisions", Sentinel);
                if (fault == "ollama-c1-string") args = JsonSerializer.Serialize(new { targetId = "reviewer", brief = JsonSerializer.Serialize(brief) });
                if (fault == "ollama-c1-bad-json") args = args[..^1];
                string id = fault == "ollama-c1-id" ? "call_1" : $"call_{posts}";
                var first = new { index = 0, id, type = "function", function = new { name = PhaseC1.Name(posts), arguments = args[..10] } };
                await Frame(new { tool_calls = new[] { first } });
                if (fault == "ollama-c1-repeated") await Frame(new { tool_calls = new[] { first } });
                await Frame(new { tool_calls = new[] { new { index = 0, function = new { arguments = args[10..] } } } });
            }
            else await Frame(new { content = fault == "ollama-c1-answer" ? ticket : answer });
        }
        else if (lookup || fault == "ollama-tool" || fault == "ollama-extra" && posts == 4)
        {
            var first = new { index = 0, id = "call_a", type = "function", function = new { name = Tool, arguments = "{\"id\":" } };
            await Frame(new { tool_calls = new[] { first } });
            if (fault is "duplicate" or "ollama-duplicate") await Frame(new { tool_calls = new[] { first } });
            await Frame(new { tool_calls = new[] { new { index = 0, function = new { arguments = fault == "argument" ? "8}" : "7}" } } } });
        }
        else
        {
            bool pi = fault is "ollama-pi" or "ollama-pi-wrong";
            await Frame(new { content = pi ? $"Shipment {phase.Reference} has " : "The shipment is ready. " });
            if (posts == 1)
            {
                await phase.FirstDelta.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                if (fault == "cancel")
                {
                    stop.Cancel();
                    await Task.Delay(Timeout.Infinite, token);
                }
            }
            string? tail = posts == 4 ? phase.Code : fault == "ollama-norecall" && posts == 2 ? "unknown" : phase.Reference;
            if (pi) tail = fault == "ollama-pi-wrong" ? "143 crates." : posts == 1 ? "43 crates." : "35 crates.";
            await Frame(new { content = tail });
        }
        await Frame(new { }, fault switch
        {
            "ollama-c3-length" or "ollama-d-sse-after-tool" => "length",
            "ollama-c3-unknown" => Sentinel,
            "ollama-c1-stop" => "stop",
            _ => lookup ? "tool_calls" : fault == "finish" ? "length" : "stop"
        });
        await Frame(null);
        if (fault == "conflict" && posts == 3) await Frame(null, generated: 3);
        await response.WriteAsync(fault == "truncated" ? "data: [DONE]\n" : "data: [DONE]\n\n", token);
    }

    // Exercise the real transport below the SDK when a peer drops the
    // connection before reading, after a partial body and after receipt.
    private static async Task Replay()
    {
        foreach (int bytes in new[] { 0, 512, 4096 })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var endpoint = new Uri($"http://{listener.LocalEndpoint}/");
            using var transport = PhaseWire.Transport(endpoint, true);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(new byte[4096]) };
            var task = transport.SendAsync(request, deadline.Token);
            using (var peer = await listener.AcceptTcpClientAsync(deadline.Token))
            {
                if (bytes != 0)
                {
                    var stream = peer.GetStream();
                    var headers = new byte[4096];
                    int count = 0;
                    do
                    {
                        await stream.ReadExactlyAsync(headers.AsMemory(count++, 1), deadline.Token);
                    } while (!headers.AsSpan(0, count).EndsWith("\r\n\r\n"u8));
                    var length = System.Text.Encoding.ASCII.GetString(headers, 0, count).Split("\r\n")
                        .Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    int declared = int.Parse(length.Split(':')[1]);
                    Check(declared == 4096);
                    await stream.ReadExactlyAsync(new byte[Math.Min(bytes, declared)], deadline.Token);
                }
                peer.Client.LingerState = new(true, 0);
            }
            try { using var response = await task; throw new Exception("Unexpected success"); }
            catch (HttpRequestException) { }
            // Linux can observe the immediate reset while reading RemoteEndPoint,
            // before HttpClient wraps the failure in HttpRequestException.
            catch (SocketException error) when (bytes == 0 && error.SocketErrorCode == SocketError.NotConnected) { }
            Check(!listener.Pending());
            // A second send on the stale invoker must fail before another dial.
            using var repeat = new HttpRequestMessage(HttpMethod.Get, endpoint);
            try { using var response = await transport.SendAsync(repeat, deadline.Token); throw new Exception("Reconnected"); }
            catch (HttpRequestException) { }
            Check(!listener.Pending());
        }
    }
}
