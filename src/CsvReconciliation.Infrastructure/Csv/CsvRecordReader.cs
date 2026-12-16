using CsvReconciliation.Core.Ports;
using System.Globalization;
using CsvHelper;
using CsvHelper.Configuration;
using CsvReconciliation.Core.Application;

namespace CsvReconciliation.Infrastructure;

/// <summary>Reads CSV files with the CsvHelper library. Handles quotes, commas and line breaks inside values.</summary>
public sealed class CsvRecordReader : IRecordReader
{
    public IRecordSource Open(string source, char delimiter, bool hasHeader) => new Source(source, delimiter, hasHeader);

    /// <summary>
    /// One open file. It reads the header in the constructor, then hands out the rows one by one with
    /// <see cref="Read"/>. The file is read as a stream: it is never loaded as a whole.
    /// </summary>
    private sealed class Source : IRecordSource
    {
        private readonly StreamReader input;
        private readonly CsvParser parser;
        private bool badData;        // set by the parser when it meets broken quoting in the current row
        private bool consumed;       // a source can be read only once
        private InputRow? first;     // without a header, the first row was already read to learn the column count
        public IReadOnlyList<string> Columns { get; }

        public Source(string path, char delimiter, bool hasHeader)
        {
            input = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
            parser = new CsvParser(input, new CsvConfiguration(CultureInfo.InvariantCulture)
            {
                Delimiter = delimiter.ToString(),
                HasHeaderRecord = hasHeader,
                IgnoreBlankLines = true,
                ExceptionMessagesContainRawData = false, // keep the data out of error messages
                BadDataFound = _ => badData = true       // do not throw on bad quoting; remember it and skip that row
            });
            try
            {
                var row = Next();
                if (row is null) { Columns = Array.Empty<string>(); return; } // empty file

                if (hasHeader)
                {
                    // The first row is the header. Names must be non-empty and unique (ignoring case).
                    if (row.Values is null) throw new InvalidDataException($"Malformed CSV header in {Path.GetFileName(path)}.");
                    var headers = row.Values.Select(value => value.Trim()).ToArray();
                    if (headers.Any(string.IsNullOrWhiteSpace) || headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length)
                        throw new InvalidDataException($"CSV headers in {Path.GetFileName(path)} must be non-empty and unique (case-insensitive).");
                    Columns = headers;
                }
                else
                {
                    // No header: name the columns Column1, Column2, ... using the width of the first row,
                    // and keep that first row, because it is data and must still be returned by Read().
                    Columns = Enumerable.Range(1, row.Values?.Length ?? parser.Count).Select(i => $"Column{i}").ToArray();
                    first = row;
                }
            }
            catch
            {
                Dispose(); // do not leave the file open if the header is invalid
                throw;
            }
        }

        /// <summary>
        /// Reads the next row from the file. A row with broken quoting is returned with no values and an error text.
        /// Returns null at the end of the file.
        /// </summary>
        private InputRow? Next()
        {
            badData = false;
            try
            {
                if (!parser.Read()) return null;
                // Accessing Record is what makes the parser report broken quoting through BadDataFound.
                var values = parser.Record?.ToArray();
                return badData || values is null
                    ? new(parser.RawRow, null, "invalid CSV quoting")
                    : new(parser.RawRow, values);
            }
            catch (CsvHelperException)
            {
                // The parser could not recover at all: this is a file-level failure, not a single bad row.
                throw new InvalidDataException($"CSV parser could not recover from a malformed record near line {parser.RawRow}.");
            }
        }

        /// <summary>Returns all data rows. A row with the wrong number of fields is returned as malformed (no values).</summary>
        public IEnumerable<InputRow> Read(CancellationToken cancellationToken)
        {
            if (consumed) throw new InvalidOperationException("Record sources are single-pass.");
            consumed = true;

            var row = first; // the already-read first row of a header-less file, if any
            first = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                row ??= Next();
                if (row is null) yield break;
                yield return row.Values is { } values && values.Length != Columns.Count
                    ? new(row.Number, null, "field count differs from header/schema")
                    : row;
                row = null;
            }
        }

        public void Dispose()
        {
            parser.Dispose();
            input.Dispose();
        }
    }
}
