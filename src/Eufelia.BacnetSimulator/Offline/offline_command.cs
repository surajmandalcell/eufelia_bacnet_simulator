namespace Eufelia.FieldNode.Offline;

internal static class OfflineCommand
{
    private const string Usage = """
        eufelia-fieldnode offline COMMAND [options]
          --runtime-version   Print the actual .NET runtime version and exit
          replay       Play a CSV or Excel history on a shared clock
          forecast     Estimate the next day and week from recorded values
          synthesize   Create a synthetic site template from point histories
          scenario     Compare equipment responses under different conditions
          year         Simulate a calendar year with optional checkpoints
        Use offline COMMAND --help for options. These commands run without a network listener.
        """;

    internal static int Run(string[] args)
    {
        switch (args)
        {
            case [] or ["--help"] or ["-h"]: Console.WriteLine(Usage); return 0;
            case ["--runtime-version"]: Console.WriteLine(Environment.Version); return 0;
            case ["replay", .. var replay]: return ReplayCommand.Run(replay);
            case ["forecast", .. var forecast]: return ForecastCommand.Run(forecast);
            case ["synthesize", .. var synthesize]: return SynthesizeCommand.Run(synthesize);
            case ["scenario", .. var scenario]: return ScenarioCommand.Run(scenario);
            case ["year", .. var year]: return YearCommand.Run(year);
            default:
                Console.Error.WriteLine($"Unknown offline command '{args[0]}'. Run offline --help.");
                return 2;
        }
    }
}
