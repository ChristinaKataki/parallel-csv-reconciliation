using CsvReconciliation.Infrastructure;

namespace CsvReconciliation.UnitTests;

/// <summary>Unit tests for the CSV reader.</summary>
public sealed class CsvReaderTests
{
    // Row 1 has a quoted comma and a line break inside the value (still ONE row). Row 2 has too many fields and
    // row 3 has broken quoting: both come back as malformed (no values). Row 4 is fine.
    [Fact]
    public void ReadsQuotedMultilineAndSkipsWrongWidthAndBadQuotes()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "Id,Note\n1,\"hello, world\nsecond line\"\n2,too,many\n3,bad\"quote\n4,ok\n");
            using var source = new CsvRecordReader().Open(file, ',', true);
            Assert.Equal(new[] { "Id", "Note" }, source.Columns);
            var rows = source.Read(default).ToArray();
            Assert.Equal(4, rows.Length);
            Assert.Equal("hello, world\nsecond line", rows[0].Values![1]);
            Assert.Null(rows[1].Values);
            Assert.Null(rows[2].Values);
            Assert.Equal("4", rows[3].Values![0]);
        }
        finally { File.Delete(file); }
    }

    // Without a header the columns are Column1, Column2, ... and the first line is data, not lost.
    [Fact]
    public void HeaderlessInputUsesPositionalNamesAndKeepsFirstRow()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "A;first\nB;second\n");
            using var source = new CsvRecordReader().Open(file, ';', false);
            Assert.Equal(new[] { "Column1", "Column2" }, source.Columns);
            Assert.Equal(new[] { "A", "B" }, source.Read(default).Select(row => row.Values![0]));
        }
        finally { File.Delete(file); }
    }
}
