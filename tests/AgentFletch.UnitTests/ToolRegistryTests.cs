using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests;

public class ToolRegistryTests
{
    private static readonly ToolContext Context = new(Guid.NewGuid(), Guid.NewGuid(), "call-8");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Order([property: JsonPropertyName("item_id"), Required, StringLength(8)] string Id,
        [Range(1, 5)] int Count, int? Discount = null);

    private sealed class Request
    {
        public required Order Item { get; init; }
        public string? Note { get; init; }
        [JsonIgnore] public string Ignored { get; init; } = "";
        public string Computed => Item.Id;
    }

    private sealed record Reply(string ItemId, int Count);

    private sealed class Probe<T, TResult>(Func<T, TResult> run, string name = "order") : ITool<T, TResult>
    {
        public string Name => name;
        public string Description => "Record an order.";
        public int Calls { get; private set; }
        public ToolContext? Received { get; private set; }
        public CancellationToken Cancellation { get; private set; }

        public ValueTask<TResult> ExecuteAsync(T input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls++;
            Received = context;
            Cancellation = cancellationToken;
            return ValueTask.FromResult(run(input));
        }
    }

    private sealed record ValidDefaults([StringLength(3, MinimumLength = 2)] string Label = "ok")
    {
        [StringLength(3)] public string? Alias { get; init; } = "abc";
        [Range(1, 5)] public int? Rank { get; init; }
        public List<string?>? OptionalItems { get; init; } = [null];
    }

    private sealed class Transformed
    {
        private string? _name;
        [Required]
        public string? Name
        {
            get => _name;
            init => _name = value switch { "erase" => null, "blank" => " ", _ => value };
        }

        [Required(AllowEmptyStrings = true)]
        public string? Note { get; init; }

        [Range(1, 5), Required]
        public int? Rank { get; init; }

        public string[]? Items { get; init; } = [null!];
    }

    [Fact]
    public async Task RequiredAndNullabilityApplyToBoundMembersAndCollectionEntries()
    {
        using var model = new ScriptedChatClient();
        var tool = new Probe<Transformed, int>(_ => 1);
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        foreach (var json in new[]
        {
            """{"name":"ok","note":"","rank":1}""",
            """{"name":"erase","note":"","rank":1,"items":[]}""",
            """{"name":"blank","note":"","rank":1,"items":[]}""",
            """{"name":" ","note":"","rank":1,"items":[]}""",
            """{"name":"ok","note":null,"rank":1,"items":[]}""",
            """{"name":"ok","note":"","rank":null,"items":[]}""",
            """{"name":"ok","note":"","items":[]}""",
            """{"name":"ok","note":"","rank":1,"items":[null]}"""
        })
            await Assert.ThrowsAnyAsync<JsonException>(() => descriptor.InvokeAsync(json, Context, Token).AsTask());
        Assert.Equal(0, tool.Calls);
        await descriptor.InvokeAsync("""{"name":"ok","note":"","rank":1,"items":null}""", Context, Token);
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task ValidDefaultsAndNullableMembersRemainUsable()
    {
        using var model = new ScriptedChatClient();
        var tool = new Probe<ValidDefaults[], int>(values => values.Length);
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        var result = await descriptor.InvokeAsync(
            """{"input":[{},{"label":"abc","alias":null,"rank":null,"optionalItems":[null]}]}""", Context, Token);
        Assert.Equal(2, result.GetInt32());
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task SendsOnlyCachedDeclarationInExplicitModelOptions()
    {
        var tool = new Probe<Request, int>(r => r.Item.Count);
        using var model = new ScriptedChatClient(new ChatScript([new(ChatRole.Assistant, "ok")]));
        var agent = new AgentDefinition("test", "", model, [tool]);
        var descriptor = agent.ToolRegistry["order"];
        var options = new ChatOptions { Tools = [descriptor.Declaration] };
        await agent.Model.GetResponseAsync([new(ChatRole.User, "list")], options, Token);
        var sent = Assert.Single(Assert.Single(model.Requests).Options!.Tools!);
        Assert.Same(agent.ToolRegistry["order"].Declaration, sent);
        Assert.False(sent is AIFunction);
        Assert.Equal(tool.Name, sent.Name);
        Assert.Equal(tool.Description, sent.Description);
        var expected = JsonElement.Parse("""
            {"type":"object","properties":{
              "item":{"type":"object","properties":{
                "item_id":{"type":"string","pattern":"\\S","minLength":0,"maxLength":8},
                "count":{"type":"integer","minimum":1,"maximum":5},
                "discount":{"type":["integer","null"]}},
                "required":["item_id","count"],"additionalProperties":false},
              "note":{"type":["string","null"]}},
              "required":["item"],"additionalProperties":false}
            """);
        var schema = Assert.IsAssignableFrom<AIFunctionDeclaration>(sent).JsonSchema;
        Assert.True(JsonElement.DeepEquals(expected, schema), schema.GetRawText());
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task ValidatesDeserializesAndCallsOriginalInstanceWithContext()
    {
        var tool = new Probe<Request, Reply>(r => new Reply(r.Item.Id, r.Item.Count));
        using var model = new ScriptedChatClient();
        var agent = new AgentDefinition("test", "", model, [tool]);
        var result = await agent.ToolRegistry["order"].InvokeAsync(
            """{"item":{"item_id":"abc","count":2,"discount":null},"note":null}""", Context, Token);
        Assert.Equal("""{"itemId":"abc","count":2}""", result.GetRawText());
        Assert.Same(Context, tool.Received);
        Assert.Equal(Token, tool.Cancellation);
        Assert.Equal(1, tool.Calls);
    }

    [Theory]
    [InlineData(65534, true)]
    [InlineData(65535, false)]
    [InlineData(1000000, false)]
    public async Task OutputLimitIncludesJsonQuotesAndNeverRetries(int length, bool accepted)
    {
        var text = new string('x', length);
        var tool = new Probe<int, string>(_ => text);
        using var model = new ScriptedChatClient();
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        const string args = """{"input":1}""";
        if (accepted)
        {
            var result = await descriptor.InvokeAsync(args, Context, Token);
            Assert.Equal(text, result.GetString());
            Assert.Equal(65536, result.GetRawText().Length);
        }
        else
        {
            await Assert.ThrowsAnyAsync<JsonException>(() => descriptor.InvokeAsync(args, Context, Token).AsTask());
        }
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task OutputLimitCountsEscapedBytes()
    {
        var tool = new Probe<int, string>(_ => new string('\n', 32768));
        using var model = new ScriptedChatClient();
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        await Assert.ThrowsAnyAsync<JsonException>(() =>
            descriptor.InvokeAsync("""{"input":1}""", Context, Token).AsTask());
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task CancellationDuringExecutionSkipsOutputAndDoesNotRetry()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var tool = new Probe<int, LargeReply>(_ =>
        {
            cancellation.Cancel();
            return new LargeReply();
        });
        using var model = new ScriptedChatClient();
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            descriptor.InvokeAsync("""{"input":1}""", Context, cancellation.Token).AsTask());
        Assert.Equal(1, tool.Calls);
    }

    private sealed class LargeReply
    {
        public int[] Values { get; } = new int[40000];
        [JsonPropertyOrder(1)]
        public int Tail => throw new InvalidOperationException("Serialization should have stopped.");
    }

    [Fact]
    public async Task OversizedOutputStopsBeforeReadingRemainingFields()
    {
        var tool = new Probe<int, LargeReply>(_ => new LargeReply());
        using var model = new ScriptedChatClient();
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        await Assert.ThrowsAnyAsync<JsonException>(() =>
            descriptor.InvokeAsync("""{"input":1}""", Context, Token).AsTask());
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task InvalidArgumentsNeverReachTheTool()
    {
        var tool = new Probe<Request, int>(r => r.Item.Count);
        using var model = new ScriptedChatClient();
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        string[] invalid = [
            "", "{", "null", "[]", "{}", """{"item":null}""", """{"item":{}}""",
            """{"item":{"item_id":"a"}}""", """{"item":{"count":1}}""",
            """{"item":{"item_id":" ","count":1}}""", """{"item":{"item_id":"123456789","count":1}}""",
            """{"item":{"item_id":"a","count":0}}""", """{"item":{"item_id":"a","count":6}}""",
            """{"item":{"item_id":"a","count":"2"}}""", """{"item":{"item_id":"a","count":2.5}}""",
            """{"item":{"item_id":"a","count":1,"count":2}}""",
            """{"item":{"item_id":"a","count":2,"extra":true}}""",
            """{"item":{"item_id":"a","count":2},"computed":"b"}""",
            """{"item":{"item_id":"a","count":2}} {}""",
            """{"item":{"item_id":"a","count":2},"note":"text"}""".Replace("text", new string('界', 22000)),
            new string('[', 33) + new string(']', 33)
        ];
        foreach (var json in invalid)
            await Assert.ThrowsAnyAsync<JsonException>(() => descriptor.InvokeAsync(json, Context, Token).AsTask());
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task PrimitiveWrapperRequiresInputEvenWhenNullable()
    {
        var tool = new Probe<int?, int?>(n => n);
        using var model = new ScriptedChatClient();
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""
            {"type":"object","properties":{"input":{"type":["integer","null"]}},
             "required":["input"],"additionalProperties":false}
            """), descriptor.Declaration.JsonSchema));
        foreach (var json in new[] { "2", "{}", """{"input":"2"}""", """{"input":2147483648}""" })
            await Assert.ThrowsAnyAsync<JsonException>(() => descriptor.InvokeAsync(json, Context, Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            descriptor.InvokeAsync("""{"input":1}""", Context, new CancellationToken(true)).AsTask());
        Assert.Equal(0, tool.Calls);
        Assert.Equal(JsonValueKind.Null, (await descriptor.InvokeAsync("""{"input":null}""", Context, Token)).ValueKind);
        Assert.Equal(2, (await descriptor.InvokeAsync("""{"input":2}""", Context, Token)).GetInt32());
        Assert.Equal(2, tool.Calls);
    }

    [Fact]
    public async Task ValidatesEveryArrayEntry()
    {
        var tool = new Probe<Order[], int>(orders => orders.Length);
        using var model = new ScriptedChatClient();
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        await Assert.ThrowsAnyAsync<JsonException>(() => descriptor.InvokeAsync(
            """{"input":[{"item_id":"a","count":1},{"item_id":"b","count":9}]}""", Context, Token).AsTask());
        Assert.Equal(0, tool.Calls);
        Assert.Equal(1, (await descriptor.InvokeAsync("""{"input":[{"item_id":"a","count":1}]}""", Context, Token)).GetInt32());
    }

    [AttributeUsage(AttributeTargets.Property, Inherited = false)]
    private sealed class LocalOnlyAttribute : ValidationAttribute;

    private class Annotated
    {
        [Required, StringLength(3)] public virtual string? Name { get; init; }
        [Range(0, 5)] public virtual double? Amount { get; init; }
        [LocalOnly] public virtual string? Note { get; init; }
    }

    private sealed class Overridden([StringLength(2)] string? code = null) : Annotated
    {
        public override string? Name { get; init; }
        public override double? Amount { get; init; }
        public override string? Note { get; init; }
        public string? Code { get; } = code;
    }

    private sealed class Replaced : Annotated
    {
        [StringLength(6)] public override string? Name { get; init; }
        [Range(6, 10)] public override double? Amount { get; init; }
        public override string? Note { get; init; }
    }

    private class UnsupportedBase
    {
        [RegularExpression(".*")] public virtual string? Label { get; init; }
    }

    private sealed class UnsupportedOverride : UnsupportedBase
    {
        public override string? Label { get; init; }
    }

    [Fact]
    public void InheritedUnsupportedRuleFailsRegistration()
    {
        using var model = new ScriptedChatClient();
        Assert.Throws<ArgumentException>(() => new AgentDefinition("test", "", model, [new Probe<UnsupportedOverride, int>(_ => 1)]));
    }

    private sealed class CustomRequiredAttribute : RequiredAttribute
    {
        public override bool IsValid(object? value) => value is "only";
    }

    private class CustomBase
    {
        [CustomRequired] public virtual string? Name { get; init; }
    }

    private sealed class CustomOverride : CustomBase
    {
        public override string? Name { get; init; }
    }

    [Fact]
    public void InheritedCustomValidationCannotMasqueradeAsBuiltInRule()
    {
        using var model = new ScriptedChatClient();
        Assert.Throws<ArgumentException>(() => new AgentDefinition("test", "", model, [new Probe<CustomOverride, int>(_ => 1)]));
    }

    [Fact]
    public async Task InheritedSchemaKeepsConstructorRulesAndRespectsReplacements()
    {
        using var model = new ScriptedChatClient();
        var tool = new Probe<Overridden, int>(_ => 1);
        var other = new Probe<Replaced, int>(_ => 1, "other");
        var registry = new AgentDefinition("test", "", model, [tool, other]).ToolRegistry;
        var schema = registry["order"].Declaration.JsonSchema;
        var properties = schema.GetProperty("properties");
        Assert.Equal("name", Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());
        Assert.Equal(3, properties.GetProperty("name").GetProperty("maxLength").GetInt32());
        Assert.Equal("string", properties.GetProperty("name").GetProperty("type").GetString());
        Assert.Equal(0, properties.GetProperty("amount").GetProperty("minimum").GetInt32());
        Assert.Equal(5, properties.GetProperty("amount").GetProperty("maximum").GetInt32());
        Assert.Equal(2, properties.GetProperty("code").GetProperty("maxLength").GetInt32());
        await Assert.ThrowsAnyAsync<JsonException>(() => registry["order"].InvokeAsync(
            """{"name":"ok","code":"bad"}""", Context, Token).AsTask());
        Assert.Equal(0, tool.Calls);
        await registry["order"].InvokeAsync("""{"name":"ok","code":"ab"}""", Context, Token);
        var replacement = registry["other"].Declaration.JsonSchema.GetProperty("properties");
        Assert.Equal(6, replacement.GetProperty("name").GetProperty("maxLength").GetInt32());
        Assert.Equal(6, replacement.GetProperty("amount").GetProperty("minimum").GetInt32());
        foreach (var json in new[] { "{}", """{"name":"long","amount":5}""", """{"name":"toolong"}""" })
            await Assert.ThrowsAnyAsync<JsonException>(() => registry["other"].InvokeAsync(json, Context, Token).AsTask());
        await registry["other"].InvokeAsync("""{"name":"long","amount":10}""", Context, Token);
        Assert.Equal(1, tool.Calls);
        Assert.Equal(1, other.Calls);
    }

    private sealed record FloatingDefaults(float Small = float.NaN, double? Large = double.NegativeInfinity);

    [Fact]
    public async Task FiniteScalarsRejectOverflowAndMalformedJsonAndAcceptNullableValues()
    {
        using var model = new ScriptedChatClient();
        var tool = new Probe<FloatingDefaults, int>(_ => 1);
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        foreach (var json in new[]
        {
            """{"small":1e39,"large":null}""", """{"small":1,"large":1e309}""",
            """{"small":NaN,"large":null}""", """{"small":1,"large":"Infinity"}""",
            """{"small":1}""", """{"large":null}"""
        })
            await Assert.ThrowsAnyAsync<JsonException>(() => descriptor.InvokeAsync(json, Context, Token).AsTask());
        Assert.Equal(0, tool.Calls);
        await descriptor.InvokeAsync("""{"small":3e38,"large":null}""", Context, Token);
        Assert.Equal(1, tool.Calls);
    }

    private sealed record Numbers(
        [Range(0d, double.MaxValue, MinimumIsExclusive = true)] double Large = double.Epsilon,
        [Range(0, 5, MaximumIsExclusive = true)] float Small = 0,
        [Range(0d, 1.0000000000000002d)] decimal Price = 1m,
        [Range(0d, 9007199254740992d)] ulong Id = 0);

    [Fact]
    public async Task NumericRangesPreserveExactBoundariesAndValidateEffectiveValues()
    {
        using var model = new ScriptedChatClient();
        var tool = new Probe<Numbers, Numbers>(value => value);
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        foreach (var args in new[]
        {
            """{"large":0}""", """{"large":1e309}""", """{"small":5}""", """{"small":4.99999999}""",
            """{"small":-1e-40}""", """{"small":1e-100}""", """{"price":-1e-100}""", """{"price":1.0000000000000002000000000001}""",
            """{"id":9007199254740993}"""
        })
            await Assert.ThrowsAnyAsync<JsonException>(() => descriptor.InvokeAsync(args, Context, Token).AsTask());
        Assert.Equal(0, tool.Calls);
        var defaults = await descriptor.InvokeAsync("{}", Context, Token);
        Assert.Equal(double.Epsilon, defaults.GetProperty("large").GetDouble());
        var result = await descriptor.InvokeAsync(
            """{"large":1.7976931348623157e308,"small":0,"price":1.0000000000000002,"id":9007199254740992}""",
            Context, Token);
        Assert.Equal(double.MaxValue, result.GetProperty("large").GetDouble());
        Assert.Equal(1.0000000000000002m, result.GetProperty("price").GetDecimal());
        Assert.Equal(9007199254740992UL, result.GetProperty("id").GetUInt64());
        Assert.Equal(2, tool.Calls);
    }

    private sealed record Defaults([Range(1, 5)] int Count = 0)
    {
        [Range(1, 5)] public int? Limit { get; init; } = 6;
    }

    [Fact]
    public async Task ChecksNestedConstructorAndPropertyDefaultsOnTheBoundInstance()
    {
        using var model = new ScriptedChatClient();
        var tool = new Probe<Defaults[], int>(values => values.Length);
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        foreach (var args in new[] { """{"input":[{"limit":1}]}""", """{"input":[{"count":1}]}""" })
            await Assert.ThrowsAnyAsync<JsonException>(() => descriptor.InvokeAsync(args, Context, Token).AsTask());
        Assert.Equal(0, tool.Calls);
        await descriptor.InvokeAsync("""{"input":[{"count":5,"limit":null}]}""", Context, Token);
        Assert.Equal(1, tool.Calls);
    }

    private sealed record Fraction([Range(1, 2)] decimal Price);

    [Fact]
    public async Task RejectsFractionOutsideIntegerBoundsWithoutRounding()
    {
        var tool = new Probe<Fraction, decimal>(x => x.Price);
        using var model = new ScriptedChatClient();
        var descriptor = new AgentDefinition("test", "", model, [tool]).ToolRegistry["order"];
        await Assert.ThrowsAnyAsync<JsonException>(() =>
            descriptor.InvokeAsync("""{"price":2.1}""", Context, Token).AsTask());
        Assert.Equal(0, tool.Calls);
        Assert.Equal(1.5m, (await descriptor.InvokeAsync("""{"price":1.5}""", Context, Token)).GetDecimal());
    }

    [Fact]
    public void RejectsInvalidNamesDuplicatesAndUnsupportedContractsAtRegistration()
    {
        using var model = new ScriptedChatClient();
        foreach (var name in new[] { "", "bad name", "tool.", new string('a', 65) })
            Assert.Throws<ArgumentException>(() => new AgentDefinition("test", "", model, [new Probe<int, int>(i => i, name)]));
        var tool = new Probe<int, int>(i => i);
        Assert.Throws<ArgumentException>(() => new AgentDefinition("test", "", model, [tool, tool]));
        Assert.Throws<ArgumentException>(() => new AgentDefinition("test", "", model, [new Probe<object, int>(_ => 1)]));
        Assert.Throws<ArgumentException>(() => new AgentDefinition("test", "", model, [new Probe<int, Type>(_ => typeof(int))]));
    }
}
