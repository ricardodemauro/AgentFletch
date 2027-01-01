using System.Collections.Immutable;

namespace AgentFletch;

/// <summary>Requested limits on a saved revision. Only a host can supply the actual grant.
/// Null on a revision means no access. Neither paths nor executable capabilities are stored.</summary>
public sealed class AgentReadScope
{
    public AgentReadScope(string? alias, IEnumerable<string> readers, IEnumerable<string> skills)
    {
        Alias = alias;
        Readers = [.. readers.Order(StringComparer.Ordinal)];
        Skills = [.. skills.Order(StringComparer.Ordinal)];
        if ((alias == null) != Readers.IsEmpty ||
            alias != null && (alias.Length is < 1 or > 24 ||
                alias.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) ||
            Readers.Any(r => r is not ("glob" or "grep" or "read_file")) ||
            Readers.Distinct(StringComparer.Ordinal).Count() != Readers.Length ||
            Readers.IsEmpty && Skills.IsEmpty || Skills.Length > 8 ||
            Skills.Distinct(StringComparer.Ordinal).Count() != Skills.Length)
            throw new ArgumentException("Invalid read scope.");
        foreach (var skill in Skills)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(skill);
            if (skill.Length > 64) throw new ArgumentException("Invalid skill ID.");
            AgentSkills.ValidateId(skill);
        }
    }

    public string? Alias { get; }
    public ImmutableArray<string> Readers { get; }
    public ImmutableArray<string> Skills { get; }

    // The validated alphabets cannot contain delimiters.
    internal string Encode() => $"v1:{Alias}:{string.Join(',', Readers)}:{string.Join(',', Skills)}";

    internal static AgentReadScope Decode(string data)
    {
        if (data.Split(':') is ["v1", var alias, var readers, var skills])
        {
            var value = new AgentReadScope(alias == "" ? null : alias,
                readers == "" ? [] : readers.Split(','), skills == "" ? [] : skills.Split(','));
            if (value.Encode() == data) return value;
        }
        throw new InvalidDataException("Unknown read scope.");
    }
}
