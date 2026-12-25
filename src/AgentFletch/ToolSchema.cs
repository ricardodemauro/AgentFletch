using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace AgentFletch;

// Build the model schema and its validation plan together, once at registration.
// System.Text.Json handles exact scalar types, overflow and full DTO construction.
internal sealed record ToolSchema(JsonElement Schema, Func<JsonElement, JsonElement> Read)
{
    private sealed record Shape(JsonObject Schema, Action<JsonElement> Validate);
    private sealed record Field(string Name, Shape Shape, bool Required);
    private static JsonSerializerOptions Json => ToolDescriptor.Json;

    public static ToolSchema Create(JsonTypeInfo input)
    {
        var wrapped = input.Kind != JsonTypeInfoKind.Object;
        var shape = Build(input.Type, false, [], []);
        if (wrapped)
            shape = Object([new Field("input", shape, true)]);

        return new ToolSchema(JsonSerializer.SerializeToElement(shape.Schema, Json), root =>
        {
            shape.Validate(root);
            return wrapped ? root.GetProperty("input") : root;
        });
    }

    public static void CheckOutput(JsonTypeInfo output) => Build(output.Type, false, [], [], outputOnly: true);

    private static Shape Build(Type type, bool nullable, ValidationAttribute[] rules, HashSet<Type> path,
        bool outputOnly = false, NullabilityInfo? nullability = null)
    {
        if (Nullable.GetUnderlyingType(type) is { } inner)
        {
            type = inner;
            nullable = true;
        }
        if (!path.Add(type) || path.Count > Json.MaxDepth || type.IsAbstract ||
            type.IsDefined(typeof(System.Text.Json.Serialization.JsonConverterAttribute)))
            throw new ArgumentException($"Unsupported tool contract: {type}.");

        var info = Json.GetTypeInfo(type);
        Shape shape;
        if (info.Kind == JsonTypeInfoKind.Object && type != typeof(object))
        {
            shape = Members(info, path, outputOnly);
        }
        else if (type.IsSZArray && type != typeof(byte[]) ||
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            var element = type.GetElementType() ?? type.GenericTypeArguments[0];
            var itemNulls = nullability?.ElementType ?? nullability?.GenericTypeArguments.FirstOrDefault();
            var item = Build(element, itemNulls?.ReadState == NullabilityState.Nullable, [], path, outputOnly, itemNulls);
            shape = new Shape(new JsonObject { ["type"] = "array", ["items"] = item.Schema }, value =>
            {
                Require(value.ValueKind == JsonValueKind.Array);
                foreach (var entry in value.EnumerateArray())
                    item.Validate(entry);
            });
        }
        else
        {
            shape = Scalar(type);
        }

        path.Remove(type);
        return ApplyRules(shape, type, nullable, rules);
    }

    private static Shape Members(JsonTypeInfo info, HashSet<Type> path, bool outputOnly)
    {
        var type = info.Type;
        if (!outputOnly && (typeof(IValidatableObject).IsAssignableFrom(type) || Attributes(type).Any()))
            throw new ArgumentException($"Unsupported object validation: {type}.");
        if (info.NumberHandling != null || info.PolymorphismOptions != null || (!outputOnly && info.CreateObject == null &&
            !info.Properties.Any(p => p.AssociatedParameter != null)))
            throw new ArgumentException($"Unsupported tool object: {type}.");
        List<Field> fields = [];
        foreach (var property in info.Properties)
        {
            var parameter = property.AssociatedParameter;
            if (property.Get == null && property.Set == null)
                continue;
            if (outputOnly ? property.Get == null : property.Set == null && parameter == null)
                continue;
            if (property.IsExtensionData || property.CustomConverter != null || property.NumberHandling != null)
                throw new ArgumentException($"Unsupported tool member: {property.Name}.");
            ValidationAttribute[] annotations = outputOnly ? [] :
                [.. Attributes(property.AttributeProvider), .. Attributes(parameter?.AttributeProvider)];
            var optional = parameter?.HasDefaultValue ?? property.IsSetNullable;
            var required = property.IsRequired || !optional || annotations.OfType<RequiredAttribute>().Any();
            var nulls = property.AttributeProvider is PropertyInfo member
                ? new NullabilityInfoContext().Create(member) : null;
            var child = Build(property.PropertyType, property.IsSetNullable, annotations, path, outputOnly, nulls);
            fields.Add(new Field(property.Name, child, required));
        }
        return Object(fields);
    }

    private static Shape Scalar(Type type)
    {
        var kind = Type.GetTypeCode(type) switch
        {
            TypeCode.String => "string",
            TypeCode.Boolean => "boolean",
            >= TypeCode.SByte and <= TypeCode.UInt64 => "integer",
            TypeCode.Single or TypeCode.Double or TypeCode.Decimal => "number",
            _ when type == typeof(Guid) || type == typeof(DateTime) || type == typeof(DateTimeOffset) => "string",
            _ => throw new ArgumentException($"Unsupported tool type: {type}.")
        };
        if (type.IsEnum)
            throw new ArgumentException("Enum tool contracts are unsupported.");
        return new Shape(new JsonObject { ["type"] = kind }, value =>
        {
            if (kind == "number")
                Require(value.ValueKind == JsonValueKind.Number && double.IsFinite(value.GetDouble()) &&
                    (type != typeof(float) || float.IsFinite(value.GetSingle())));
        });
    }

    private static Shape ApplyRules(Shape shape, Type type, bool nullable, ValidationAttribute[] rules)
    {
        var schema = shape.Schema;
        var jsonType = schema["type"]!.GetValue<string>();
        List<Func<JsonElement, bool>> checks = [];
        foreach (var rule in rules)
        {
            switch (rule)
            {
                case RequiredAttribute required:
                    nullable = false;
                    if (type == typeof(string) && !required.AllowEmptyStrings)
                    {
                        schema["pattern"] = @"\S";
                        checks.Add(value => !string.IsNullOrWhiteSpace(value.GetString()));
                    }
                    break;
                case RangeAttribute range when jsonType is "number" or "integer" &&
                    (range.Minimum is int or double && range.Maximum is int or double):
                    // RangeAttribute(int, int) rounds fractional inputs to Int32.
                    // Compare the original number with the published bounds instead.
                    if (range.Minimum is double min && (!double.IsFinite(min) || Math.Abs(min) > (double)decimal.MaxValue) ||
                        range.Maximum is double max && (!double.IsFinite(max) || Math.Abs(max) > (double)decimal.MaxValue))
                        throw new ArgumentException("Unsupported tool range.");
                    var minimum = Convert.ToDecimal(range.Minimum);
                    var maximum = Convert.ToDecimal(range.Maximum);
                    if (minimum > maximum || (minimum == maximum && (range.MinimumIsExclusive || range.MaximumIsExclusive)))
                        throw new ArgumentException("Invalid tool range.");
                    checks.Add(value => value.TryGetDecimal(out var number) &&
                        (range.MinimumIsExclusive ? number > minimum : number >= minimum) &&
                        (range.MaximumIsExclusive ? number < maximum : number <= maximum));
                    schema[range.MinimumIsExclusive ? "exclusiveMinimum" : "minimum"] = JsonSerializer.SerializeToNode(range.Minimum);
                    schema[range.MaximumIsExclusive ? "exclusiveMaximum" : "maximum"] = JsonSerializer.SerializeToNode(range.Maximum);
                    break;
                case StringLengthAttribute length when type == typeof(string):
                    checks.Add(value => length.IsValid(value.GetString()));
                    schema["minLength"] = length.MinimumLength;
                    schema["maxLength"] = length.MaximumLength;
                    break;
                default:
                    throw new ArgumentException($"Unsupported validation rule: {rule.GetType()}.");
            }
        }
        if (nullable)
            schema["type"] = new JsonArray(jsonType, "null");
        return new Shape(schema, value =>
        {
            if (value.ValueKind == JsonValueKind.Null)
            {
                Require(nullable);
                return;
            }
            Require(jsonType switch
            {
                "string" => value.ValueKind == JsonValueKind.String,
                "number" or "integer" => value.ValueKind == JsonValueKind.Number,
                _ => true
            });
            shape.Validate(value);
            foreach (var check in checks)
                Require(check(value));
        });
    }

    private static IEnumerable<ValidationAttribute> Attributes(ICustomAttributeProvider? provider) =>
        provider?.GetCustomAttributes(typeof(ValidationAttribute), true).Cast<ValidationAttribute>() ?? [];

    private static Shape Object(List<Field> fields)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var field in fields)
        {
            properties.Add(field.Name, field.Shape.Schema);
            if (field.Required)
                required.Add(field.Name);
        }
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = false
        };
        return new Shape(schema, value =>
        {
            Require(value.ValueKind == JsonValueKind.Object);
            var count = 0;
            foreach (var field in fields)
            {
                if (value.TryGetProperty(field.Name, out var child))
                {
                    field.Shape.Validate(child);
                    count++;
                }
                else
                    Require(!field.Required);
            }
            Require(count == value.GetPropertyCount());
        });
    }

    private static void Require(bool valid)
    {
        if (!valid)
            throw new JsonException("Invalid tool arguments.");
    }
}
