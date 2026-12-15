using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Renders help as the command model itself, for a machine.
/// </summary>
/// <remarks>
/// <para>
/// This renderer serializes <b>descriptors</b>, not <see cref="HelpModel"/>, and the difference
/// is the contract. A machine consumer wants the command's declaration — the same shape it
/// would receive over a pipe from a command implemented in another process — not our prose
/// layout. Were <c>--help --json</c> to emit the help model, the published schema would
/// describe our renderer, and every improvement to the human output would be a breaking change.
/// </para>
/// <para>
/// The format is <see cref="CommandModelJson"/>'s and is not restated here: one wire format, one
/// place it is decided. See <c>docs/help-output.md</c>.
/// </para>
/// </remarks>
public static class JsonHelpRenderer
{
    /// <summary>
    /// Builds the help document.
    /// </summary>
    /// <param name="request">What to document.</param>
    /// <returns>
    /// The document: <c>contractVersion</c>, <c>path</c>, <c>command</c>,
    /// <c>inheritedOptions</c>, <c>globalOptions</c>, <c>shadowed</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// A <see cref="JsonNode"/> rather than a string, because the output layer embeds this as the
    /// <c>data</c> of the standard envelope. Help is not a second machine format; it is the
    /// ordinary one, carrying the model.
    /// </remarks>
    public static JsonObject Document(HelpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return new JsonObject
        {
            // What a plugin host can ask a binary before loading anything of it.
            ["contractVersion"] = JsonValue.Create(ContractVersion.Current),
            ["path"] = Segments(request.InvocationPath),
            ["command"] = JsonSerializer.SerializeToNode(
                Safe(request.Syntax.Command, request.IncludeHidden),
                CommandModelJson.DescriptorTypeInfo),
            ["inheritedOptions"] = JsonSerializer.SerializeToNode(
                SafeOptions(request.Syntax.InheritedOptions, request.IncludeHidden),
                CommandModelJson.OptionListTypeInfo),
            ["globalOptions"] = JsonSerializer.SerializeToNode(
                SafeOptions(request.Syntax.GlobalOptions, request.IncludeHidden),
                CommandModelJson.OptionListTypeInfo),
            ["shadowed"] = Shadowed(request),
        };
    }

    /// <summary>
    /// Renders the help document as JSON.
    /// </summary>
    /// <param name="request">What to document.</param>
    /// <param name="indented">Whether to indent, for output a person will also read.</param>
    /// <returns>The JSON.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public static string Render(HelpRequest request, bool indented = false)
        => Document(request).ToJsonString(indented ? CommandModelJson.IndentedOptions : CommandModelJson.Options);

    /// <summary>
    /// The commands a name collision left unnameable, under the names that do reach them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Flat, and beside <c>command</c> rather than inside it, because nesting each one at its
    /// place in the tree would recreate the collision that put it here: two children of one node
    /// can no more share a name in a JSON object than in a descriptor. Each entry carries its own
    /// path instead, relative to this document's.
    /// </para>
    /// <para>
    /// Present even when empty. A consumer that has to distinguish "no collisions" from "this
    /// version does not tell me" is a consumer that will guess, and the ordinary case — an empty
    /// array — is the one it must not have to guess about.
    /// </para>
    /// </remarks>
    private static JsonArray Shadowed(HelpRequest request)
    {
        var array = new JsonArray();

        foreach (var shadowed in request.Shadowed)
        {
            if (!request.IncludeHidden && shadowed.Command.Visibility == CommandVisibility.Hidden)
            {
                continue;
            }

            // Cast for the reason given on Segments: the generic Add<T> would have to reflect
            // over T.
            array.Add((JsonNode?)new JsonObject
            {
                ["qualifiedName"] = JsonValue.Create(shadowed.QualifiedName),
                ["path"] = Segments(shadowed.Path),
                ["id"] = JsonValue.Create(shadowed.Id.Value),
                ["sourceId"] = JsonValue.Create(shadowed.SourceId),
                ["command"] = JsonSerializer.SerializeToNode(
                    Safe(shadowed.Command, request.IncludeHidden),
                    CommandModelJson.DescriptorTypeInfo),
            });
        }

        return array;
    }

    /// <summary>
    /// Builds the JSON array for a command path.
    /// </summary>
    /// <remarks>
    /// The cast is load-bearing, here and everywhere else in this file: it binds the non-generic
    /// <c>JsonArray.Add</c>, where <c>Add&lt;T&gt;</c> would have to reflect over whatever T turned
    /// out to be and is neither trim- nor AOT-safe.
    /// </remarks>
    private static JsonArray Segments(ImmutableArray<string> path)
    {
        var array = new JsonArray();

        foreach (var segment in path)
        {
            array.Add((JsonNode?)JsonValue.Create(segment));
        }

        return array;
    }

    /// <summary>
    /// Strips what the caller did not ask to see and masks secret defaults throughout the
    /// subtree.
    /// </summary>
    /// <remarks>
    /// Hidden means hidden in both renderings. A hidden option that a person cannot find in
    /// <c>--help</c> but a script can read out of <c>--help --json</c> would be hidden from
    /// exactly the wrong audience. Secret defaults are masked in every command in the tree,
    /// including descendants and shadowed commands, because the JSON document carries the whole
    /// projected descriptor tree rather than only the current command.
    /// </remarks>
    private static CommandDescriptor Safe(CommandDescriptor command, bool includeHidden)
    {
        var children = ImmutableArray.CreateBuilder<CommandDescriptor>(command.Subcommands.Length);

        foreach (var child in command.Subcommands)
        {
            if (includeHidden || child.Visibility != CommandVisibility.Hidden)
            {
                children.Add(Safe(child, includeHidden));
            }
        }

        return command with
        {
            Options = SafeOptions(command.Options, includeHidden),
            Arguments = SafeArguments(command.Arguments),
            Subcommands = children.ToImmutable(),
        };
    }

    private static ImmutableArray<OptionDescriptor> SafeOptions(
        ImmutableArray<OptionDescriptor> options,
        bool includeHidden)
    {
        var visible = ImmutableArray.CreateBuilder<OptionDescriptor>(options.Length);

        foreach (var option in options)
        {
            if (!includeHidden && option.Hidden)
            {
                continue;
            }

            visible.Add(option.Secret && option.DefaultValue is { Length: > 0 }
                ? option with { DefaultValue = Redaction.Marker }
                : option);
        }

        return visible.ToImmutable();
    }

    private static ImmutableArray<ArgumentDescriptor> SafeArguments(ImmutableArray<ArgumentDescriptor> arguments)
    {
        var safe = ImmutableArray.CreateBuilder<ArgumentDescriptor>(arguments.Length);

        foreach (var argument in arguments)
        {
            safe.Add(argument.Secret && argument.DefaultValue is { Length: > 0 }
                ? argument with { DefaultValue = Redaction.Marker }
                : argument);
        }

        return safe.ToImmutable();
    }
}
