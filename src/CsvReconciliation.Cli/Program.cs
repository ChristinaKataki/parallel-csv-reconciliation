if (args.Contains("--help") || args.Length == 0)
{
    Console.WriteLine(Options.Usage);
    return args.Length == 0 ? 1 : 0;
}

try
{
    var options = Options.Parse(args);
    var results = Reconciliation.Run(options);
    Console.WriteLine($"Reports in {options.Output}");
    return results.Any(pair => pair.Error != null) ? 1 : 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
