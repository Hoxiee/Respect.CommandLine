using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Answers the one question routing needs to ask about an option token.
/// </summary>
/// <remarks>
/// <para>
/// The router walks past options looking for command names, and to walk past
/// <c>--output out</c> it has to know that <c>out</c> is a value rather than a command. That is a
/// narrower question than parsing — nothing is recorded, nothing is reported — so it is answered
/// against the raw declarations instead of a resolved <see cref="CommandSyntax"/>, which cannot be
/// built before a command is resolved.
/// </para>
/// <para>
/// Being a guess, it is a conservative one: an option nobody declares is assumed to take nothing,
/// so an unknown token is left where it is and the parser gets to report it properly.
/// </para>
/// </remarks>
internal static class OptionScan
{
    /// <summary>
    /// Determines whether an option token takes the following argument as its value.
    /// </summary>
    /// <param name="text">The token, dashes included.</param>
    /// <param name="local">The resolved command's own options, empty before one is resolved.</param>
    /// <param name="globals">The host's global options.</param>
    /// <param name="allowAbbreviations">Whether an unambiguous long-option prefix counts.</param>
    /// <returns><see langword="true"/> if the next argument belongs to this option.</returns>
    internal static bool ConsumesFollowingToken(
        string text,
        ImmutableArray<OptionDescriptor> local,
        ImmutableArray<OptionDescriptor> globals,
        bool allowAbbreviations)
    {
        if (text.Length < 2 || text[0] != '-')
        {
            return false;
        }

        if (text[1] == '-')
        {
            var body = text[2..];

            // `--` ends routing elsewhere, and `--name=value` carries its own value.
            if (body.Length == 0 || body.Contains('=', StringComparison.Ordinal))
            {
                return false;
            }

            return FindLong(body, local, globals, allowAbbreviations) is { } option
                && option.Arity.IsValueRequired;
        }

        for (var position = 1; position < text.Length; position++)
        {
            if (FindShort(text[position], local, globals) is not { } option)
            {
                return false;
            }

            if (option.Arity.IsFlag)
            {
                continue;
            }

            // Only the last letter of a cluster can take a following argument: anything after a
            // value-taking letter is the value itself, as in `-ovalue`.
            return position == text.Length - 1 && option.Arity.IsValueRequired;
        }

        return false;
    }

    private static OptionDescriptor? FindLong(
        string body,
        ImmutableArray<OptionDescriptor> local,
        ImmutableArray<OptionDescriptor> globals,
        bool allowAbbreviations)
    {
        if (Exact(body, local) is { } declared)
        {
            return declared;
        }

        if (Exact(body, globals) is { } global)
        {
            return global;
        }

        // A `no-` form clears a flag and never takes a value, so recognising it here is enough.
        if (IsNegation(body, local) || IsNegation(body, globals))
        {
            return null;
        }

        if (!allowAbbreviations)
        {
            return null;
        }

        // An abbreviation matching two options is left alone: the parser reports it as ambiguous,
        // and guessing which one it was would only produce a second, misleading diagnostic.
        return Abbreviated(body, local, globals);
    }

    private static OptionDescriptor? Exact(string body, ImmutableArray<OptionDescriptor> options)
    {
        foreach (var option in options)
        {
            if (string.Equals(option.Name, body, StringComparison.Ordinal))
            {
                return option;
            }

            foreach (var alias in option.Aliases)
            {
                if (string.Equals(alias, body, StringComparison.Ordinal))
                {
                    return option;
                }
            }
        }

        return null;
    }

    private static bool IsNegation(string body, ImmutableArray<OptionDescriptor> options)
    {
        foreach (var option in options)
        {
            if (option.SupportsNegation && string.Equals(option.GetNegatedName(), body, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static OptionDescriptor? Abbreviated(
        string body,
        ImmutableArray<OptionDescriptor> local,
        ImmutableArray<OptionDescriptor> globals)
    {
        OptionDescriptor? found = null;

        foreach (var option in local)
        {
            if (Prefixes(body, option))
            {
                if (found is not null && !ReferenceEquals(found, option))
                {
                    return null;
                }

                found = option;
            }
        }

        foreach (var option in globals)
        {
            if (Prefixes(body, option))
            {
                if (found is not null && !ReferenceEquals(found, option))
                {
                    return null;
                }

                found = option;
            }
        }

        return found;
    }

    private static bool Prefixes(string body, OptionDescriptor option)
    {
        if (option.Name.StartsWith(body, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var alias in option.Aliases)
        {
            if (alias.StartsWith(body, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static OptionDescriptor? FindShort(
        char letter,
        ImmutableArray<OptionDescriptor> local,
        ImmutableArray<OptionDescriptor> globals)
    {
        foreach (var option in local)
        {
            if (option.Short == letter)
            {
                return option;
            }
        }

        foreach (var option in globals)
        {
            if (option.Short == letter)
            {
                return option;
            }
        }

        return null;
    }
}
