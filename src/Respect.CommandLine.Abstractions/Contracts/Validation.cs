using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Validates bound values before a command handler runs.
/// </summary>
/// <remarks>
/// Validators are executable host code, so they live beside handlers rather than inside a
/// descriptor. A validator inspects <see cref="CommandValidationContext.Values"/> — all sources
/// have already been bound — and reports problems through
/// <see cref="CommandValidationContext.AddError"/> or
/// <see cref="CommandValidationContext.AddWarning"/>. A reported error prevents the handler from
/// running and turns the run into a usage error.
/// </remarks>
public interface ICommandValidator
{
    /// <summary>
    /// Validates one invocation.
    /// </summary>
    /// <param name="context">The resolved command and bound values.</param>
    /// <param name="cancellationToken">Cancels validation.</param>
    /// <returns>A task that completes when validation is done.</returns>
    ValueTask ValidateAsync(CommandValidationContext context, CancellationToken cancellationToken);
}

/// <summary>
/// The inputs and diagnostic sink one validator receives for a single invocation.
/// </summary>
public sealed class CommandValidationContext
{
    private readonly ImmutableArray<string> _commandPath = [];
    private readonly ImmutableArray<string> _rawArguments = [];
    private ImmutableArray<Diagnostic>.Builder? _diagnostics;

    /// <summary>Gets the descriptor of the command being validated.</summary>
    public required CommandDescriptor Descriptor { get; init; }

    /// <summary>Gets every bound option and argument value, including defaults and fallbacks.</summary>
    public required IParsedValues Values { get; init; }

    /// <summary>Gets the resolved route, as the user typed it.</summary>
    public ImmutableArray<string> CommandPath
    {
        get => _commandPath;
        init => _commandPath = value.OrEmpty();
    }

    /// <summary>Gets the original arguments before input expansion and parsing.</summary>
    public ImmutableArray<string> RawArguments
    {
        get => _rawArguments;
        init => _rawArguments = value.OrEmpty();
    }

    /// <summary>Gets the service provider the host supplied for this run.</summary>
    public IServiceProvider? Services { get; init; }

    /// <summary>Gets the redactor for this invocation, so validators can register discovered secrets.</summary>
    public SecretRedactor Redaction { get; init; } = new();

    /// <summary>Gets the diagnostics reported by validators so far, in order.</summary>
    public ImmutableArray<Diagnostic> Diagnostics
        => _diagnostics is null ? [] : _diagnostics.ToImmutable();

    /// <summary>Gets a value indicating whether a validator has reported an error.</summary>
    public bool HasErrors
    {
        get
        {
            if (_diagnostics is null)
            {
                return false;
            }

            foreach (var diagnostic in _diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Adds a diagnostic produced by a validator.</summary>
    /// <param name="diagnostic">The diagnostic.</param>
    /// <exception cref="ArgumentNullException"><paramref name="diagnostic"/> is <see langword="null"/>.</exception>
    public void AddDiagnostic(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        (_diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(diagnostic);
    }

    /// <summary>Reports a validation error and prevents the handler from running.</summary>
    /// <param name="message">The human-readable explanation.</param>
    /// <param name="target">
    /// The option or argument name the problem concerns, or <see langword="null"/> for the
    /// command as a whole.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="message"/> is blank.</exception>
    public void AddError(string message, string? target = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("A validation message cannot be blank.", nameof(message));
        }

        AddDiagnostic(Diagnostic.Error(DiagnosticCodes.ValidationFailed, message, target));
    }

    /// <summary>Reports a validation warning without preventing the handler from running.</summary>
    /// <param name="message">The human-readable explanation.</param>
    /// <param name="target">
    /// The option or argument name the warning concerns, or <see langword="null"/> for the
    /// command as a whole.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="message"/> is blank.</exception>
    public void AddWarning(string message, string? target = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("A validation message cannot be blank.", nameof(message));
        }

        AddDiagnostic(Diagnostic.Warning(DiagnosticCodes.ValidationFailed, message, target));
    }
}
