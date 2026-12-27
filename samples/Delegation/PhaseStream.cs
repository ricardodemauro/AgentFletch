using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using static PhaseA;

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
    private int input;
    private int output;

    internal async Task Pump(HttpResponseMessage response, CancellationTokenSource deadline)
    {
        try
        {
            ReadOnlyMemory<byte> terminal = default;
            using (deadline)
            using (response)
            {
                var token = deadline.Token;
                using var stream = await response.Content.ReadAsStreamAsync(token);
                var buffer = new byte[256 * 1024 + 1];
                int offset = 0, used = 0, read, pending = -1, length = 0;
                while ((read = await stream.ReadAsync(buffer.AsMemory(used), token)) != 0)
                {
                    long arrival = Stopwatch.GetTimestamp();
                    int end = used + read;
                    Check(end < buffer.Length);
                    for (int i = used; i < end; i++)
                    {
                        if (buffer[i] != 10) continue;
                        int size = i - offset;
                        if (size > 0 && buffer[i - 1] == '\r') size--;
                        var line = buffer.AsMemory(offset, size);
                        int begin = offset;
                        offset = i + 1;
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
                            Check(finished && output > 0);
                            done = true;
                            terminal = frame;
                            continue;
                        }
                        // Timestamp the read completing the original separator.
                        Validate(PhaseWire.Parse(payload.Span), arrival);
                        var flush = await pipe.Writer.WriteAsync(frame, token);
                        Check(!flush.IsCompleted && !flush.IsCanceled);
                    }
                    used = end;
                }
                token.ThrowIfCancellationRequested();
                Check(done && pending < 0 && offset == used);
            }
            var report = $"post={wire.Number} ms={(long)Stopwatch.GetElapsedTime(start).TotalMilliseconds} input={input} output={output} cost=0";
            wire.Stage = "adapter";
            ledger.Write(report);
            Console.WriteLine(report);
            await pipe.Writer.WriteAsync(terminal);
            await pipe.Writer.CompleteAsync();
        }
        catch (Exception error)
        {
            await pipe.Writer.CompleteAsync(error);
            throw;
        }
    }

    private void Validate(JsonElement chunk, long arrival)
    {
        id ??= chunk.GetProperty("id").GetString();
        Check(!string.IsNullOrWhiteSpace(id) && chunk.GetProperty("id").ValueEquals(id) &&
            chunk.GetProperty("model").ValueEquals(Model) && chunk.GetProperty("provider").ValueEquals(ledger.Route.Provider) &&
            !chunk.TryGetProperty("error", out _));
        var choices = chunk.GetProperty("choices");
        if (choices.GetArrayLength() == 0)
        {
            Check(finished && output == 0);
            var usage = chunk.GetProperty("usage");
            input = usage.GetProperty("prompt_tokens").GetInt32();
            output = usage.GetProperty("completion_tokens").GetInt32();
            Check(input is > 0 and <= 65024 && output is > 0 and <= 512 &&
                usage.GetProperty("total_tokens").GetInt32() == input + output &&
                !usage.GetProperty("is_byok").GetBoolean());
            Zero(usage.GetProperty("cost"));
            if (usage.TryGetProperty("cost_details", out var details) && details.ValueKind != JsonValueKind.Null)
                foreach (var cost in details.EnumerateObject())
                    if (cost.Value.ValueKind != JsonValueKind.Null) Zero(cost.Value);
            return;
        }
        Check(!finished && (!chunk.TryGetProperty("usage", out var u) || u.ValueKind == JsonValueKind.Null));
        var choice = choices.EnumerateArray().Single();
        Check(choice.GetProperty("index").GetInt32() == 0 && !choice.TryGetProperty("error", out _));
        var delta = choice.GetProperty("delta");
        if (delta.TryGetProperty("content", out var text) && text.GetString()?.Length > 0) wire.Fragments++;
        if (delta.TryGetProperty("tool_calls", out var calls))
        {
            wire.Stage = "model-proposal";
            Check(wire.Number == 3);
            var fragment = calls.EnumerateArray().Single();
            Check(fragment.GetProperty("index").GetInt32() == 0);
            var function = fragment.GetProperty("function");
            if (call == null)
            {
                call = fragment.GetProperty("id").GetString();
                Check(!string.IsNullOrWhiteSpace(call) && fragment.GetProperty("type").ValueEquals("function")
                    && function.GetProperty("name").ValueEquals(Tool));
            }
            else Check(!fragment.TryGetProperty("id", out _) && !function.TryGetProperty("name", out _));
            arguments.Append(function.GetProperty("arguments").GetString());
        }
        if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind != JsonValueKind.Null)
        {
            Check(finish.ValueEquals(wire.Number == 3 ? "tool_calls" : "stop"));
            if (wire.Number == 3)
            {
                Check(call != null);
                Argument(PhaseWire.Parse(Encoding.UTF8.GetBytes(arguments.ToString())));
                wire.Phase.CallId = call;
            }
            wire.Stage = "accounting";
            wire.Finish = arrival;
            finished = true;
        }
    }

    private static void Zero(JsonElement value)
    {
        var raw = value.GetRawText();
        Check(raw == "0" || raw.StartsWith("0.", StringComparison.Ordinal) && raw.Length > 2 && raw[2..].All(c => c == '0'));
    }
}
