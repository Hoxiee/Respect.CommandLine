using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// The <c>completion</c> command: one subcommand per shell to print a script, and one the
/// scripts call back into.
/// </summary>
/// <remarks>
/// <para>
/// The commands are declared here exactly the way a plugin would declare them — descriptors as
/// data, handlers in a separate registry — and registered through the same public
/// <see cref="CommandRegistry"/> that everybody else uses. That is deliberate: if the framework's
/// own extension points were not enough to add a feature of this size, that would be worth knowing
/// before a plugin author found out instead.
/// </para>
/// </remarks>
public static class CompletionCommands
{
    /// <summary>The source these commands are registered under.</summary>
    public const string SourceId = "respect.completion";

    private const string InstallOption = "install";
    private const string FrontendOption = "frontend";
    private const string CacheOption = "cache";

    private const string PositionOption = "position";

    private const string LineArgument = "line";

    /// <summary>Gets the identifier of the <c>completion</c> group.</summary>
    public static CommandId GroupId { get; } = new("respect.completion");

    /// <summary>Gets the identifier of the <c>completion complete</c> command.</summary>
    public static CommandId CompleteId { get; } = new("respect.completion.complete");

    /// <summary>Gets the identifier of the command that prints a shell's script.</summary>
    /// <param name="shell">One of <see cref="CompletionScripts.ShellNames"/>.</param>
    /// <returns>The identifier.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="shell"/> is <see langword="null"/>.</exception>
    public static CommandId ScriptId(string shell)
    {
        ArgumentNullException.ThrowIfNull(shell);

        return new CommandId("respect.completion." + shell);
    }

    /// <summary>
    /// Builds the descriptor tree.
    /// </summary>
    /// <param name="program">The name the program is invoked by, used in the examples.</param>
    /// <returns>The <c>completion</c> descriptor, subcommands included.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="program"/> is <see langword="null"/>.</exception>
    public static CommandDescriptor Describe(string program)
    {
        ArgumentNullException.ThrowIfNull(program);

        var shells = ImmutableArray.CreateBuilder<CommandDescriptor>(CompletionScripts.ShellNames.Length + 1);

        foreach (var shell in CompletionScripts.ShellNames)
        {
            shells.Add(Script(program, shell));
        }

        shells.Add(Complete(program));

        return new CommandDescriptor
        {
            Id = GroupId,
            Name = "completion",
            Summary = "Set up tab completion for a shell.",
            Description =
                "Prints the script a shell needs to complete this program's commands, options, " +
                "and values. The script holds no command names of its own, so commands added " +
                "by a plugin at run time complete without regenerating it. By default every " +
                "request goes to this program; a shell can try a frontend first.",
            Subcommands = shells.ToImmutable(),
        };
    }

    private static CommandDescriptor Script(string program, string shell)
    {
        var preview = CompletionScripts.IsPreview(shell);
        var options = ImmutableArray.Create(new OptionDescriptor
        {
            Name = InstallOption,
            Summary = $"Write the script where {Display(shell)} will find it.",
        });
        if (CompletionScripts.SupportsFrontend(shell))
        {
            options = options.Add(new OptionDescriptor
            {
                Name = FrontendOption,
                Summary = "Try this completion executable before starting the application.",
                ValueType = new ValueTypeRef(ValueTypeNames.String),
                Arity = Arity.ExactlyOne,
                ValueName = "NAME",
            });

            options = options.Add(new OptionDescriptor
            {
                Name = CacheOption,
                Summary = "Pass this snapshot path to the frontend.",
                ValueType = new ValueTypeRef(ValueTypeNames.String),
                Arity = Arity.ExactlyOne,
                ValueName = "PATH",
            });
        }

        return new CommandDescriptor
        {
            Id = ScriptId(shell),
            Name = shell,
            Summary = preview
                ? $"Print the {Display(shell)} completion script (preview)."
                : $"Print the {Display(shell)} completion script.",
            Description =
                $"Writes the script to standard output. With --install it is written to the file " +
                $"{Display(shell)} loads completions from instead, and the path is reported." +
                (preview
                    ? $" This script is a preview: it is generated by the same engine as the others, " +
                      $"but it has not yet been exercised against {Display(shell)} itself."
                    : string.Empty),

            // The stability of a command is a fact about it, so it travels in the descriptor
            // rather than only in a sentence: `--help --json' carries it, and a GUI palette can
            // badge the entry without parsing prose.
            Metadata = preview
                ? ImmutableDictionary<string, string>.Empty.Add("stability", "preview")
                : ImmutableDictionary<string, string>.Empty,
            Options = options,
            Examples =
            [
                new ExampleDescriptor
                {
                    CommandLine = $"{program} completion {shell} --install",
                    Description = "Install for the current user.",
                },
            ],
        };
    }

    private static CommandDescriptor Complete(string program)
        => new()
        {
            Id = CompleteId,
            Name = "complete",
            Summary = "Complete a partially typed command line.",
            Description =
                "Reads a command line and writes what could come next, one candidate per line as " +
                "a value, a tab, and a description, followed by a line of directives beginning " +
                "with a colon. Called by the generated scripts; useful by hand when one of them " +
                "misbehaves.",

            // Hidden, not because it is secret but because it is addressed to a shell. A user
            // reading `completion --help' is deciding which shell to install for, and a command
            // they will never type is noise in that list. It still answers to --help itself.
            Visibility = CommandVisibility.Hidden,
            Options =
            [
                new OptionDescriptor
                {
                    Name = PositionOption,
                    Summary = "Complete as though the cursor were at this offset, in characters.",
                    ValueType = new ValueTypeRef(ValueTypeNames.Int32),
                    Arity = Arity.ExactlyOne,
                    ValueName = "N",
                },
            ],
            Arguments =
            [
                new ArgumentDescriptor
                {
                    Name = LineArgument,
                    Summary = "The line as typed so far, starting with the program name.",
                    Arity = Arity.ExactlyOne,
                    ValueName = "LINE",
                },
            ],
            Examples =
            [
                new ExampleDescriptor
                {
                    CommandLine = $"{program} completion complete --position 12 \"{program} acc\"",
                    Description = "What could follow a half-typed subcommand.",
                },
            ],
        };

    private static string Display(string shell) => shell == "powershell" ? "PowerShell" : shell;

    /// <summary>Prints or installs one shell's script.</summary>
    internal sealed class ScriptHandler(string shell, string program) : ICommandHandler
    {
        public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            cancellationToken.ThrowIfCancellationRequested();

            var frontend = context.Values.GetValueOrDefault<string>(FrontendOption);
            var cache = context.Values.GetValueOrDefault<string>(CacheOption);

            if (frontend is not null && !CompletionScripts.IsValidFrontend(program, frontend))
            {
                context.Output.WriteDiagnostic(Diagnostic.Error(
                    DiagnosticCodes.InvalidValue,
                    "--frontend needs a distinct executable name on PATH that is not a shell builtin, " +
                    "made of letters, digits, dots, dashes, or underscores, starting with a letter or digit.",
                    "--frontend"));
                return ValueTask.FromResult(CommandResult.FromExitCode(ExitCodes.UsageError));
            }

            if (cache is not null && frontend is null)
            {
                context.Output.WriteDiagnostic(Diagnostic.Error(
                    DiagnosticCodes.InvalidValue,
                    "--cache needs --frontend: the path is passed to the completion executable.",
                    "--cache"));
                return ValueTask.FromResult(CommandResult.FromExitCode(ExitCodes.UsageError));
            }

            if (cache is not null && !CompletionScripts.IsValidCachePath(cache))
            {
                context.Output.WriteDiagnostic(Diagnostic.Error(
                    DiagnosticCodes.InvalidValue,
                    "--cache needs an absolute path without control characters; the installed script runs " +
                    "from any directory.",
                    "--cache"));
                return ValueTask.FromResult(CommandResult.FromExitCode(ExitCodes.UsageError));
            }

            var install = context.Values.HasFlag(InstallOption);

            if (install && frontend is not null && !CompletionScripts.IsExecutableOnPath(frontend))
            {
                context.Output.WriteDiagnostic(Diagnostic.Warning(
                    DiagnosticCodes.InvalidValue,
                    $"'{frontend}' is not an executable on PATH; every completion will start the application " +
                    "until it is installed.",
                    "--frontend"));
            }

            var script = CompletionScripts.Render(shell, program, frontend, cache);

            if (CompletionScripts.IsPreview(shell))
            {
                // A warning, not an error, and on stderr: piping the script into a file still
                // produces exactly the script, so nothing downstream breaks, and whoever is
                // setting completion up hears it once, at the moment they can act on it.
                context.Output.WriteDiagnostic(Diagnostic.Warning(
                    DiagnosticCodes.Preview,
                    $"The {shell} script is a preview and has not been exercised against {shell} itself. " +
                    "Please report anything it gets wrong.",
                    shell));
            }

            if (!install)
            {
                context.Output.Write(script);
                context.Output.AddData("shell", shell);
                context.Output.AddData("script", script);
                context.Output.AddData("preview", CompletionScripts.IsPreview(shell));

                if (frontend is not null)
                {
                    context.Output.AddData("frontend", frontend);
                }

                if (cache is not null)
                {
                    context.Output.AddData("cache", cache);
                }

                return ValueTask.FromResult(CommandResult.Success);
            }

            var path = CompletionScripts.InstallPath(shell, program);
            string? temporary = null;

            try
            {
                var directory = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(directory);

                // Write a sibling temporary file with the final mode, then rename it into place.
                // A crash or a full disk leaves either the old script or the new one, never a
                // truncated script that the shell would load and then fail in.
                temporary = Path.Combine(
                    directory,
                    "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");

                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                };

                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode =
                        UnixFileMode.UserRead | UnixFileMode.UserWrite |
                        UnixFileMode.GroupRead | UnixFileMode.OtherRead;
                }

                var bytes = Encoding.UTF8.GetBytes(script);

                using (var stream = new FileStream(temporary, options))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporary, path, overwrite: true);
                temporary = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                context.Output.WriteDiagnostic(Diagnostic.Error(
                    DiagnosticCodes.HandlerFailed,
                    $"Could not write '{path}': {exception.Message}",
                    shell));

                return ValueTask.FromResult(CommandResult.FromExitCode(ExitCodes.Failure));
            }
            finally
            {
                if (temporary is not null)
                {
                    try
                    {
                        File.Delete(temporary);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // Cleanup must not replace the useful diagnostic or the success result.
                    }
                }
            }

            context.Output.WriteLine($"Wrote {path}");
            context.Output.AddData("shell", shell);
            context.Output.AddData("path", path);

            if (frontend is not null)
            {
                context.Output.AddData("frontend", frontend);
            }

            if (cache is not null)
            {
                context.Output.AddData("cache", cache);
            }

            if (CompletionScripts.PostInstallNote(shell, path) is { } note)
            {
                context.Output.WriteLine(note);
                context.Output.AddData("note", note);
            }

            return ValueTask.FromResult(CommandResult.Success);
        }
    }

    /// <summary>Answers the question a shell script asks on every keypress.</summary>
    internal sealed class CompleteHandler(
        Func<CancellationToken, ValueTask<CommandCatalog>> catalogSource,
        ParserOptions parser,
        CompletionService service) : ICommandHandler
    {
        public async ValueTask<CommandResult> ExecuteAsync(
            CommandContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);

            var line = context.Values.GetValueOrDefault<string>(LineArgument) ?? string.Empty;
            var position = context.Values.WasSpecified(PositionOption)
                ? context.Values.GetValueOrDefault<int>(PositionOption)
                : (int?)null;

            CompletionResult result;

            if (line.Length > CompletionLine.MaxLineLength)
            {
                result = CompletionResult.Failed;
            }
            else
            {
                // A fresh snapshot per keypress, so a plugin that loaded a second ago is included.
                var catalog = await catalogSource(cancellationToken).ConfigureAwait(false);
                var request = CompletionRequest.ForLine(catalog, line, position) with { Parser = parser };

                result = await service.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            }

            // The prose lane carries the wire format, which is what the scripts read; the shells
            // never pass --json, so it is never suppressed on the path that matters. Under --json
            // the same answer arrives as data, which is what a GUI palette or a test wants.
            if (context.Output is ConsoleOutput console)
            {
                CompletionProtocol.Write(console.TextTarget, result);
                console.Flush();
            }
            else
            {
                context.Output.Write(CompletionProtocol.Write(result));
            }

            // The JSON tree is envelope-only; building it in text mode used to allocate one node
            // per candidate for an answer nobody could see.
            if (context.Output.IsMachineReadable)
            {
                context.Output.SetData(ToJson(result));
            }

            // Exit zero even when the answer is "nothing" or "this line is not valid": whether a
            // completion succeeded is carried by the trailer, and a non-zero exit would make a
            // shell think the program is broken rather than the line unfinished.
            return CommandResult.Success;
        }

        private static JsonObject ToJson(CompletionResult result)
        {
            var items = new JsonArray();

            foreach (var item in result.Items)
            {
                items.Add((JsonNode?)new JsonObject
                {
                    ["value"] = JsonValue.Create(item.Value),
                    ["summary"] = item.Summary is null ? null : JsonValue.Create(item.Summary),
                    ["kind"] = JsonValue.Create(item.Kind.ToString().ToLowerInvariant()),
                });
            }

            var path = new JsonArray();

            foreach (var segment in result.CommandPath)
            {
                path.Add((JsonNode?)JsonValue.Create(segment));
            }

            return new JsonObject
            {
                ["items"] = items,
                ["directives"] = JsonValue.Create((int)result.Directives),

                // The last two keys are always written, because a documented key that comes and
                // goes forces every consumer to branch on its presence rather than on its value.
                // `null` for the pattern and an empty array for the path, so
                // `.data.command | join(" ")` holds for the commonest completion of all —
                // `acme <TAB>`, where nothing has routed yet.
                ["filePattern"] = result.FilePattern is { Length: > 0 } pattern
                    ? JsonValue.Create(pattern)
                    : null,
                ["insertionPrefix"] = result.InsertionPrefix is { Length: > 0 } insertion
                    ? JsonValue.Create(insertion)
                    : string.Empty,
                ["command"] = path,
            };
        }
    }
}
