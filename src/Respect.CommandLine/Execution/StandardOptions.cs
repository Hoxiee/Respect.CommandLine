namespace Respect.CommandLine;

/// <summary>
/// The standard options an application may have injected as globals.
/// </summary>
/// <remarks>
/// <para>
/// All four are injected by default. A host that already owns one of the spellings — a
/// <c>--json</c> with its own schema, or a program with no version to report — selects the ones it
/// wants here rather than switching every one of them off and declaring replacements by hand.
/// </para>
/// <para>
/// The value is a set: <see cref="Help"/> | <see cref="Version"/> is the usual pair. An option that
/// is not selected is not injected, so its spelling is an ordinary unknown option. A host global
/// declaration under any of those names keeps its own meaning either way. `help` and `version`
/// remain reserved at the command level by <see cref="DescriptorValidator"/>; `json` and
/// `no-color` may also be declared by an individual command.
/// </para>
/// </remarks>
[Flags]
public enum StandardOptions
{
    /// <summary>Inject nothing. Every standard spelling becomes an ordinary option name.</summary>
    None = 0,

    /// <summary>Inject <c>--help</c> and <c>-h</c>.</summary>
    Help = 1,

    /// <summary>Inject <c>--version</c>.</summary>
    Version = 2,

    /// <summary>Inject <c>--json</c>.</summary>
    Json = 4,

    /// <summary>Inject <c>--no-color</c>.</summary>
    NoColor = 8,

    /// <summary>Inject every standard option, which is the default.</summary>
    All = Help | Version | Json | NoColor,
}
