using System.Diagnostics;
using ConsoleAppFramework;
using Respect.CommandLine;
using Respect.CommandLine.Benchmarks.Shared;
using Spectre.Console;
using Spectre.Console.Cli;
using Scl = System.CommandLine;

namespace Respect.CommandLine.Benchmarks;

internal static class Program
{
    private const int LargeCount = 1000;
    private const int WarmupIterations = 6;
    private const int CalibrationIterations = 5;
    private const double TargetMilliseconds = 200;
    private const int MaxIterations = 20_000;

    private static readonly string[] InvokeArgs = ["cmd-999", "--kind", "fast", "target"];
    private static readonly string[] HelpArgs = ["--help"];

    private static void Main()
    {
        Console.WriteLine("Respect.CommandLine cross-framework benchmark");
        Console.WriteLine(
            $"Respect {typeof(CommandLineApplication).Assembly.GetName().Version}, " +
            "Respect.Typed (generated), ConsoleAppFramework 5.8.1, System.CommandLine 3.0.1, Spectre.Console.Cli 0.57.2");
        Console.WriteLine(
            $"{Environment.MachineName}, {Environment.ProcessorCount} logical cores, " +
            $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        Console.WriteLine();

        Measure(
            "cold 1 command + invoke",
            () =>
            {
                var (app, _) = BuildRespect(1);
                return RunRespect(app, ["cmd-0", "--kind", "fast", "target"]);
            },
            () =>
            {
                var (root, configuration) = BuildScl(1);
                return RunScl(root, configuration, ["cmd-0", "--kind", "fast", "target"]);
            },
            () => BuildSpectre(1).Run(["cmd-0", "--kind", "fast", "target"]));

        Measure(
            "cold 1000 commands + invoke",
            () =>
            {
                var (app, _) = BuildRespect(LargeCount);
                return RunRespect(app, InvokeArgs);
            },
            () =>
            {
                var (root, configuration) = BuildScl(LargeCount);
                return RunScl(root, configuration, InvokeArgs);
            },
            () => BuildSpectre(LargeCount).Run(InvokeArgs),
            () => RunTyped(InvokeArgs),
            () =>
            {
                var app = ConsoleApp.Create();
                app.Run(InvokeArgs);
                return 0;
            });

        var (respectApp, _) = BuildRespect(LargeCount);
        var (sclRoot, sclConfiguration) = BuildScl(LargeCount);
        var spectreApp = BuildSpectre(LargeCount);
        var cafApp = ConsoleApp.Create();
        EnsureRunning(respectApp.RunAsync(InvokeArgs).AsTask().GetAwaiter().GetResult(), "respect warmup");
        EnsureRunning(RunScl(sclRoot, sclConfiguration, InvokeArgs), "scl warmup");
        EnsureRunning(spectreApp.Run(InvokeArgs), "spectre warmup");
        cafApp.Run(InvokeArgs);

        Measure(
            "warm invoke, 1000 commands",
            () => RunRespect(respectApp, InvokeArgs),
            () => RunScl(sclRoot, sclConfiguration, InvokeArgs),
            () => spectreApp.Run(InvokeArgs),
            () => RunTyped(InvokeArgs),
            () =>
            {
                cafApp.Run(InvokeArgs);
                return 0;
            });

        Measure(
            "root --help, 1000 commands",
            () => RunRespect(respectApp, HelpArgs),
            () => RunScl(sclRoot, sclConfiguration, HelpArgs),
            () => spectreApp.Run(HelpArgs));
    }

    private static void Measure(
        string name,
        Func<int> respect,
        Func<int> systemCommandLine,
        Func<int> spectre,
        Func<int>? typed = null,
        Func<int>? consoleAppFramework = null)
    {
        Console.WriteLine($"== {name}");
        WriteResult("Respect.CommandLine", MeasureOne(respect, "Respect warmup"));

        if (typed is not null)
        {
            WriteResult("Respect.Typed (gen)", MeasureOne(typed, "Respect.Typed warmup"));
        }

        if (consoleAppFramework is not null)
        {
            WriteResult("ConsoleAppFramework", MeasureOne(consoleAppFramework, "ConsoleAppFramework warmup"));
        }

        WriteResult("System.CommandLine", MeasureOne(systemCommandLine, "System.CommandLine warmup"));
        WriteResult("Spectre.Console.Cli", MeasureOne(spectre, "Spectre warmup"));
        Console.WriteLine();
    }

    private static void WriteResult(string framework, (int Iterations, double Ms, long Bytes) result)
    {
        Console.WriteLine(
            $"{framework,-22} n={result.Iterations,5}  {result.Ms,9:F3} ms/op  {result.Bytes,12:N0} B/op");
    }

    private static (int Iterations, double Ms, long Bytes) MeasureOne(Func<int> action, string label)
    {
        for (var index = 0; index < WarmupIterations; index++)
        {
            EnsureRunning(action(), label);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var calibration = Stopwatch.StartNew();

        for (var index = 0; index < CalibrationIterations; index++)
        {
            EnsureRunning(action(), label);
        }

        calibration.Stop();

        var single = Math.Max(
            calibration.Elapsed.TotalMilliseconds / CalibrationIterations,
            0.001);
        var iterations = Math.Clamp(
            (int)Math.Round(TargetMilliseconds / single),
            1,
            MaxIterations);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();

        for (var index = 0; index < iterations; index++)
        {
            EnsureRunning(action(), label);
        }

        sw.Stop();
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - bytesBefore;

        return (iterations, sw.Elapsed.TotalMilliseconds / iterations, bytes / iterations);
    }

    private static void EnsureRunning(int result, string label)
    {
        if (result != 0)
        {
            throw new InvalidOperationException($"{label} returned {result}.");
        }
    }

    private static int RunRespect(CommandLineApplication app, string[] args)
        => app.RunAsync(args).AsTask().GetAwaiter().GetResult();

    private static int RunTyped(string[] args)
        => TypedBenchHost.RunAsync(args).AsTask().GetAwaiter().GetResult();

    private static (CommandLineApplication App, CommandRegistry Registry) BuildRespect(int count)
    {
        var registry = new CommandRegistry();

        for (var index = 0; index < count; index++)
        {
            _ = registry.Register(new CommandContribution
            {
                SourceId = "bench",
                Descriptor = new CommandDescriptor
                {
                    Id = new CommandId($"bench.cmd-{index}"),
                    Name = $"cmd-{index}",
                    Summary = $"Run command {index}.",
                    Options =
                    [
                        new OptionDescriptor
                        {
                            Name = "kind",
                            Short = 'k',
                            Arity = Arity.ExactlyOne,
                            ValueType = new ValueTypeRef(ValueTypeNames.String),
                            AllowedValues = ["fast", "safe"],
                            Summary = "Execution kind.",
                        },
                        new OptionDescriptor
                        {
                            Name = "verbose",
                            Short = 'v',
                            Summary = "Verbose output.",
                        },
                    ],
                    Arguments =
                    [
                        new ArgumentDescriptor
                        {
                            Name = "target",
                            Arity = Arity.ZeroOrOne,
                            Summary = "Target name.",
                        },
                    ],
                },
            });
        }

        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "app",
            Version = "1.0.0",
            StandardOutput = TextWriter.Null,
            StandardError = TextWriter.Null,
            HandleConsoleCancellation = false,
        });

        app.Handlers.Add(new CommandId($"bench.cmd-{count - 1}"), context =>
        {
            _ = context.Values.GetValueOrDefault<string>("kind");
            _ = context.Values.GetValueOrDefault<bool>("verbose");
            _ = context.Values.GetValueOrDefault<string>("target");
            return 0;
        });

        return (app, registry);
    }

    private static (Scl.RootCommand Root, Scl.InvocationConfiguration Configuration) BuildScl(int count)
    {
        var root = new Scl.RootCommand("app");

        for (var index = 0; index < count; index++)
        {
            var command = new Scl.Command($"cmd-{index}", $"Run command {index}.");
            var kind = new Scl.Option<string>("--kind", "-k")
            {
                Arity = Scl.ArgumentArity.ExactlyOne,
                Description = "Execution kind.",
            };
            kind.AcceptOnlyFromAmong("fast", "safe");
            var verbose = new Scl.Option<bool>("--verbose", "-v")
            {
                Description = "Verbose output.",
            };
            var target = new Scl.Argument<string>("target")
            {
                Arity = Scl.ArgumentArity.ZeroOrOne,
                Description = "Target name.",
            };

            command.Add(kind);
            command.Add(verbose);
            command.Add(target);
            command.SetAction(parseResult =>
            {
                _ = parseResult.GetValue(kind);
                _ = parseResult.GetValue(verbose);
                _ = parseResult.GetValue(target);
                return 0;
            });
            root.Add(command);
        }

        var configuration = new Scl.InvocationConfiguration
        {
            Output = TextWriter.Null,
            Error = TextWriter.Null,
        };

        return (root, configuration);
    }

    private static int RunScl(
        Scl.RootCommand root,
        Scl.InvocationConfiguration configuration,
        string[] args)
        => root.Parse(args).Invoke(configuration);

    private static CommandApp BuildSpectre(int count)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(TextWriter.Null),
        });

        var app = new CommandApp();
        app.Configure(configurator =>
        {
            configurator.ConfigureConsole(console);

            for (var index = 0; index < count; index++)
            {
                configurator.AddCommand<BenchCommand>($"cmd-{index}");
            }
        });

        return app;
    }

    public sealed class BenchCommand : Command<BenchSettings>
    {
        public override int Execute(
            Spectre.Console.Cli.CommandContext context,
            BenchSettings settings,
            CancellationToken cancellationToken)
        {
            _ = settings.Kind;
            _ = settings.Verbose;
            _ = settings.Target;
            return 0;
        }
    }

    public sealed class BenchSettings : CommandSettings
    {
        [CommandOption("-k|--kind <KIND>")]
        public string? Kind { get; init; }

        [CommandOption("-v|--verbose")]
        public bool Verbose { get; init; }

        [CommandArgument(0, "[TARGET]")]
        public string? Target { get; init; }
    }
}
