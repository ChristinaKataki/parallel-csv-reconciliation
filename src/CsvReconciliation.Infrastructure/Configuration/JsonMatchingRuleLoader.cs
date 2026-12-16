using System.Text.Json;
using System.Text.Json.Serialization;
using CsvReconciliation.Core.Domain;

namespace CsvReconciliation.Infrastructure;

/// <summary>Reads the JSON configuration file and turns it into a <see cref="MatchingRule"/>.</summary>
public static class JsonMatchingRuleLoader
{
    /// <summary>The shape of the JSON file. Defaults apply when a property is left out.</summary>
    private sealed class RuleDto
    {
        public string[]? MatchingFields { get; init; }
        public bool CaseSensitive { get; init; }          // default: false
        public bool Trim { get; init; } = true;           // default: true
        public RuleDto() { }
    }

    public static MatchingRule Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Parses the JSON text. Every problem is reported as <see cref="InvalidDataException"/> with a clear message.</summary>
    public static MatchingRule Parse(string json)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<RuleDto>(json, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,                       // "MatchingFields" and "matchingFields" both work
                ReadCommentHandling = JsonCommentHandling.Skip,           // allow // comments
                AllowTrailingCommas = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow // a typo like "casesensitiv" is an error, not ignored
            });
            if (dto?.MatchingFields is null) throw new InvalidDataException("Configuration requires matchingFields.");
            return new MatchingRule(dto.MatchingFields, dto.CaseSensitive, dto.Trim); // validates the field list
        }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid matching-rule JSON: {ex.Message}", ex); }
        catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
    }
}
