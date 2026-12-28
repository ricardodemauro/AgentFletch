using AgentFletch;
using System.Text.Json;

// Only fixed labels cross the wire. The private evidence stays with the store.
internal sealed record Recovery(string Detail, string? Action = null)
{
    public static Recovery Held(string actor) => new($"{actor} · Unresolved effects. Keep this thread read-only. Stop the host and follow the operator guide in web/README.md to verify settlement or quarantine.");

    public static Recovery Claimed(string actor, string step) =>
        new($"{actor} · {step} was claimed. Confirm the earlier host has exited. Marking it interrupted ends this turn without replay.", "interrupt");

    public static bool Unsafe(ToolInvocation call) =>
        call.Status is InvocationStatus.Executing or InvocationStatus.Uncertain;

    public static Guid Record(string directory, TaskRunObservation observation)
    {
        var operation = Guid.NewGuid();
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(Path.Combine(directory, $"{operation:N}.recovery"), options);
        JsonSerializer.Serialize(file, new { operation, observation });
        file.Flush(true);
        return operation;
    }
}
