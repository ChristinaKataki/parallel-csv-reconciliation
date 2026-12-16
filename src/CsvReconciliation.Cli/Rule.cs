using System.Text.Json;
using System.Text.Json.Serialization;

public record Rule(string[] MatchingFields, bool CaseSensitive = false, bool Trim = true)
{
    public static Rule Parse(string json)
    {
        var rule = JsonSerializer.Deserialize<Rule>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        });

        if (rule?.MatchingFields is not { Length: 1 or 2 } fields ||
            fields.Any(string.IsNullOrWhiteSpace) ||
            fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length)
            throw new ArgumentException("Specify one or two distinct names in matchingFields.");

        return rule;
    }

    public string? Normalize(string? value)
    {
        if (Trim) value = value?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        return CaseSensitive ? value : value.ToUpperInvariant();
    }
}
