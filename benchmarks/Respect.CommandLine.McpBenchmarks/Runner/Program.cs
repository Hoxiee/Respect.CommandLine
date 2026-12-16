using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Respect.CommandLine;

namespace Respect.CommandLine.McpBenchmarks;

internal static class Program
{
    private const int LargeCount = 1000;
    private const string RespectSubject = "Respect.CommandLine";
    private const string McpSubject = "Respect.CommandLine.Mcp";
    private const int WarmupIterations = 6;
    private const int CalibrationIterations = 5;
    private const double TargetMilliseconds = 200;
    private const int MaxIterations = 20_000;
    private const string ProcessBenchmarksFolder = "Respect.CommandLine.ProcessBenchmarks";
    private const string McpBenchmarksFolder = "Respect.CommandLine.McpBenchmarks";

    private const string ModernMetaJson =
        """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"mcp-benchmarks","version":"1.0"}}""";

    private static int Main(string[] args)
    {
        var iterations = 11;
        var warmup = 2;
        var requests = 16;
        var suite = "all";
        var json = false;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--iterations" when index + 1 < args.Length:
                    iterations = int.Parse(args[++index], CultureInfo.InvariantCulture);
                    break;
                case "--warmup" when index + 1 < args.Length:
                    warmup = int.Parse(args[++index], CultureInfo.InvariantCulture);
                    break;
                case "--requests" when index + 1 < args.Length:
                    requests = int.Parse(args[++index], CultureInfo.InvariantCulture);
                    break;
                case "--suite" when index + 1 < args.Length:
                    suite = args[++index];
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown benchmark argument '{args[index]}'.", nameof(args));
            }
        }

        if (requests <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(args), requests, "requests must be positive.");
        }

        if (iterations <= 0 || warmup < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(args), "iterations must be positive and warmup non-negative.");
        }

        var runInProcess = suite is "all" or "inprocess";
        var runProcess = suite is "all" or "process";

        if (!runInProcess && !runProcess)
        {
            throw new ArgumentException("suite must be 'all', 'inprocess', or 'process'.", nameof(args));
        }

        var inProcess = new List<InProcessResult>();
        var process = new List<ProcessResult>();

        if (runInProcess)
        {
            RunInProcessBenchmarks(inProcess, requests);
        }

        if (runProcess)
        {
            RunProcessBenchmarks(process, iterations, warmup);
        }

        if (json)
        {
            WriteJson(inProcess, process);
        }
        else
        {
            WriteReport(inProcess, process);
        }

        return 0;
    }

    private static void RunInProcessBenchmarks(List<InProcessResult> results, int requests)
    {
        var application1 = BuildApplication(1);
        var application1000 = BuildApplication(LargeCount);
        var server1000 = McpServer.Create(application1000);

        Measure(
            "manifest/describe (1 tool, cold projection)",
            async () =>
            {
                var server = McpServer.Create(application1);
                var manifest = await server.DescribeAsync().ConfigureAwait(false);
                _ = manifest.ToJsonString();
            },
            operationsPerIteration: 1,
            results);

        Measure(
            "manifest/describe (1000 tools, cold projection)",
            async () =>
            {
                var server = McpServer.Create(application1000);
                var manifest = await server.DescribeAsync().ConfigureAwait(false);
                _ = manifest.ToJsonString();
            },
            operationsPerIteration: 1,
            results);

        // Populate the cached projection once so the warm measurement isolates manifest
        // generation and JSON serialization rather than the one-time catalog projection.
        _ = server1000.DescribeAsync().AsTask().GetAwaiter().GetResult();

        Measure(
            "manifest/describe (1000 tools, warm projection)",
            async () =>
            {
                var manifest = await server1000.DescribeAsync().ConfigureAwait(false);
                _ = manifest.ToJsonString();
            },
            operationsPerIteration: 1,
            results);

        var listPayload = BuildPayload(requests, id => Request(id, "tools/list"));
        var callPayload = BuildPayload(
            requests,
            id => Request(
                id,
                "tools/call",
                $$$"""{"name":"bench.cmd-{{{LargeCount - 1}}}","arguments":{"kind":"fast","verbose":true,"target":"target"}}"""));

        _ = server1000.DescribeAsync().AsTask().GetAwaiter().GetResult();
        ValidateSession(server1000, listPayload, requests, "tools/list");
        ValidateSession(server1000, callPayload, requests, "tools/call");

        Measure(
            $"in-memory stream, {requests} x tools/list per run (1000 tools)",
            () => RunSessionAsync(server1000, listPayload),
            operationsPerIteration: requests,
            results);

        Measure(
            $"in-memory stream, {requests} x tools/call per run (1000 tools)",
            () => RunSessionAsync(server1000, callPayload),
            operationsPerIteration: requests,
            results);

        var singleListPayload = BuildPayload(1, id => Request(id, "tools/list"));
        var singleCallPayload = BuildPayload(
            1,
            id => Request(
                id,
                "tools/call",
                $$$"""{"name":"bench.cmd-{{{LargeCount - 1}}}","arguments":{"kind":"fast","verbose":true,"target":"target"}}"""));

        Measure(
            "fresh in-memory session, 1 x tools/list (1000 tools)",
            () => RunSessionAsync(server1000, singleListPayload),
            operationsPerIteration: 1,
            results);

        Measure(
            "fresh in-memory session, 1 x tools/call (1000 tools)",
            () => RunSessionAsync(server1000, singleCallPayload),
            operationsPerIteration: 1,
            results);
    }

    private static StaticCommandLineApplication BuildApplication(int count)
    {
        var builder = StaticCommandLineApplication.Create("app", "1.0.0")
            .Summary("Respect.CommandLine MCP benchmark application.");

        for (var index = 0; index < count; index++)
        {
            _ = builder.Command(BenchCommands.Create(index), BenchCommands.Handle);
        }

        return builder.AddMcp().Build();
    }

    private static void Measure(
        string scenario,
        Func<Task> action,
        int operationsPerIteration,
        List<InProcessResult> results)
    {
        var (iterations, milliseconds, bytes) = MeasureOne(action, scenario, operationsPerIteration);
        results.Add(new InProcessResult(scenario, iterations, operationsPerIteration, milliseconds, bytes));
    }

    private static (int Iterations, double MillisecondsPerOperation, long BytesPerOperation) MeasureOne(
        Func<Task> action,
        string label,
        int operationsPerIteration)
    {
        for (var index = 0; index < WarmupIterations; index++)
        {
            Run(action, label);
        }

        Collect();

        var calibration = Stopwatch.StartNew();

        for (var index = 0; index < CalibrationIterations; index++)
        {
            Run(action, label);
        }

        calibration.Stop();

        var single = Math.Max(
            calibration.Elapsed.TotalMilliseconds / CalibrationIterations / operationsPerIteration,
            0.001);
        var iterations = Math.Clamp(
            (int)Math.Round(TargetMilliseconds / single),
            1,
            MaxIterations);

        Collect();

        var bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
        var stopwatch = Stopwatch.StartNew();

        for (var index = 0; index < iterations; index++)
        {
            Run(action, label);
        }

        stopwatch.Stop();
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - bytesBefore;
        var operations = (long)iterations * operationsPerIteration;

        return (
            iterations,
            stopwatch.Elapsed.TotalMilliseconds / operations,
            bytes / operations);
    }

    private static void Run(Func<Task> action, string label)
    {
        try
        {
            action().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"{label} failed.", exception);
        }
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static string Request(int id, string method, string? parametersJson = null)
    {
        var parameters = parametersJson is null
            ? new JsonObject()
            : JsonNode.Parse(parametersJson)!.AsObject();
        parameters["_meta"] = JsonNode.Parse(ModernMetaJson);

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        };
        return request.ToJsonString();
    }

    private static byte[] BuildPayload(int count, Func<int, string> buildRequest)
    {
        var builder = new StringBuilder();

        for (var id = 1; id <= count; id++)
        {
            _ = builder.Append(buildRequest(id)).Append('\n');
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static Task RunSessionAsync(McpServer server, byte[] payload)
        => RunSessionCoreAsync(server, payload);

    private static async Task RunSessionCoreAsync(McpServer server, byte[] payload)
    {
        using var input = new MemoryStream(payload, writable: false);
        var output = new NullWriteStream();
        var exitCode = await server.RunAsync(input, output).ConfigureAwait(false);

        if (exitCode != 0)
        {
            throw new InvalidOperationException($"MCP session returned exit code {exitCode}.");
        }
    }

    private static void ValidateSession(McpServer server, byte[] payload, int expectedResponses, string label)
    {
        using var input = new MemoryStream(payload, writable: false);
        using var output = new MemoryStream();
        var exitCode = server.RunAsync(input, output).AsTask().GetAwaiter().GetResult();

        if (exitCode != 0)
        {
            throw new InvalidOperationException($"{label} validation returned exit code {exitCode}.");
        }

        var raw = Encoding.UTF8.GetString(output.ToArray());
        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        if (lines.Length != expectedResponses)
        {
            throw new InvalidOperationException(
                $"{label} validation produced {lines.Length} responses for {expectedResponses} requests.");
        }

        foreach (var line in lines)
        {
            var response = JsonNode.Parse(line)!.AsObject();

            if (response["error"] is not null || response["result"] is null)
            {
                throw new InvalidOperationException($"{label} validation received: {line}");
            }
        }
    }

    private static void RunProcessBenchmarks(
        List<ProcessResult> results,
        int iterations,
        int warmup)
    {
        var root = FindRepositoryRoot();
        var configuration = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.Ordinal)
            ? "Release"
            : "Debug";

        var respect = new ProcessTarget(
            RespectSubject,
            Executable(root, configuration, ProcessBenchmarksFolder, "Cli.Respect"));
        var systemCommandLine = new ProcessTarget(
            "System.CommandLine",
            Executable(root, configuration, ProcessBenchmarksFolder, "Cli.SystemCommandLine"));
        var mcp = new ProcessTarget(
            McpSubject,
            Executable(root, configuration, McpBenchmarksFolder, "Cli.Mcp"));

        var invoke1 = new[] { "cmd-0", "--kind=fast", "target" };
        var invoke1000 = new[] { $"cmd-{LargeCount - 1}", "--kind=fast", "target" };
        var help = new[] { "--help" };
        var listInput = Request(1, "tools/list") + "\n";
        var callInput = Request(
            1,
            "tools/call",
            $$$"""{"name":"bench.cmd-{{{LargeCount - 1}}}","arguments":{"kind":"fast","verbose":true,"target":"target"}}""") + "\n";

        var scenarios = new[]
        {
            new ProcessScenario(
                "startup + 1 command + invoke",
                1,
                invoke1,
                null,
                [respect, systemCommandLine, mcp]),
            new ProcessScenario(
                "startup + 1000 commands + invoke",
                LargeCount,
                invoke1000,
                null,
                [respect, systemCommandLine, mcp]),
            new ProcessScenario(
                "startup + 1000 commands + --help",
                LargeCount,
                help,
                null,
                [respect, systemCommandLine, mcp]),
            new ProcessScenario(
                "startup + 1000 commands + mcp describe",
                LargeCount,
                ["mcp", "describe"],
                null,
                [mcp]),
            new ProcessScenario(
                "startup + 1000 commands + mcp serve + tools/list",
                LargeCount,
                ["mcp", "serve"],
                listInput,
                [mcp]),
            new ProcessScenario(
                "startup + 1000 commands + mcp serve + tools/call",
                LargeCount,
                ["mcp", "serve"],
                callInput,
                [mcp]),
        };

        foreach (var scenario in scenarios)
        {
            MeasureProcessScenario(scenario, iterations, warmup, results);
        }
    }

    private static void MeasureProcessScenario(
        ProcessScenario scenario,
        int iterations,
        int warmup,
        List<ProcessResult> results)
    {
        foreach (var target in scenario.Targets)
        {
            for (var index = 0; index < warmup; index++)
            {
                _ = RunProcess(target.Path, scenario.Count, scenario.Arguments, scenario.StandardInput);
            }
        }

        var samples = new List<double>[scenario.Targets.Length];

        for (var index = 0; index < samples.Length; index++)
        {
            samples[index] = new List<double>(iterations);
        }

        // Interleave the targets so a transient burst of machine load is spread across them.
        for (var round = 0; round < iterations; round++)
        {
            for (var offset = 0; offset < scenario.Targets.Length; offset++)
            {
                var targetIndex = (round + offset) % scenario.Targets.Length;
                var target = scenario.Targets[targetIndex];
                samples[targetIndex].Add(
                    RunProcess(target.Path, scenario.Count, scenario.Arguments, scenario.StandardInput));
            }
        }

        var medians = new double[scenario.Targets.Length];

        for (var index = 0; index < medians.Length; index++)
        {
            samples[index].Sort();
            medians[index] = Median(samples[index]);
        }

        for (var index = 0; index < scenario.Targets.Length; index++)
        {
            results.Add(new ProcessResult(
                scenario.Name,
                scenario.Targets[index].Name,
                medians[index],
                samples[index][0],
                medians[index] / medians[0]));
        }
    }

    private static double Median(List<double> sorted)
    {
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 0
            ? (sorted[middle - 1] + sorted[middle]) / 2
            : sorted[middle];
    }

    private static double RunProcess(
        string executable,
        int count,
        string[] arguments,
        string? standardInput)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            CreateNoWindow = true,
        };

        if (standardInput is not null)
        {
            startInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }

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

        if (standardInput is not null)
        {
            process.StandardInput.Write(standardInput);
            process.StandardInput.Close();
        }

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

    private static string Executable(string root, string configuration, string folder, string name)
    {
        var directory = Path.Combine(
            root,
            "benchmarks",
            folder,
            name,
            "bin",
            configuration,
            "net10.0");
        var executable = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);

        if (!File.Exists(executable))
        {
            throw new FileNotFoundException(
                $"Missing benchmark CLI '{executable}'. Build the benchmark project first.",
                executable);
        }

        return executable;
    }

    private static void WriteReport(List<InProcessResult> inProcess, List<ProcessResult> process)
    {
        Console.WriteLine("Respect.CommandLine MCP benchmark");
        Console.WriteLine(
            $"Respect {typeof(CommandLineApplication).Assembly.GetName().Version}, " +
            "System.CommandLine 3.0.1");
        Console.WriteLine(
            $"{Environment.MachineName}, {Environment.ProcessorCount} logical cores, " +
            $"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}");
        Console.WriteLine();

        if (inProcess.Count > 0)
        {
            Console.WriteLine("== In-process MCP");
            Console.WriteLine(
                $"{"Scenario",-72} {"n",6} {"ops/run",8} {"ms/op",11} {"B/op",14}");

            foreach (var result in inProcess)
            {
                Console.WriteLine(
                    $"{result.Scenario,-72} {result.Iterations,6} {result.OperationsPerIteration,8} " +
                    $"{result.MillisecondsPerOperation,11:F3} {result.BytesPerOperation,14:N0}");
            }

            Console.WriteLine();
        }

        if (process.Count > 0)
        {
            Console.WriteLine("== Cold process");

            var lastScenario = string.Empty;

            foreach (var result in process)
            {
                if (!string.Equals(lastScenario, result.Scenario, StringComparison.Ordinal))
                {
                    Console.WriteLine($"-- {result.Scenario}");
                    Console.WriteLine(
                        $"{"Framework",-26} {"median ms",12} {"min ms",10} {"relative",10}");
                    lastScenario = result.Scenario;
                }

                Console.WriteLine(
                    $"{result.Framework,-26} {result.MedianMilliseconds,12:F2} " +
                    $"{result.MinimumMilliseconds,10:F2} {result.Relative,10:F2}x");
            }

            Console.WriteLine();
        }
    }

    private static void WriteJson(List<InProcessResult> inProcess, List<ProcessResult> process)
    {
        var inProcessNodes = new JsonArray();

        foreach (var result in inProcess)
        {
            inProcessNodes.Add(new JsonObject
            {
                ["scenario"] = result.Scenario,
                ["iterations"] = result.Iterations,
                ["operationsPerIteration"] = result.OperationsPerIteration,
                ["millisecondsPerOperation"] = result.MillisecondsPerOperation,
                ["bytesPerOperation"] = result.BytesPerOperation,
            });
        }

        var processNodes = new JsonArray();

        foreach (var result in process)
        {
            processNodes.Add(new JsonObject
            {
                ["scenario"] = result.Scenario,
                ["framework"] = result.Framework,
                ["medianMilliseconds"] = result.MedianMilliseconds,
                ["minimumMilliseconds"] = result.MinimumMilliseconds,
                ["relative"] = result.Relative,
            });
        }

        var report = new JsonObject
        {
            ["environment"] = new JsonObject
            {
                ["machineName"] = Environment.MachineName,
                ["processorCount"] = Environment.ProcessorCount,
                ["framework"] = RuntimeInformation.FrameworkDescription,
                ["os"] = RuntimeInformation.OSDescription,
                ["respectVersion"] = typeof(CommandLineApplication).Assembly.GetName().Version?.ToString(),
            },
            ["inProcess"] = inProcessNodes,
            ["process"] = processNodes,
        };

        Console.WriteLine(report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed record InProcessResult(
        string Scenario,
        int Iterations,
        int OperationsPerIteration,
        double MillisecondsPerOperation,
        long BytesPerOperation);

    private sealed record ProcessResult(
        string Scenario,
        string Framework,
        double MedianMilliseconds,
        double MinimumMilliseconds,
        double Relative);

    private sealed record ProcessTarget(string Name, string Path);

    private sealed record ProcessScenario(
        string Name,
        int Count,
        string[] Arguments,
        string? StandardInput,
        ProcessTarget[] Targets);

    private sealed class NullWriteStream : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
        }

        public override Task WriteAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
            => Task.CompletedTask;

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
