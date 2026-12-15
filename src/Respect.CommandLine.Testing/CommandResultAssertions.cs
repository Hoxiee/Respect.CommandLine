using System.Text;

namespace Respect.CommandLine.Testing;

/// <summary>Thrown when a captured command result does not satisfy a test assertion.</summary>
public sealed class CommandAssertionException : Exception
{
    /// <summary>Creates the assertion failure with the captured result.</summary>
    /// <param name="message">The failure description.</param>
    /// <param name="result">The captured result.</param>
    public CommandAssertionException(string message, CommandExecutionResult result)
        : base(message)
    {
        Result = result;
    }

    /// <summary>Gets the captured result that failed the assertion.</summary>
    public CommandExecutionResult Result { get; }
}

/// <summary>
/// Framework-agnostic assertions for <see cref="CommandExecutionResult"/>.
/// </summary>
public static class CommandResultAssertions
{
    /// <summary>Asserts that the command exited successfully.</summary>
    /// <param name="result">The captured result.</param>
    /// <returns>The same result, for chaining.</returns>
    /// <exception cref="CommandAssertionException">The command failed.</exception>
    public static CommandExecutionResult AssertSuccess(this CommandExecutionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsSuccess)
        {
            return result;
        }

        throw Failure(result, $"Expected the command to succeed, but it exited with {result.ExitCode} ({result.Envelope.Status}).");
    }

    /// <summary>Asserts that the command did not exit successfully.</summary>
    /// <param name="result">The captured result.</param>
    /// <returns>The same result, for chaining.</returns>
    /// <exception cref="CommandAssertionException">The command succeeded.</exception>
    public static CommandExecutionResult AssertFailure(this CommandExecutionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (!result.IsSuccess)
        {
            return result;
        }

        throw Failure(result, "Expected the command to fail, but it exited successfully.");
    }

    /// <summary>Asserts the exact exit code.</summary>
    /// <param name="result">The captured result.</param>
    /// <param name="exitCode">The expected exit code.</param>
    /// <returns>The same result, for chaining.</returns>
    /// <exception cref="CommandAssertionException">The exit code differs.</exception>
    public static CommandExecutionResult AssertExitCode(this CommandExecutionResult result, int exitCode)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.ExitCode == exitCode)
        {
            return result;
        }

        throw Failure(result, $"Expected exit code {exitCode}, but got {result.ExitCode} ({result.Envelope.Status}).");
    }

    /// <summary>Asserts that the envelope contains a diagnostic with the given stable code.</summary>
    /// <param name="result">The captured result.</param>
    /// <param name="code">The expected diagnostic code, such as <c>RCL1004</c>.</param>
    /// <returns>The same result, for chaining.</returns>
    /// <exception cref="CommandAssertionException">The diagnostic is absent.</exception>
    public static CommandExecutionResult AssertDiagnostic(this CommandExecutionResult result, string code)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        foreach (var diagnostic in result.Envelope.Diagnostics)
        {
            if (diagnostic is not null && string.Equals(diagnostic.Code, code, StringComparison.Ordinal))
            {
                return result;
            }
        }

        throw Failure(result, $"Expected a diagnostic with code '{code}', but none was reported.");
    }

    /// <summary>Asserts that the envelope contains no error-severity diagnostics.</summary>
    /// <param name="result">The captured result.</param>
    /// <returns>The same result, for chaining.</returns>
    /// <exception cref="CommandAssertionException">An error diagnostic is present.</exception>
    public static CommandExecutionResult AssertNoErrors(this CommandExecutionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        foreach (var diagnostic in result.Envelope.Diagnostics)
        {
            if (diagnostic is not null && diagnostic.Severity == DiagnosticSeverity.Error)
            {
                throw Failure(result, $"Expected no error diagnostics, but '{diagnostic.Code}' was reported.");
            }
        }

        return result;
    }

    private static CommandAssertionException Failure(CommandExecutionResult result, string message)
    {
        var builder = new StringBuilder(message);

        if (!string.IsNullOrWhiteSpace(result.Text))
        {
            builder.AppendLine().AppendLine("Human output:").Append(result.Text.TrimEnd());
        }

        if (!result.Envelope.Diagnostics.IsDefaultOrEmpty)
        {
            builder.AppendLine().AppendLine("Diagnostics:");

            foreach (var diagnostic in result.Envelope.Diagnostics)
            {
                if (diagnostic is not null)
                {
                    builder.Append("  ").Append(diagnostic.Code).Append(": ").AppendLine(diagnostic.Message);
                }
            }
        }

        return new CommandAssertionException(builder.ToString(), result);
    }
}
