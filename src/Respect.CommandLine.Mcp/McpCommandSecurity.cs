using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal readonly record struct McpSecurityResolution(McpOptions Options, IDisposable? OwnedResource);

/// <summary>
/// Applies the <c>mcp serve</c> security command-line flags over the configured options.
/// </summary>
internal static class McpCommandSecurity
{
    internal static ImmutableArray<OptionDescriptor> CreateOptions() =>
    [
        new OptionDescriptor
        {
            Name = "read-only",
            Summary = "Expose and allow only read-only tools.",
            Description = "Equivalent to enabling McpSecurityOptions.ReadOnlyMode at runtime.",
        },
        new OptionDescriptor
        {
            Name = "allow",
            ValueType = ValueTypeRef.String,
            Arity = Arity.ExactlyOne,
            Repeatable = true,
            ValueName = "PATTERN",
            Summary = "Allow tools matching PATTERN; may be repeated.",
            Description = "An explicit --allow overrides the configured AllowedTools list. Patterns support * and ?.",
        },
        new OptionDescriptor
        {
            Name = "deny",
            ValueType = ValueTypeRef.String,
            Arity = Arity.ExactlyOne,
            Repeatable = true,
            ValueName = "PATTERN",
            Summary = "Deny tools matching PATTERN; may be repeated.",
            Description = "Deny patterns are added to the configured DeniedTools list and win over any allow pattern.",
        },
        new OptionDescriptor
        {
            Name = "confirm",
            ValueType = ValueTypeRef.String,
            Arity = Arity.ExactlyOne,
            AllowedValues = ["none", "destructive", "all"],
            ValueName = "MODE",
            Summary = "Confirmation policy: none, destructive, or all.",
            Description = "Overrides McpSecurityOptions.Confirmation for this server process.",
        },
        new OptionDescriptor
        {
            Name = "audit",
            ValueType = ValueTypeRef.Path,
            Arity = Arity.ExactlyOne,
            ValueName = "FILE",
            Summary = "Append JSON Lines audit records to FILE.",
            Description = "Adds a McpJsonLinesAuditSink on top of any configured AuditSink.",
        },
    ];

    internal static McpSecurityResolution Apply(McpOptions options, IParsedValues values)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(values);

        var security = options.Security ?? new McpSecurityOptions();
        var allowed = security.AllowedTools;

        if (values.WasSpecified("allow"))
        {
            allowed = values.GetValues<string>("allow");
        }

        var denied = security.DeniedTools;
        var deniedOnCommandLine = values.GetValues<string>("deny");

        if (deniedOnCommandLine.Count > 0)
        {
            var combined = new List<string>((denied?.Count ?? 0) + deniedOnCommandLine.Count);

            if (denied is not null)
            {
                combined.AddRange(denied);
            }

            combined.AddRange(deniedOnCommandLine);
            denied = combined;
        }

        var confirmation = security.Confirmation;

        if (values.WasSpecified("confirm"))
        {
            confirmation = values.GetValueOrDefault<string>("confirm") switch
            {
                "none" => McpConfirmationPolicy.None,
                "destructive" => McpConfirmationPolicy.Destructive,
                "all" => McpConfirmationPolicy.AllNonReadOnly,
                _ => confirmation,
            };
        }

        IMcpAuditSink? auditSink = security.AuditSink;
        IDisposable? owned = null;

        if (values.WasSpecified("audit"))
        {
            var path = values.GetValueOrDefault<string>("audit");

            if (!string.IsNullOrWhiteSpace(path))
            {
                var opened = McpJsonLinesAuditSink.OpenFile(path);
                owned = opened;
                auditSink = auditSink is null
                    ? opened
                    : new McpCompositeAuditSink(auditSink, opened);
            }
        }

        var resolved = options with
        {
            Security = security with
            {
                AllowedTools = allowed,
                DeniedTools = denied,
                ReadOnlyMode = security.ReadOnlyMode || values.HasFlag("read-only"),
                Confirmation = confirmation,
                AuditSink = auditSink,
            },
        };

        return new McpSecurityResolution(resolved, owned);
    }

    private sealed class McpCompositeAuditSink(IMcpAuditSink first, IMcpAuditSink second) : IMcpAuditSink
    {
        public async ValueTask WriteAsync(McpAuditEvent entry, CancellationToken cancellationToken = default)
        {
            Exception? failure = null;

            try
            {
                await first.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failure = exception;
            }

            try
            {
                await second.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failure ??= exception;
            }

            if (failure is not null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }
}
