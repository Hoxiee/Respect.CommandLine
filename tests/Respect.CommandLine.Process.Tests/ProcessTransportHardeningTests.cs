using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Process.Tests;

public sealed class ProcessTransportHardeningTests
{
    [Fact]
    public async Task CancellationDuringFrameWriteNeverSplitsTheFrameOrItsNewline()
    {
        using var cts = new CancellationTokenSource();
        using var stream = new CancelAfterWriteStream(cts);
        using var writer = new ProcessFrameWriter(stream);
        var frame = ProcessProtocol.Encode(new ProcessMessage
        {
            Protocol = ProcessProtocol.Version,
            Type = "write",
            Text = "hello",
        });

        await writer.WriteFrameAsync(frame, cts.Token);

        Assert.True(cts.IsCancellationRequested);
        var written = stream.ToArray();
        Assert.NotEmpty(written);
        Assert.Equal((byte)'\n', written[^1]);
        Assert.Equal(frame, written[..^1]);
    }

    [Fact]
    public async Task ACancelledHostCallDrainsItsReplyBeforeReturning()
    {
        var lines = new DelayedLineStream(
        [
            ProcessProtocol.Serialize(new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "hostCallResult",
                Id = "host-1",
                Payload = JsonValue.Create("first"),
            }),
            ProcessProtocol.Serialize(new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "hostCallResult",
                Id = "host-2",
                Payload = JsonValue.Create("second"),
            }),
        ]);
        using var cts = new CancellationTokenSource();
        using var output = new MemoryStream();
        using var writer = new ProcessFrameWriter(output);
        using var scope = ProcessHost.Enter(new ProcessLineReader(lines), writer, CancellationToken.None);

        var first = ProcessHost.CallAsync("first", cancellationToken: cts.Token).AsTask();
        await lines.FirstReadStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cts.Cancel();
        lines.Release();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var second = await ProcessHost.CallAsync(
            "second", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("second", second!.GetValue<string>());
    }

    [Fact]
    public void ErrorMessageTruncationDoesNotSplitASurrogatePair()
    {
        var text = "ab🚀cd";

        var limited = ProcessProtocol.Limit(text, 3);

        Assert.Equal("ab...", limited);
        Assert.DoesNotContain('\uFFFD', limited);
    }

    [Fact]
    public void WorkerDescriptorValidationRejectsNullNestedDeclarations()
    {
        var descriptor = CommandBuilder.Create("worker.broken", "broken")
            .Option("ok", option => option.Takes(ValueTypeRef.String))
            .Build() with
        {
            Options = [null!, new OptionDescriptor { Name = "ok", Arity = Arity.ExactlyOne, ValueType = ValueTypeRef.String }],
        };

        var exception = Assert.Throws<ProcessProtocolException>(
            () => ProcessInvoker.ValidateDescriptorTree(descriptor, "worker"));

        Assert.Contains("null option", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkerDiagnosticValidationRejectsUnknownSeverityAndNestedNulls()
    {
        Assert.Throws<ProcessProtocolException>(() => ProcessInvoker.ValidateDiagnostic(
            new Diagnostic
            {
                Code = DiagnosticCodes.HandlerFailed,
                Severity = (DiagnosticSeverity)99,
                Message = "bad severity",
            },
            "worker"));
        Assert.Throws<ProcessProtocolException>(() => ProcessInvoker.ValidateDiagnostic(
            new Diagnostic
            {
                Code = DiagnosticCodes.HandlerFailed,
                Severity = DiagnosticSeverity.Error,
                Message = "bad next command",
                NextCommand = new NextCommand { Command = "x", Arguments = [null!] },
            },
            "worker"));
        Assert.Throws<ProcessProtocolException>(() => ProcessInvoker.ValidateDiagnostic(
            new Diagnostic
            {
                Code = DiagnosticCodes.HandlerFailed,
                Severity = DiagnosticSeverity.Warning,
                Message = "bad suggestion",
                Suggestions = [null!],
            },
            "worker"));

        var valid = ProcessInvoker.ValidateDiagnostic(
            Diagnostic.Error(DiagnosticCodes.HandlerFailed, "fine"),
            "worker");
        Assert.Equal("fine", valid.Message);
    }

    [Fact]
    public void OversizedTimeoutIsClampedInsteadOfThrowing()
    {
        using var source = ProcessInvoker.CreateTimeoutSource(TimeSpan.MaxValue);

        Assert.NotNull(source);
        Assert.Null(ProcessInvoker.CreateTimeoutSource(TimeSpan.Zero));
        Assert.Null(ProcessInvoker.CreateTimeoutSource(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void CloningAWorkerTemplatePreservesCredentialsAndEnvironment()
    {
        var template = new ProcessStartInfo
        {
            FileName = "worker",
            WorkingDirectory = "/tmp/worker",
            UserName = "service",
        };

        if (OperatingSystem.IsWindows())
        {
            template.Domain = "EXAMPLE";
            template.PasswordInClearText = "secret";
            template.LoadUserProfile = true;
            template.UseCredentialsForNetworkingOnly = true;
        }

        template.ArgumentList.Add("serve");
        template.Environment["RCL_TEST"] = "1";

        var clone = WorkerProcess.Clone(template);

        Assert.Equal("worker", clone.FileName);
        Assert.Equal("/tmp/worker", clone.WorkingDirectory);
        Assert.Equal("service", clone.UserName);
        Assert.Equal(["serve"], clone.ArgumentList);
        Assert.Equal("1", clone.Environment["RCL_TEST"]);

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("EXAMPLE", clone.Domain);
            Assert.Equal("secret", clone.PasswordInClearText);
            Assert.True(clone.LoadUserProfile);
            Assert.True(clone.UseCredentialsForNetworkingOnly);
        }
    }

    private sealed class CancelAfterWriteStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            cancellation.Cancel();
        }
    }

    private sealed class DelayedLineStream : Stream
    {
        private readonly Queue<byte[]> _lines = new();
        private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[]? _pending;
        private int _pendingOffset;

        internal DelayedLineStream(IEnumerable<string> lines)
        {
            foreach (var line in lines)
            {
                _lines.Enqueue(Encoding.UTF8.GetBytes(line + "\n"));
            }
        }

        internal Task FirstReadStarted => _started.Task;

        internal void Release() => _released.TrySetResult(true);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult(true);
            await _released.Task.WaitAsync(cancellationToken);
            _pending ??= _lines.Count > 0 ? _lines.Dequeue() : [];

            if (_pending.Length == 0)
            {
                return 0;
            }

            var take = Math.Min(buffer.Length, _pending.Length - _pendingOffset);
            _pending.AsMemory(_pendingOffset, take).CopyTo(buffer);
            _pendingOffset += take;

            if (_pendingOffset == _pending.Length)
            {
                _pending = null;
                _pendingOffset = 0;
            }

            return take;
        }

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();
    }
}
