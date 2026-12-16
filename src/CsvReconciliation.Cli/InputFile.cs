using System.Globalization;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Data.Sqlite;

// Each input owns a temporary database. SQLite can spill the sort to disk.
sealed class InputFile(string? path) : IDisposable
{
    readonly SqliteConnection database = new("Data Source=;Pooling=False");
    public string[] Headers { get; private set; } = [];
    public Counts Counts { get; } = new();
    public string? Error { get; private set; }
    public long ReadMilliseconds { get; private set; }
    public bool Missing => path == null;

    public void Read(Options options, Action<string> log)
    {
        if (path == null) return;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        log($"Reading {path}");
        try
        {
            database.Open();
            database.CreateCollation("KeyOrder", string.CompareOrdinal);
            using var command = database.CreateCommand();
            command.CommandText = "CREATE TABLE rows (key TEXT COLLATE KeyOrder, fields TEXT)";
            command.ExecuteNonQuery();

            using var transaction = database.BeginTransaction();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO rows VALUES ($key, $fields)";
            var key = command.Parameters.Add("$key", SqliteType.Text);
            var fields = command.Parameters.Add("$fields", SqliteType.Text);

            foreach (var row in ReadCsv(path, options, log))
            {
                key.Value = (object?)row.Key ?? DBNull.Value;
                fields.Value = JsonSerializer.Serialize(row.Fields);
                command.ExecuteNonQuery();
            }

            command.CommandText = "CREATE INDEX by_key ON rows(key)";
            command.Parameters.Clear();
            command.ExecuteNonQuery();
            transaction.Commit();
            if (Counts.MissingKey > 0) log($"WARN {path} missing keys {Counts.MissingKey}");
        }
        catch (Exception error)
        {
            Error = $"{path} - {error.Message}";
            log($"ERROR {Error}");
        }
        finally { ReadMilliseconds = clock.ElapsedMilliseconds; }
    }

    IEnumerable<Row> ReadCsv(string file, Options options, Action<string> log)
    {
        bool badQuotes = false;
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            Delimiter = options.Delimiter,
            BadDataFound = _ => badQuotes = true
        };
        using var csv = new CsvParser(new StreamReader(file), config);
        if (!csv.Read()) yield break;
        var first = csv.Record!;
        Headers = options.HasHeader ? first :
            Enumerable.Range(1, first.Length).Select(i => $"Column{i}").ToArray();
        if ((options.HasHeader && badQuotes) || Headers.Any(string.IsNullOrWhiteSpace) ||
            Headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Headers.Length)
            throw new InvalidDataException("Invalid or duplicate column names.");
        var indices = options.Rule.MatchingFields.Select(ColumnIndex).ToArray();
        if (options.HasHeader && !csv.Read()) yield break;
        do
        {
            Counts.Total++;
            var row = csv.Record!;
            if (badQuotes || row.Length != Headers.Length)
            {
                Counts.Skipped++;
                log($"WARN {file} line {csv.RawRow} skipped malformed row");
                badQuotes = false;
                continue;
            }
            // Encode the components separately so embedded separators cannot collide.
            var parts = indices.Select(i => options.Rule.Normalize(row.ElementAtOrDefault(i))).ToArray();
            string? key = parts.Contains(null) ? null : JsonSerializer.Serialize(parts);
            if (key == null) Counts.MissingKey++;
            yield return new Row(key, row);
        } while (csv.Read());
    }

    int ColumnIndex(string name) =>
        Array.FindIndex(Headers, header => name.Equals(header, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<Row> SortedRows(string[] columns)
    {
        if (Missing) yield break;
        var indices = columns.Select(ColumnIndex).ToArray();
        using var command = database.CreateCommand();
        // rowid keeps duplicates in their original order.
        command.CommandText = "SELECT key, fields FROM rows ORDER BY key, rowid";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string? key = reader.IsDBNull(0) ? null : reader.GetString(0);
            var fields = JsonSerializer.Deserialize<string[]>(reader.GetString(1))!;
            yield return new Row(key, indices.Select(i => fields.ElementAtOrDefault(i) ?? "").ToArray());
        }
    }

    public void Dispose() => database.Dispose();
}

record Row(string? Key, string[] Fields);

public class Counts
{
    public long Total { get; set; }
    public long Skipped { get; set; }
    public long MissingKey { get; set; }
    public long Valid => Total - Skipped;
}
