public record Options(string FolderA, string FolderB, Rule Rule, string Output,
    int Threads, string Delimiter, bool HasHeader)
{
    public const string Usage = """
        --folder-a PATH --folder-b PATH --config FILE [--output NEW_PATH]
        [--threads 1..64] [--delimiter CHAR|tab] [--no-header]
        """;

    public static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            if (flag == "--no-header")
            {
                values.Add(flag, "");
                continue;
            }
            if (flag is not ("--folder-a" or "--folder-b" or "--config" or "--output" or "--threads" or "--delimiter"))
                throw new ArgumentException($"Unknown option {flag}");
            if (++i == args.Length || args[i].StartsWith("--"))
                throw new ArgumentException($"Missing value for {flag}");
            values.Add(flag, args[i]);
        }

        string Required(string name) => values.GetValueOrDefault(name)
            ?? throw new ArgumentException($"Required option {name}");

        string a = Required("--folder-a");
        string b = Required("--folder-b");
        if (!Directory.Exists(a) || !Directory.Exists(b))
            throw new ArgumentException("Both input folders must exist.");

        int threads = Math.Min(4, Environment.ProcessorCount);
        if (values.TryGetValue("--threads", out var count) &&
            (!int.TryParse(count, out threads) || threads is < 1 or > 64))
            throw new ArgumentException("Use 1 to 64 threads.");

        string delimiter = values.GetValueOrDefault("--delimiter", ",");
        if (delimiter == "tab") delimiter = "\t";
        if (delimiter.Length != 1 || delimiter is "\"" or "\r" or "\n" or "\0")
            throw new ArgumentException("Invalid delimiter.");

        var output = values.GetValueOrDefault("--output", $"reconcile-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Path.GetRandomFileName()}");
        if (Path.Exists(output)) throw new ArgumentException("Choose a new output path.");
        var rule = Rule.Parse(File.ReadAllText(Required("--config")));
        return new Options(a, b, rule, output, threads, delimiter, !values.ContainsKey("--no-header"));
    }
}
