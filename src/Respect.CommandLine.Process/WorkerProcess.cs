using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Respect.CommandLine;

/// <summary>
/// One spawned worker process and the protocol streams attached to it.
/// </summary>
/// <remarks>
/// The template <see cref="ProcessStartInfo"/> is cloned per spawn rather than mutated. A host may
/// invoke the same worker concurrently, and <see cref="ProcessStartInfo"/> is not a per-run object.
/// Stdout is read through the bounded frame reader; stderr is drained concurrently and capped so a
/// noisy or crashing worker cannot deadlock on a full pipe or balloon the host's memory.
/// </remarks>
internal sealed class WorkerProcess : IDisposable
{
    private const int MaxErrorCharacters = 4096;

    private readonly Process _process;
    private readonly ProcessFrameWriter _input;
    private readonly ProcessLineReader _output;
    private readonly Task<string> _errorTask;
    private Task<string>? _stopTask;

    private WorkerProcess(Process process)
    {
        _process = process;
        _input = new ProcessFrameWriter(process.StandardInput.BaseStream);
        _output = new ProcessLineReader(process.StandardOutput.BaseStream);
        _errorTask = CaptureErrorAsync(process.StandardError.BaseStream);
    }

    internal static WorkerProcess Start(ProcessStartInfo template)
    {
        ArgumentNullException.ThrowIfNull(template);

        var process = new Process { StartInfo = Clone(template) };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The worker process did not start.");
            }

            return new WorkerProcess(process);
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    internal bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    internal void Write(ProcessMessage message) => _input.Write(message);

    internal void CloseInput()
    {
        try
        {
            _process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The worker may already have exited; the missing result is reported by the caller.
        }
    }

    internal async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        => await _output.ReadLineAsync(cancellationToken).ConfigureAwait(false);

    internal void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The process exited or cannot be signalled; StopAsync still waits for what is left.
        }
    }

    /// <summary>
    /// Waits briefly for a clean exit, kills the process if it does not leave, and returns the
    /// captured stderr text.
    /// </summary>
    internal Task<string> StopAsync() => _stopTask ??= StopCoreAsync();

    public void Dispose() => _process.Dispose();

    private async Task<string> StopCoreAsync()
    {
        if (!HasExited)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));

            try
            {
                await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill();

                try
                {
                    await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // Already gone.
                }
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }
        }

        try
        {
            return await _errorTask.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    private static async Task<string> CaptureErrorAsync(Stream stream)
    {
        var buffer = new byte[1024];
        var builder = new StringBuilder();
        var truncated = false;

        while (true)
        {
            int read;

            try
            {
                read = await stream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                break;
            }

            if (read == 0)
            {
                break;
            }

            if (builder.Length >= MaxErrorCharacters)
            {
                truncated = true;
                continue;
            }

            var keep = Math.Min(read, MaxErrorCharacters - builder.Length);
            builder.Append(Encoding.UTF8.GetString(buffer, 0, keep));

            if (keep < read)
            {
                truncated = true;
            }
        }

        var text = builder.ToString().Trim();
        return truncated ? text + "..." : text;
    }

    private static ProcessStartInfo Clone(ProcessStartInfo template)
    {
        var clone = new ProcessStartInfo
        {
            FileName = template.FileName,
            WorkingDirectory = template.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        // A template cannot legitimately set both; preserving the list when present leaves
        // Arguments empty, which is what Process.Start expects.
        if (template.ArgumentList.Count > 0)
        {
            foreach (var argument in template.ArgumentList)
            {
                clone.ArgumentList.Add(argument);
            }
        }
        else
        {
            clone.Arguments = template.Arguments;
        }

        // Environment on a new ProcessStartInfo starts from the current process. Copy the
        // template's view wholesale, including removals the caller made, so a worker sees exactly
        // the environment the caller configured.
        clone.Environment.Clear();

        foreach (var pair in template.Environment)
        {
            clone.Environment[pair.Key] = pair.Value;
        }

        return clone;
    }
}
