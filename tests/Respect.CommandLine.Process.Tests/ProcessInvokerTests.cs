using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Process.Tests;

public sealed class ProcessInvokerTests
{
    [Fact]
    public async Task ProviderDescribesWorkerCommandsWithTheProcessTarget()
    {
        var provider = new ProcessCommandProvider("sample-worker", "sample-worker", WorkerStartInfo());

        var contributions = await provider.GetCommandsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, contributions.Count);
        Assert.All(contributions, contribution =>
        {
            Assert.Equal("sample-worker", contribution.SourceId);
            Assert.Equal("process:sample-worker", contribution.InvocationTarget);
        });
        Assert.Contains(contributions, contribution =>
            contribution.Descriptor.Id.Value == "worker.greet" && contribution.Descriptor.Name == "greet");
        Assert.Contains(contributions, contribution => contribution.Descriptor.Name == "fail");
        Assert.Contains(contributions, contribution => contribution.Descriptor.Name == "wait");
        Assert.Contains(contributions, contribution => contribution.Descriptor.Name == "ask");
    }

    [Fact]
    public async Task HostRendersWorkerCommandsInHelpAndInvokesThem()
    {
        using var host = CreateHost();

        var helpExit = await host.RunAsync(["--help"], Token);

        Assert.Equal(ExitCodes.Success, helpExit);
        Assert.Contains("greet", host.Output, StringComparison.Ordinal);
        Assert.Contains("Greet someone from a worker process.", host.Output, StringComparison.Ordinal);

        host.Reset();

        var exit = await host.RunAsync(["greet", "Ada", "--loud", "--count", "2"], Token);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("HELLO ADA!\nHELLO ADA!\n", host.Output);
        Assert.Equal(string.Empty, host.Error);
    }

    [Fact]
    public async Task MachineReadableEnvelopeCarriesWorkerDataAndProseGoesToStandardError()
    {
        using var host = CreateHost();

        var exit = await host.RunAsync(["greet", "Ada", "--count", "2", "--json"], Token);

        Assert.Equal(ExitCodes.Success, exit);
        using var document = JsonDocument.Parse(host.Output);
        var data = document.RootElement.GetProperty("data");

        Assert.Equal("Hello Ada.", data.GetProperty("message").GetString());
        Assert.Equal(2, data.GetProperty("count").GetInt32());
        var workerPid = data.GetProperty("workerPid").GetInt32();
        Assert.True(workerPid > 0);
        Assert.NotEqual(Environment.ProcessId, workerPid);
        Assert.Equal("Hello Ada.\nHello Ada.\n", host.Error);
    }

    [Fact]
    public async Task HostCallHandlerAnswersWorkerRequests()
    {
        var calls = new List<(string Method, JsonNode? Payload)>();
        using var host = new Host(
            targetName: "sample-worker",
            startInfo: WorkerStartInfo(),
            includeProvider: true,
            hostCallHandler: (method, payload, _) =>
            {
                calls.Add((method, payload));
                return ValueTask.FromResult<JsonNode?>(JsonValue.Create("Ada"));
            });

        var exit = await host.RunAsync(["ask", "Who are you?"], Token);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("Ada\n", host.Output);
        Assert.Equal(string.Empty, host.Error);
        var call = Assert.Single(calls);
        Assert.Equal("sample.answer", call.Method);
        Assert.Equal("Who are you?", call.Payload!["question"]!.GetValue<string>());
    }

    [Fact]
    public async Task WorkerCallWithoutAHandlerBecomesHandlerFailed()
    {
        using var host = CreateHost();

        var exit = await host.RunAsync(["ask", "Who are you?"], Token);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains(DiagnosticCodes.HandlerFailed, host.Error, StringComparison.Ordinal);
        Assert.Contains("no host call handler", host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerExceptionBecomesHandlerFailedDiagnostic()
    {
        using var host = CreateHost();

        var exit = await host.RunAsync(["fail"], Token);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(string.Empty, host.Output);
        Assert.Contains(DiagnosticCodes.HandlerFailed, host.Error, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", host.Error, StringComparison.Ordinal);
        Assert.Contains("The sample worker failed on purpose.", host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationKillsTheWorkerAndReturnsCancelled()
    {
        using var host = CreateHost();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var stopwatch = Stopwatch.StartNew();

        var exit = await host.RunAsync(["wait", "--ms", "30000"], cancellation.Token);

        stopwatch.Stop();
        Assert.Equal(ExitCodes.Cancelled, exit);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Cancellation took {stopwatch.Elapsed}.");
        Assert.Equal(string.Empty, host.Output);
        Assert.Contains(DiagnosticCodes.Cancelled, host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerStartFailureBecomesTransportFailed()
    {
        using var host = new Host(
            targetName: "missing",
            startInfo: MissingStartInfo(),
            includeProvider: false,
            configureRegistry: registry => registry.Register(new CommandContribution
            {
                SourceId = "host",
                Descriptor = CommandBuilder.Create("host.missing", "missing").Summary("Missing worker.").Build(),
                InvocationTarget = ProcessInvocationTargets.For("missing"),
            }));

        var exit = await host.RunAsync(["missing"], Token);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(string.Empty, host.Output);
        Assert.Contains(DiagnosticCodes.TransportFailed, host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerErrorFrameBecomesTransportFailed()
    {
        using var host = new Host(
            targetName: "sample-worker",
            startInfo: WorkerStartInfo(),
            includeProvider: false,
            configureRegistry: registry => registry.Register(new CommandContribution
            {
                SourceId = "host",
                Descriptor = CommandBuilder.Create("host.ghost", "ghost").Summary("Not in the worker.").Build(),
                InvocationTarget = ProcessInvocationTargets.For("sample-worker"),
            }));

        var exit = await host.RunAsync(["ghost"], Token);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(string.Empty, host.Output);
        Assert.Contains(DiagnosticCodes.TransportFailed, host.Error, StringComparison.Ordinal);
        Assert.Contains("does not declare command 'host.ghost'", host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedWorkerFrameBecomesTransportFailed()
    {
        using var host = new Host(
            targetName: "bad",
            startInfo: ShellStartInfo(OperatingSystem.IsWindows()
                ? "set /p _= >nul & echo not-json"
                : "head -n 1 >/dev/null; printf 'not-json\\n'"),
            includeProvider: false,
            configureRegistry: registry => registry.Register(new CommandContribution
            {
                SourceId = "host",
                Descriptor = CommandBuilder.Create("host.bad", "bad").Summary("Bad worker.").Build(),
                InvocationTarget = ProcessInvocationTargets.For("bad"),
            }));

        var exit = await host.RunAsync(["bad"], Token);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(string.Empty, host.Output);
        Assert.Contains(DiagnosticCodes.TransportFailed, host.Error, StringComparison.Ordinal);
        Assert.Contains("Invalid JSON frame", host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkerCrashBeforeAResultBecomesTransportFailed()
    {
        using var host = new Host(
            targetName: "crash",
            startInfo: ShellStartInfo(OperatingSystem.IsWindows()
                ? "set /p _= >nul & exit 7"
                : "head -n 1 >/dev/null; exit 7"),
            includeProvider: false,
            configureRegistry: registry => registry.Register(new CommandContribution
            {
                SourceId = "host",
                Descriptor = CommandBuilder.Create("host.crash", "crash").Summary("Crashing worker.").Build(),
                InvocationTarget = ProcessInvocationTargets.For("crash"),
            }));

        var exit = await host.RunAsync(["crash"], Token);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal(string.Empty, host.Output);
        Assert.Contains(DiagnosticCodes.TransportFailed, host.Error, StringComparison.Ordinal);
        Assert.Contains("closed its output before returning a result", host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderFailureBecomesProviderFailedDiagnostic()
    {
        var registry = new CommandRegistry();
        using var registration = registry.RegisterSource(
            new ProcessCommandProvider("missing-source", "missing", MissingStartInfo()));

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        var diagnostic = Assert.Single(catalog.Diagnostics, item => item.Code == DiagnosticCodes.ProviderFailed);
        Assert.Equal("missing-source", diagnostic.Target);
        Assert.Contains("Could not describe worker 'process:missing'", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InvokerMatchesOnlyItsProcessTarget()
    {
        var invoker = new ProcessInvoker("worker", MissingStartInfo());
        var id = new CommandId("host.command");

        Assert.Equal("process:worker", invoker.Target);
        Assert.True(invoker.CanInvoke(id, "process:worker"));
        Assert.False(invoker.CanInvoke(id, "process:other"));
        Assert.False(invoker.CanInvoke(id, InvocationTargets.InProcess));
    }

    [Fact]
    public async Task UnsupportedBoundValueIsReportedAsTransportFailedBeforeStartingTheWorker()
    {
        var descriptor = CommandBuilder.Create("host.custom", "custom").Build();
        using var standardOutput = new StringWriter();
        using var standardError = new StringWriter();
        var context = new CommandContext
        {
            Descriptor = descriptor,
            CommandPath = ["custom"],
            RawArguments = ["custom"],
            Values = new TestValues().Add("thing", ValueSource.CommandLine, 1, new CustomValue()),
            Output = new ConsoleOutput(standardOutput: standardOutput, standardError: standardError),
        };
        var invoker = new ProcessInvoker("missing", MissingStartInfo());

        var result = await invoker.InvokeAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.TransportFailed, diagnostic.Code);
        Assert.Contains("cannot be sent to worker", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("'thing'", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvocationTimeoutKillsTheWorkerAndReportsTransportFailed()
    {
        using var host = new Host(
            targetName: "sample-worker",
            startInfo: WorkerStartInfo(),
            includeProvider: true,
            invocationTimeout: TimeSpan.FromMilliseconds(250));
        var stopwatch = Stopwatch.StartNew();

        var exit = await host.RunAsync(["wait", "--ms", "30000"], Token);

        stopwatch.Stop();
        Assert.Equal(ExitCodes.Failure, exit);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Timeout took {stopwatch.Elapsed}.");
        Assert.Contains(DiagnosticCodes.TransportFailed, host.Error, StringComparison.Ordinal);
        Assert.Contains("did not finish within", host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostCallHandlerThatIgnoresCancellationCannotHoldTheInvocation()
    {
        using var host = new Host(
            targetName: "sample-worker",
            startInfo: WorkerStartInfo(),
            includeProvider: true,
            hostCallHandler: async (_, _, _) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
                return null;
            },
            invocationTimeout: TimeSpan.FromMilliseconds(250));
        var stopwatch = Stopwatch.StartNew();

        var exit = await host.RunAsync(["ask", "never answered"], Token);

        stopwatch.Stop();
        Assert.Equal(ExitCodes.Failure, exit);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Timeout took {stopwatch.Elapsed}.");
        Assert.Contains("did not finish within", host.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeTimeoutBecomesProviderFailed()
    {
        var registry = new CommandRegistry();
        using var registration = registry.RegisterSource(new ProcessCommandProvider(
            "slow-source",
            "slow-worker",
            ShellStartInfo(OperatingSystem.IsWindows()
                ? "ping -n 30 127.0.0.1 >nul"
                : "sleep 30"))
        {
            Timeout = TimeSpan.FromMilliseconds(250),
        });
        var stopwatch = Stopwatch.StartNew();

        var catalog = await registry.GetCatalogAsync(Token);

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Describe timeout took {stopwatch.Elapsed}.");
        var diagnostic = Assert.Single(catalog.Diagnostics, item => item.Code == DiagnosticCodes.ProviderFailed);
        Assert.Equal("slow-source", diagnostic.Target);
        Assert.Contains("Timed out describing worker", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProcessInvocationTargetsValidateTheirNames()
    {
        Assert.Equal("process:git", ProcessInvocationTargets.For("git"));
        Assert.True(ProcessInvocationTargets.IsProcessTarget("process:git"));
        Assert.False(ProcessInvocationTargets.IsProcessTarget("inproc"));
        Assert.False(ProcessInvocationTargets.IsProcessTarget(null));
        Assert.Throws<ArgumentNullException>(() => ProcessInvocationTargets.For(null!));
        Assert.Throws<ArgumentException>(() => ProcessInvocationTargets.For(string.Empty));
        Assert.Throws<ArgumentException>(() => ProcessInvocationTargets.For("has space"));
        Assert.Throws<ArgumentException>(() => ProcessInvocationTargets.For("line\nbreak"));
    }

    private static readonly string? WorkerExecutable = FindWorkerExecutable();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ProcessStartInfo WorkerStartInfo()
    {
        Assert.SkipUnless(WorkerExecutable is not null, "The sample worker executable was not built.");
        return new ProcessStartInfo { FileName = WorkerExecutable };
    }

    private static ProcessStartInfo MissingStartInfo()
        => new()
        {
            FileName = Path.Combine(Path.GetTempPath(), "respect-no-such-worker-" + Guid.NewGuid().ToString("N")),
        };

    private static ProcessStartInfo ShellStartInfo(string command)
        => OperatingSystem.IsWindows()
            ? new ProcessStartInfo { FileName = "cmd.exe", ArgumentList = { "/c", command } }
            : new ProcessStartInfo { FileName = "/bin/sh", ArgumentList = { "-c", command } };

    private static Host CreateHost()
        => new(targetName: "sample-worker", startInfo: WorkerStartInfo(), includeProvider: true);

    private static string? FindWorkerExecutable()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string? root = null;

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Respect.CommandLine.slnx")))
            {
                root = directory.FullName;
                break;
            }

            directory = directory.Parent;
        }

        if (root is null)
        {
            return null;
        }

        var configuration = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.Ordinal)
            ? "Release"
            : "Debug";
        var framework = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var executable = Path.Combine(
            root,
            "samples",
            "Sample.Worker",
            "bin",
            configuration,
            framework,
            OperatingSystem.IsWindows() ? "Sample.Worker.exe" : "Sample.Worker");

        return File.Exists(executable) ? executable : null;
    }

    private sealed record CustomValue;

    private sealed class Host : IDisposable
    {
        private readonly List<IDisposable> _registrations = [];
        private readonly StringWriter _output = new();
        private readonly StringWriter _error = new();

        public Host(
            string targetName,
            ProcessStartInfo startInfo,
            bool includeProvider,
            Action<CommandRegistry>? configureRegistry = null,
            ProcessHostCallHandler? hostCallHandler = null,
            TimeSpan? invocationTimeout = null,
            TimeSpan? providerTimeout = null)
        {
            var registry = new CommandRegistry();

            if (includeProvider)
            {
                _registrations.Add(registry.RegisterSource(
                    new ProcessCommandProvider(targetName, targetName, startInfo)
                    {
                        Timeout = providerTimeout,
                    }));
            }

            configureRegistry?.Invoke(registry);

            Application = new CommandLineApplication(registry, new ApplicationOptions
            {
                Name = "host",
                Version = "1.0.0",
                Terminal = new TerminalCapabilities { Width = 80 },
                StandardOutput = _output,
                StandardError = _error,
                HandleConsoleCancellation = false,
            });
            _registrations.Add(Application.AddInvoker(new ProcessInvoker(targetName, startInfo)
            {
                HostCallHandler = hostCallHandler,
                Timeout = invocationTimeout,
            }));
        }

        public CommandLineApplication Application { get; }

        public string Output => _output.ToString();

        public string Error => _error.ToString();

        public ValueTask<int> RunAsync(string[] arguments, CancellationToken cancellationToken = default)
            => Application.RunAsync(arguments, cancellationToken);

        public void Reset()
        {
            _ = _output.GetStringBuilder().Clear();
            _ = _error.GetStringBuilder().Clear();
        }

        public void Dispose()
        {
            foreach (var registration in _registrations)
            {
                registration.Dispose();
            }

            _output.Dispose();
            _error.Dispose();
        }
    }
}
