using Reeve.TestSelection;

return new CommandLine(Directory.GetCurrentDirectory(), Console.Out)
{
    OutputFile = Environment.GetEnvironmentVariable("GITHUB_OUTPUT"),
    SummaryFile = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"),
}.Run(args, Console.In);
