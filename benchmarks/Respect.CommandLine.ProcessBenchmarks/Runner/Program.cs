using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Respect.CommandLine.ProcessBenchmarks;

internal static class Program
{
    private const string Respect = "Respect.CommandLine";
    private const string RespectTyped = "Respect.Typed (gen)";
    private const string ConsoleAppFramework = "ConsoleAppFramework";
    private const string SystemCommandLine = "System.CommandLine";
    private const string Spectre = "Spectre.Console.Cli";

    private static int Main(string[] args)
    {
        var iterations = 11;
        var warmup = 2;

        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--iterations" && index + 1 < args.Length)
            {
                iterations = int.Parse(args[++index], CultureInfo.InvariantCulture);
            }
            else if (args[index] == "--warmup" && index + 1 < args.Length)
            {
                warmup = int.Parse(args[++index], CultureInfo.InvariantCulture);
            }
        }

        var root = FindRepositoryRoot();
        var configuration = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.Ordinal)
            ? "Release"
            : "Debug";

        var frameworks = new[]
        {
            new Framework(Respect, Executable(root, configuration, "Cli.Respect")),
            new Framework(RespectTyped, Executable(root, configuration, "Cli.RespectTyped")),
            new Framework(ConsoleAppFramework, Executable(root, configuration, "Cli.ConsoleAppFramework")),
            new Framework(SystemCommandLine, Executable(root, configuration, "Cli.SystemCommandLine")),
            new Framework(Spectre, Executable(root, configuration, "Cli.Spectre")),
        };

        Console.WriteLine("Respect.CommandLine real process-start benchmark");
        Console.WriteLine(
            $"Respect {typeof(Respect.CommandLine.CommandLineApplication).Assembly.GetName().Version}, " +
            "Respect.Typed (generated), ConsoleAppFramework 5.8.1, System.CommandLine 3.0.1, Spectre.Console.Cli 0.57.2");
        Console.WriteLine(
            $"{Environment.MachineName}, {Environment.ProcessorCount} logical cores, " +
            $"{RuntimeInformation.FrameworkDescription}");
        Console.WriteLine();

        var scenarios = new[]
        {
            new Scenario("startup + 1 command + invoke", 1, ["cmd-0", "--kind", "fast", "target"]),
            new Scenario("startup + 1000 commands + invoke", 1000, ["cmd-999", "--kind", "fast", "target"]),
            new Scenario("startup + 1000 commands + --help", 1000, ["--help"]),
        };

        foreach (var scenario in scenarios)
        {
            // The generated fast path is an invocation optimization; help materializes the full
            // catalog. The 1-command fixture does not have equivalent 1000-command generated
            // metadata, so generated/CAF rows appear on the 1000-command invoke scenario.
            var activeFrameworks = scenario.Count == 1000
                && scenario.Arguments.Length > 0
                && !string.Equals(scenario.Arguments[0], "--help", StringComparison.Ordinal)
                ? frameworks
                : frameworks
                    .Where(static framework => !string.Equals(framework.Name, RespectTyped, StringComparison.Ordinal)
                        && !string.Equals(framework.Name, ConsoleAppFramework, StringComparison.Ordinal))
                    .ToArray();

            MeasureScenario(scenario, activeFrameworks, iterations, warmup);
        }

        return 0;
    }

    private static void MeasureScenario(
        Scenario scenario,
        Framework[] frameworks,
        int iterations,
        int warmup)
    {
        Console.WriteLine($"== {scenario.Name}");

        foreach (var framework in frameworks)
        {
            for (var index = 0; index < warmup; index++)
            {
                _ = RunProcess(framework.Path, scenario.Count, scenario.Arguments);
            }
        }

        var samples = new List<double>[frameworks.Length];

        for (var index = 0; index < samples.Length; index++)
        {
            samples[index] = new List<double>(iterations);
        }

        // Interleave the frameworks so a transient burst of machine load is spread across them.
        for (var round = 0; round < iterations; round++)
        {
            for (var offset = 0; offset < frameworks.Length; offset++)
            {
                var frameworkIndex = (round + offset) % frameworks.Length;
                var framework = frameworks[frameworkIndex];
                samples[frameworkIndex].Add(RunProcess(framework.Path, scenario.Count, scenario.Arguments));
            }
        }

        var medians = new double[frameworks.Length];

        for (var index = 0; index < frameworks.Length; index++)
        {
            samples[index].Sort();
            medians[index] = Median(samples[index]);
        }

        Console.WriteLine($"{"Framework",-22} {"median ms",12} {"min ms",10} {"relative",10}");

        for (var index = 0; index < frameworks.Length; index++)
        {
            Console.WriteLine(
                $"{frameworks[index].Name,-22} {medians[index],12:F2} {samples[index][0],10:F2} " +
                $"{(medians[index] / medians[0]),10:F2}x");
        }

        Console.WriteLine();
    }

    private static double Median(List<double> sorted)
    {
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 0
            ? (sorted[middle - 1] + sorted[middle]) / 2
            : sorted[middle];
    }

    private static double RunProcess(string executable, int count, string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.Environment["BENCH_COUNT"] = count.ToString(CultureInfo.InvariantCulture);

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var stopwatch = Stopwatch.StartNew();
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start '{executable}'.");
        var drainOutput = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var drainError = process.StandardError.BaseStream.CopyToAsync(Stream.Null);

        process.WaitForExit();
        stopwatch.Stop();
        Task.WhenAll(drainOutput, drainError).GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"'{executable}' exited with {process.ExitCode} for '{string.Join(' ', arguments)}'.");
        }

        return stopwatch.Elapsed.TotalMilliseconds;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Respect.CommandLine.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }

    private static string Executable(string root, string configuration, string name)
    {
        var directory = Path.Combine(
            root,
            "benchmarks",
            "Respect.CommandLine.ProcessBenchmarks",
            name,
            "bin",
            configuration,
            "net10.0");
        var executable = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);

        if (!File.Exists(executable))
        {
            throw new FileNotFoundException(
                $"Missing benchmark CLI '{executable}'. Build the Runner project first.",
                executable);
        }

        return executable;
    }

    private sealed record Framework(string Name, string Path);

    private sealed record Scenario(string Name, int Count, string[] Arguments);
}
