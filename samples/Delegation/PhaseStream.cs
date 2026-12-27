using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using static PhaseA;
using Gate = PhaseC1.Gate;

// Closed diagnostic vocabulary. Never include exception text or provider values.
internal enum StreamGate
{
    None, Media, Read, ReadCancelled, ReadIo, Size, Framing, Json, Done, Truncated, Pipe, Identity, ProviderError,
    ChunkFields, TimingsExtension, Choices, UsageOrder, Usage, ChoiceFields, Delta, ToolCount,
    ToolIndex, Function, CallIdentity, ToolName, RepeatedIdentity, Fragment, Finish, MissingCall,
    Arguments, Contract
}

internal sealed class PhaseStream(PhaseWire wire, PhaseLedger ledger, long start)
{
    // Entire response is bounded below. Never wait for consumer reads on tool turns.
    private readonly Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0));
    internal Stream Output => pipe.Reader.AsStream();
    private string? id;
    private string? call;
    private readonly StringBuilder arguments = new();
    private bool finished;
    private bool done;
    private decimal charge;
    private int? cached;
    private int input;
    private int output;

    internal async Task Pump(HttpResponseMessage response, CancellationTokenSource deadline)
    {
        try
        {
            ReadOnlyMemory<byte> terminal = default;
            using var lifetime = deadline;
            using (response)
            {
                var token = deadline.Token;
                wire.StreamCheck = StreamGate.Read;
                using var stream = await response.Content.ReadAsStreamAsync(token);
                var buffer = new byte[256 * 1024 + 1];
                int offset = 0, used = 0, read, pending = -1, length = 0;
                while ((read = await stream.ReadAsync(buffer.AsMemory(used), token)) != 0)
                {
                    long arrival = Stopwatch.GetTimestamp();
                    int end = used + read;
                    wire.StreamCheck = StreamGate.Size;
                    Check(end < buffer.Length);
                    for (int i = used; i < end; i++)
                    {
                        if (buffer[i] != 10) continue;
                        int size = i - offset;
                        if (size > 0 && buffer[i - 1] == '\r') size--;
                        var line = buffer.AsMemory(offset, size);
                        int begin = offset;
                        offset = i + 1;
                        wire.StreamCheck = StreamGate.Framing;
                        if (size != 0)
                        {
                            // Support one data line per event. A second field cannot
                            // stand in for a missing blank line, even across reads.
                            Check(!done && pending < 0 && !line.Span.Contains((byte)'\r'));
                            if (line.Span[0] == ':') continue;
                            Check(line.Span.StartsWith("data: "u8));
                            pending = begin;
                            length = size;
                            continue;
                        }
                        if (pending < 0) continue;
                        var frame = buffer.AsMemory(pending, offset - pending);
                        var payload = buffer.AsMemory(pending + 6, length - 6);
                        pending = -1;
                        if (payload.Span.SequenceEqual("[DONE]"u8))
                        {
                            wire.StreamCheck = StreamGate.Done;
                            Check(finished && output > 0);
                            done = true;
                            terminal = frame;
                            continue;
                        }
                        // Timestamp the read completing the original separator.
                        wire.StreamCheck = StreamGate.Json;
                        Validate(PhaseWire.Parse(payload.Span), arrival);
                        wire.StreamCheck = StreamGate.Pipe;
                        var flush = await pipe.Writer.WriteAsync(frame, token);
                        Check(!flush.IsCompleted && !flush.IsCanceled);
                    }
                    wire.StreamCheck = StreamGate.Read;
                    used = end;
                }
                token.ThrowIfCancellationRequested();
                wire.StreamCheck = StreamGate.Truncated;
                Check(done && pending < 0 && offset == used);
            }
            deadline.Token.ThrowIfCancellationRequested();
            wire.StreamCheck = StreamGate.None;
            var elapsed = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (wire.IsOllama)
            {
                Console.WriteLine($"SSE post={wire.Number} input={input} output={output} pending_account_check");
                wire.RecordResponse(elapsed, cached);
            }
            else ledger.Settle(wire.Number, elapsed, input, output, charge);
            wire.Stage = "adapter";
            await pipe.Writer.WriteAsync(terminal);
            await pipe.Writer.CompleteAsync();
        }
        catch (Exception error)
        {
            if (wire.StreamCheck == StreamGate.Read)
                wire.StreamCheck = error switch
                {
                    OperationCanceledException => StreamGate.ReadCancelled,
                    IOException => StreamGate.ReadIo,
                    _ => StreamGate.Read
                };
            await pipe.Writer.CompleteAsync(error);
            throw;
        }
    }

    private void Validate(JsonElement chunk, long arrival)
    {
        wire.StreamCheck = StreamGate.Identity;
        if (chunk.ValueKind == JsonValueKind.Object && chunk.TryGetProperty("error", out _))
            wire.StreamCheck = StreamGate.ProviderError;
        id ??= chunk.GetProperty("id").GetString();
        Check(!string.IsNullOrWhiteSpace(id) && chunk.GetProperty("id").ValueEquals(id) &&
            chunk.GetProperty("model").ValueEquals(wire.ModelId) &&
            (wire.IsOllama ? !chunk.TryGetProperty("provider", out _) : chunk.GetProperty("provider").ValueEquals(ledger.Route.Provider)) &&
            !chunk.TryGetProperty("error", out _));
        wire.StreamCheck = chunk.TryGetProperty("timings", out _) ? StreamGate.TimingsExtension : StreamGate.ChunkFields;
        if (wire.IsOllama)
            Check(chunk.GetProperty("object").ValueEquals("chat.completion.chunk") &&
                chunk.EnumerateObject().All(p => p.Name is "id" or "object" or "created" or "model" or
                    "choices" or "usage" or "system_fingerprint"));
        wire.StreamCheck = StreamGate.Choices;
        var choices = chunk.GetProperty("choices");
        if (choices.GetArrayLength() == 0)
        {
            wire.StreamCheck = StreamGate.UsageOrder;
            Check(finished && output == 0);
            wire.StreamCheck = StreamGate.Usage;
            var usage = chunk.GetProperty("usage");
            input = usage.GetProperty("prompt_tokens").GetInt32();
            output = usage.GetProperty("completion_tokens").GetInt32();
            if (wire.IsOllama)
            {
                Check(input is > 0 and <= OllamaPhase.MaxInput && output > 0 && output <= ledger.Route.MaxCompletion &&
                    usage.GetProperty("total_tokens").GetInt32() == input + output &&
                    usage.EnumerateObject().All(p => p.Name is "prompt_tokens" or "completion_tokens" or
                        "total_tokens" or "prompt_tokens_details" or "completion_tokens_details"));
                if (usage.TryGetProperty("prompt_tokens_details", out var prompt))
                {
                    var field = prompt.EnumerateObject().Single();
                    cached = field.Value.GetInt32();
                    Check(field.Name == "cached_tokens" && cached >= 0 && cached <= input);
                }
                if (usage.TryGetProperty("completion_tokens_details", out var completion))
                {
                    var field = completion.EnumerateObject().Single();
                    Check(field.Name == "reasoning_tokens" && field.Value.GetInt32() is int reasoning && reasoning >= 0 && reasoning <= output);
                }
                wire.Input = input;
                wire.Output = output;
                return;
            }
            Check(input > 0 && input <= ledger.Route.Context - output && output is > 0 and <= 512 &&
                usage.GetProperty("total_tokens").GetInt32() == input + output &&
                !usage.GetProperty("is_byok").GetBoolean());
            charge = Amount(usage.GetProperty("cost"));
            var expected = (input * ledger.Route.Prompt + output * ledger.Route.Completion) / 1000000m;
            Check(charge == expected && charge <= ledger.Route.Reserve);
            // A matching total does not prove this was a single inference.
            // Deferred runs can report only the last turn's native tokens.
            Check(!usage.TryGetProperty("deferred_tools_details", out var deferred) || deferred.ValueKind == JsonValueKind.Null);
            foreach (var name in new[] { "server_tool_use", "server_tool_use_details" })
                if (usage.TryGetProperty(name, out var tools) && tools.ValueKind != JsonValueKind.Null)
                    foreach (var tool in tools.EnumerateObject()) Check(tool.Value.GetInt32() == 0);
            if (usage.TryGetProperty("server_tool_cost", out var direct) && direct.ValueKind != JsonValueKind.Null)
                Check(Amount(direct) == 0);
            if (usage.TryGetProperty("cost_details", out var details) && details.ValueKind != JsonValueKind.Null)
                foreach (var cost in details.EnumerateObject())
                    if (cost.Value.ValueKind != JsonValueKind.Null)
                        Check(Amount(cost.Value) <= (cost.Name == "server_tool_cost" ? 0m : charge));
            return;
        }
        wire.StreamCheck = StreamGate.UsageOrder;
        Check(!finished && (!chunk.TryGetProperty("usage", out var u) || u.ValueKind == JsonValueKind.Null));
        wire.StreamCheck = StreamGate.Choices;
        var choice = choices.EnumerateArray().Single();
        wire.StreamCheck = StreamGate.ChoiceFields;
        Check(choice.GetProperty("index").GetInt32() == 0 && !choice.TryGetProperty("error", out _));
        if (wire.IsOllama)
            Check(choice.EnumerateObject().All(p => p.Name is "index" or "delta" or "finish_reason" or "logprobs"));
        wire.StreamCheck = StreamGate.Delta;
        var delta = choice.GetProperty("delta");
        if (wire.IsOllama)
            Check(delta.EnumerateObject().All(p => p.Name is "role" or "content" or "reasoning" or "reasoning_content" or "tool_calls"));
        if (delta.TryGetProperty("content", out var text) && text.GetString()?.Length > 0)
        {
            wire.Fragments++;
            if (ledger.Route.Pi || wire.Gates != null || wire.Files != null) wire.PiText.Append(text.GetString());
        }
        if (delta.TryGetProperty("tool_calls", out var calls))
        {
            wire.Stage = "model-proposal";
            wire.StreamCheck = StreamGate.ToolCount;
            wire.Gates?.At(Gate.FragmentCount);
            Check(wire.Files != null || wire.Lookup);
            var fragment = calls.EnumerateArray().Single();
            wire.StreamCheck = StreamGate.ToolIndex;
            wire.Gates?.At(Gate.Index);
            Check(fragment.GetProperty("index").GetInt32() == 0);
            wire.StreamCheck = StreamGate.Function;
            wire.Gates?.At(Gate.FunctionShape);
            var function = fragment.GetProperty("function");
            if (wire.IsOllama)
                Check(fragment.EnumerateObject().All(p => p.Name is "index" or "id" or "type" or "function") &&
                    function.EnumerateObject().All(p => p.Name is "name" or "arguments") &&
                    (!fragment.TryGetProperty("type", out var kind) || kind.ValueEquals("function")));
            if (call == null)
            {
                wire.StreamCheck = StreamGate.CallIdentity;
                wire.Gates?.At(Gate.CallId);
                call = fragment.GetProperty("id").GetString();
                Check(!string.IsNullOrWhiteSpace(call));
                wire.Gates?.At(Gate.ToolType);
                Check(fragment.GetProperty("type").ValueEquals("function"));
                wire.StreamCheck = StreamGate.ToolName;
                wire.Gates?.At(Gate.ToolName);
                if (wire.Files != null)
                {
                    Check(wire.Number < wire.PostLimit);
                    wire.Files.Select(function.GetProperty("name"));
                }
                Check(function.GetProperty("name").ValueEquals(wire.ExpectedTool));
            }
            else
            {
                wire.StreamCheck = StreamGate.RepeatedIdentity;
                wire.Gates?.At(Gate.RepeatedIdentity);
                Check(!fragment.TryGetProperty("id", out _) && !function.TryGetProperty("name", out _));
            }
            wire.StreamCheck = StreamGate.Fragment;
            wire.Gates?.At(Gate.ArgumentFragment);
            arguments.Append(function.GetProperty("arguments").GetString());
            wire.Gates?.At(Gate.StreamBoundary);
        }
        if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind != JsonValueKind.Null)
        {
            wire.StreamCheck = StreamGate.Finish;
            wire.Terminal = PhaseC3.Classify(finish);
            wire.Detached?.RecordFinish(wire.Number, wire.Terminal);
            if (wire.Lookup) wire.Gates?.At(Gate.FinishReason);
            Check(finish.ValueEquals(wire.Lookup ? "tool_calls" : "stop"));
            if (wire.Lookup)
            {
                wire.StreamCheck = StreamGate.MissingCall;
                wire.Gates?.At(Gate.MissingCall);
                Check(call != null);
                wire.StreamCheck = StreamGate.Arguments;
                wire.Gates?.At(Gate.ArgumentsJson);
                var args = PhaseWire.Parse(Encoding.UTF8.GetBytes(arguments.ToString()));
                wire.StreamCheck = StreamGate.Contract;
                if (wire.Files != null) wire.Files.Propose(wire.Number, call!, args, wire.PiText.ToString());
                else if (wire.Detached != null) wire.Detached.Propose(call!, args, wire.PiText.ToString());
                else if (wire.Linked != null) wire.Linked.Propose(wire.Number, call!, args, wire.PiText.ToString());
                else if (wire.Transfer == null) Argument(args);
                else wire.Transfer.Propose(wire.Number, call!, args, wire.PiText.ToString());
                wire.Phase.CallId = call;
            }
            wire.Stage = "accounting";
            wire.Finish = arrival;
            finished = true;
        }
    }

    internal static decimal Amount(JsonElement value)
    {
        var raw = value.GetRawText();
        Check(value.ValueKind == JsonValueKind.Number && raw.Length <= 24 && raw[0] != '-');
        decimal amount = value.GetDecimal();
        // Reject tiny values rounded to zero and unexpected precision in USD amounts.
        Check(amount == decimal.Round(amount, 12) && (amount > 0 || raw.All(c => c is '0' or '.')));
        return amount;
    }
}
