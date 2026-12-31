using System.Text;

namespace AgentFletch;

internal static class AgentSkills
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void ValidateId(string id)
    {
        if (!char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("Expected an alphanumeric skill ID with optional hyphens or underscores.", nameof(id));
    }

    internal static AgentRegistration Resolve(AgentRegistration agent, string? global)
    {
        var original = agent.Definition.Original;
        var effective = original;
        if (!agent.AllowedSkills.IsEmpty || agent.OnDemand != null)
        {
            if (agent.OnDemand is { } menu && (menu.AlwaysInclude.IsDefault ||
                menu.AlwaysInclude.Any(id => !agent.AllowedSkills.Contains(id, StringComparer.Ordinal))))
                throw new ArgumentException("Only selected instructions may be included.");
            var remaining = original.Limits.MaxContextBytes - Utf8.GetByteCount(original.SystemInstructions);
            var text = new StringBuilder(original.Instructions);
            var recipes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var id in agent.AllowedSkills.Order(StringComparer.Ordinal))
            {
                var header = $"\n\n## Skill: {id}\n";
                var headerBytes = Utf8.GetByteCount(header);
                if (remaining < headerBytes)
                    throw new InvalidDataException("Skill instructions exceed the context limit.");
                remaining -= headerBytes;
                var directory = Find(agent.SkillRoot, id) ?? Find(global, id)
                    ?? throw new InvalidDataException($"Missing skill '{id}'.");
                var file = Find(directory, "SKILL.md")
                    ?? throw new InvalidDataException($"Missing SKILL.md for '{id}'.");
                var body = Read(file, ref remaining);
                if (agent.OnDemand == null || agent.OnDemand.AlwaysInclude.Contains(id, StringComparer.Ordinal))
                    text.Append(header).Append(body);
                else
                    recipes.Add(id, body);
            }
            effective = new AgentDefinition(original, text.ToString());
            if (agent.OnDemand != null)
                effective = new AgentDefinition(effective, new SkillDiscovery(agent.OnDemand, recipes));
            // An initially empty prompt gains a separator before the identity.
            if (Utf8.GetByteCount(effective.SystemInstructions) > original.Limits.MaxContextBytes)
                throw new InvalidDataException("Skill instructions exceed the context limit.");
        }
        return effective == agent.Definition ? agent : new AgentRegistration(effective,
            agent.AllowedTargets, agent.AllowedSkills, agent.SkillRoot, agent.Workspace)
        { OnDemand = agent.OnDemand };
    }

    // Match the actual entry name even on case-insensitive filesystems. Roots and
    // their contents are supplied by the application and must be stable during loading.
    private static string? Find(string? root, string name)
    {
        if (root == null)
            return null;
        RejectLink(root);
        var entry = Directory.EnumerateFileSystemEntries(root)
            .SingleOrDefault(path => Path.GetFileName(path) == name);
        if (entry != null)
            RejectLink(entry);
        return entry;
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked skill entries are unsupported.");
    }

    private static string Read(string path, ref int budget)
    {
        var size = new FileInfo(path).Length;
        if (size == 0)
            throw new InvalidDataException("Empty skill file.");
        if (size > budget)
            throw new InvalidDataException("Skill instructions exceed the context limit.");
        budget -= (int)size;
        using var stream = File.OpenRead(path);
        var bytes = new byte[(int)size];
        stream.ReadExactly(bytes);
        if (stream.Length != size)
            throw new InvalidDataException("Skill changed while loading.");
        var body = Utf8.GetString(bytes.AsSpan().StartsWith("\uFEFF"u8) ? bytes.AsSpan(3) : bytes);
        if (string.IsNullOrWhiteSpace(body) || body.Contains('\0'))
            throw new InvalidDataException("Expected nonempty UTF-8 Markdown.");
        return body;
    }
}
