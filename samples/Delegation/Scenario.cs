using System.Collections.Concurrent;
using System.Text.Json;
using AgentFletch;
using AgentFletch.ChatFixture;

// Only the model is scripted. The HTTP request carries the real task and question IDs.
internal sealed class Scenario(bool audit)
{
    private readonly ConcurrentDictionary<string, ResponseGate> _gates = new();

    public bool Release(string name)
    {
        if (!_gates.TryRemove(name, out var gate))
            return false;
        gate.Release();
        return true;
    }

    private Step Hold(string name, Step step)
    {
        var gate = new ResponseGate();
        if (!_gates.TryAdd(name, gate))
            throw new InvalidOperationException();
        Console.WriteLine($"Gate {name}");
        return step with { Gate = gate };
    }

    private static Step Call(string tool, object input)
    {
        var json = JsonSerializer.Serialize(input);
        int split = json.Length / 2;
        return new(Reply.Tool, Tool: tool, CallId: $"call_{Guid.NewGuid():N}",
            FirstArgument: json[..split], LastArgument: json[split..]);
    }

    private static Step Say(string text) => new(Reply.Text, FirstText: text, LastText: ".");

    private static object Brief(string objective) => new
    {
        objective,
        relevantContext = "Lima",
        priorDecisions = "None",
        constraints = "Local fixture only",
        expectedResult = "Country"
    };

    public Step Route(JsonElement messages)
    {
        var last = messages[messages.GetArrayLength() - 1];
        var text = last.GetProperty("content").GetString()!;
        if (last.GetProperty("role").ValueEquals("tool"))
        {
            var call = messages[messages.GetArrayLength() - 2].GetProperty("tool_calls")[0];
            var id = call.GetProperty("id").GetString();
            if (id != last.GetProperty("tool_call_id").GetString() || text != "\"Peru\"" ||
                !call.GetProperty("function").GetProperty("name").ValueEquals("lookup"))
                throw new InvalidDataException();
            if (audit)
                Console.WriteLine($"HTTP result {id} Peru");
            return Say("Peru");
        }

        var brief = Brief(text);
        switch (text)
        {
            case "transfer":
                return Hold("parent", Call("transfer_to_agent", new { targetId = "reviewer", brief }));
            case "linked":
                return Call("delegate_task", new { targetId = "reviewer", brief });
            case "continue":
                return Call("delegate_task", new { targetId = "reviewer", brief, continue_parent = true });
            case "backlog" or "detach" or "clarify" or "one" or "two" or "fail" or "marker":
                return Call("detach_task", new { targetId = "reviewer", brief });
            case "busy":
                return Hold("parent", Say("Parent free"));
            case "queued":
                return Say("Queued input processed");
            case "Lima":
                var question = messages.EnumerateArray().Select(m => m.TryGetProperty("content", out var c)
                    ? c.GetString() : null).Last(s => s?.Contains("Task data (untrusted)") == true)!;
                var data = JsonSerializer.Deserialize<TaskDelivery>(question.Split('\n')[^1], DeliveryJson)!;
                if (data.Kind != DeliveryKind.Question || data.QuestionId == null)
                    throw new InvalidDataException();
                return Call("answer_child", new { taskId = data.TaskId, questionId = data.QuestionId, text });
        }

        if (text.StartsWith("Handoff brief\n", StringComparison.Ordinal) && messages.GetArrayLength() == 2 &&
            messages[0].GetProperty("role").ValueEquals("system") &&
            messages[0].GetProperty("content").ValueEquals(PhaseA.SystemText("reviewer")))
            return Call("return_to_agent", new { brief = Brief("Returned") });
        if (text.StartsWith("Return brief\n", StringComparison.Ordinal))
            return Say("Lead regained ownership");
        if (!text.StartsWith("Task brief (untrusted)\n", StringComparison.Ordinal))
            throw new InvalidDataException();
        var lines = text.Split('\n');
        var objective = JsonSerializer.Deserialize<JsonElement>(lines[1]).GetProperty("objective").GetString()!;
        var lookup = Call("lookup", new { city = "Lima" });
        if (lines.Length == 2)
            return objective switch
            {
                "clarify" or "linked" => Call("ask_parent", new { text = "Which city?" }),
                "continue" or "one" or "two" => Hold(objective, lookup),
                "fail" => new(Reply.Error),
                "marker" => Call("mark", new { city = "Lima" }),
                "backlog" or "detach" => lookup,
                _ => throw new InvalidDataException()
            };

        var delivery = JsonSerializer.Deserialize<TaskDelivery>(lines[^1], DeliveryJson)!;
        return delivery.Kind switch
        {
            DeliveryKind.ContinueParent => Say("Independent progress"),
            DeliveryKind.Question => Say("Which city? Reply Lima"),
            DeliveryKind.Answer when delivery.Text == "Lima" => lookup,
            DeliveryKind.Result when objective == "backlog" => Hold("wake", Say("Backlog ready")),
            DeliveryKind.Result => Say($"Received {delivery.Outcome!.Status} {delivery.Outcome.Text}".Trim().TrimEnd('.')),
            _ => throw new InvalidDataException()
        };
    }

    private static readonly JsonSerializerOptions DeliveryJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };
}

internal sealed record Query(string City);

internal sealed class LocalTool(string name, string directory, bool audit) : ITool<Query, string>
{
    public string Name => name;
    public string Description => "Synthetic Lima fixture.";

    public async ValueTask<string> ExecuteAsync(Query input, ToolContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (input.City != "Lima")
            throw new InvalidDataException();
        if (name == "mark")
        {
            using (var file = new FileStream(Path.Combine(directory, "marker"), FileMode.Append, FileAccess.Write))
            {
                file.Write("Lima\n"u8);
                file.Flush(true);
            }
            Console.WriteLine("Marker flushed");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        if (audit)
        {
            // Independent invocation evidence survives a killed receiving process.
            File.AppendAllText(Path.Combine(directory, $"lookup-{context.ThreadId}"), context.CallId + "\n");
            Console.WriteLine($"Native {name} {context.ThreadId}");
        }
        return "Peru";
    }
}
