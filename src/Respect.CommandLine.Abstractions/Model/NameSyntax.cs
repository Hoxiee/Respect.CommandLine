namespace Respect.CommandLine;

/// <summary>
/// The naming rules the model enforces.
/// </summary>
/// <remarks>
/// Commands, options, and arguments all share one shape: lower-case ASCII, digits, and
/// interior hyphens. POSIX recommends utility names be lower-case and short; GNU long options
/// are conventionally hyphen-separated. Holding every name to the same rule means a descriptor
/// cannot declare something a shell would make awkward to type, and it keeps generated help,
/// completion scripts, and JSON keys free of escaping questions.
/// </remarks>
public static class NameSyntax
{
    /// <summary>
    /// Determines whether a name is well-formed.
    /// </summary>
    /// <param name="name">The candidate name, without any dash prefix.</param>
    /// <returns><see langword="true"/> if the name is valid.</returns>
    public static bool IsValid(string? name) => Validate(name) is null;

    /// <summary>
    /// Validates a name, describing the first problem found.
    /// </summary>
    /// <param name="name">The candidate name, without any dash prefix.</param>
    /// <returns>A message describing the problem, or <see langword="null"/> if the name is valid.</returns>
    public static string? Validate(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "must not be empty";
        }

        if (name.StartsWith('-'))
        {
            return "must not include a leading dash; names are stored bare and rendered with dashes";
        }

        if (!char.IsAsciiLetterLower(name[0]) && !char.IsAsciiDigit(name[0]))
        {
            return $"must start with a lower-case ASCII letter or digit, but starts with '{name[0]}'";
        }

        if (name[^1] == '-')
        {
            return "must not end with a hyphen";
        }

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];

            if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))
            {
                continue;
            }

            if (c == '-')
            {
                if (name[i - 1] == '-')
                {
                    return "must not contain consecutive hyphens";
                }

                continue;
            }

            return char.IsAsciiLetterUpper(c)
                ? $"must be lower-case, but contains '{c}'"
                : $"must contain only lower-case ASCII letters, digits, and hyphens, but contains '{c}'";
        }

        return null;
    }

    /// <summary>
    /// Determines whether a character is usable as a short option name.
    /// </summary>
    /// <param name="value">The candidate character.</param>
    /// <returns><see langword="true"/> if the character is an ASCII letter or digit.</returns>
    /// <remarks>
    /// Restricted to alphanumerics so that short-option bundling stays decidable: <c>-abc</c>
    /// can only be read as a bundle if every character in it could name an option.
    /// </remarks>
    public static bool IsValidShortName(char value) => char.IsAsciiLetterOrDigit(value);
}
