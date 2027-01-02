using System.Text.Json;

namespace AgentFletch;

/// <summary>Opt ordinary agents into the hybrid catalog's structured refusals
/// and unresolved-effect fence. Successful typed results pass through unchanged.</summary>
public sealed class ToolErrorMiddleware
{
    internal const string Uncertain =
        """{"code":"uncertain_effect","executed":null,"retryable":false,"hint":"Stop. Check the receipt with the owner."}""";

    internal static string Reject(string code, JsonElement? schema = null) =>
        JsonSerializer.Serialize(new
        {
            code,
            executed = false,
            field = code == "invalid_arguments" ? "arguments" : null,
            expected = schema,
            hint = code switch
            {
                "invalid_arguments" => "Correct arguments to match the declared fields, types and bounds.",
                "no_progress" => "Stop. Review prior results before requesting more work.",
                "dispatch_stopped" => "Stopped before execution. Review the current grant.",
                "skill_not_loaded" => "Load the permitted skill in this run first.",
                _ => "Stop. Check the available skills and permissions."
            }
        });
}
