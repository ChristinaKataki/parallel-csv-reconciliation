namespace CsvReconciliation.Core.Domain;

/// <summary>
/// The rule that decides when two records are "the same": which column(s) form the key, and how values are compared.
/// It is built from the JSON configuration, for example:
/// <c>{ "matchingFields": ["FirstName", "LastName"], "caseSensitive": false, "trim": true }</c>
/// </summary>
public sealed class MatchingRule
{
    /// <summary>The key column names: one or two.</summary>
    public IReadOnlyList<string> Fields { get; }

    /// <summary>False (default): "ABC" equals "abc".</summary>
    public bool CaseSensitive { get; }

    /// <summary>True (default): leading and trailing spaces are ignored.</summary>
    public bool Trim { get; }

    /// <summary>
    /// How two key values are compared. "Ordinal" compares characters exactly, so the result never depends
    /// on the computer's language settings. Case is handled here, not by changing the stored values.
    /// </summary>
    public StringComparer Comparer => CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public MatchingRule(IEnumerable<string> fields, bool caseSensitive = false, bool trim = true)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var names = fields.ToArray();

        // Allowed: one or two names, none empty, no name repeated (ignoring case).
        if (names.Length is < 1 or > 2 || names.Any(string.IsNullOrWhiteSpace) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ArgumentException("Supply one or two distinct, non-empty matching fields.", nameof(fields));

        Fields = Array.AsReadOnly(names);
        CaseSensitive = caseSensitive;
        Trim = trim;
    }

    /// <summary>
    /// Finds where the key columns are in a file, from its header. Returns one column index per key field,
    /// or -1 for a field the file does not have. Done once per file, not once per row.
    /// Column names are matched ignoring case, independently of <see cref="CaseSensitive"/> (which is about values).
    /// </summary>
    public int[] Bind(IReadOnlyList<string> columns) => Fields.Select(field =>
    {
        for (var i = 0; i < columns.Count; i++)
            if (StringComparer.OrdinalIgnoreCase.Equals(field, columns[i])) return i;
        return -1;
    }).ToArray();

    /// <summary>
    /// Builds the key of one row: the values of the key columns (trimmed if configured).
    /// Returns null when a key column is missing or a key value is empty; such a row can never match anything.
    /// The key is an array with one entry per field (not one joined string), so ("ab","c") and ("a","bc") stay different.
    /// </summary>
    public string[]? KeyFor(string[] values, int[] indexes)
    {
        var key = new string[indexes.Length];
        for (var i = 0; i < indexes.Length; i++)
        {
            if (indexes[i] < 0 || indexes[i] >= values.Length) return null; // column missing in this file or row
            var value = values[indexes[i]];
            key[i] = Trim ? value.Trim() : value;
            if (key[i].Length == 0) return null;                            // empty key values never match
        }
        return key;
    }
}
