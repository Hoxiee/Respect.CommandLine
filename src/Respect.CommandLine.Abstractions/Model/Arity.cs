using System.Globalization;
using System.Text.Json.Serialization;

namespace Respect.CommandLine;

/// <summary>
/// How many values a token consumes: a minimum and a maximum.
/// </summary>
/// <remarks>
/// <para>
/// For an option this is the arity of a <em>single occurrence</em>. Whether the option may
/// appear more than once is a separate concern, expressed by
/// <see cref="OptionDescriptor.Repeatable"/>. Keeping the two apart is what lets the model
/// distinguish <c>-vvv</c> (a flag that occurs three times) from <c>--files a b c</c> (one
/// occurrence consuming three values), which are different shapes that a single "allow
/// multiple" switch conflates.
/// </para>
/// <para>
/// For an argument this is the total number of operands consumed.
/// </para>
/// </remarks>
[JsonConverter(typeof(ArityJsonConverter))]
public readonly record struct Arity
{
    /// <summary>
    /// The sentinel <see cref="MaxValues"/> for an unbounded arity.
    /// </summary>
    public const int Unbounded = int.MaxValue;

    /// <summary>
    /// Initializes a new arity.
    /// </summary>
    /// <param name="minValues">The smallest number of values accepted.</param>
    /// <param name="maxValues">The largest number of values accepted, or <see cref="Unbounded"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="minValues"/> is negative, or <paramref name="maxValues"/> is less than
    /// <paramref name="minValues"/>.
    /// </exception>
    public Arity(int minValues, int maxValues)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minValues);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxValues, minValues);

        MinValues = minValues;
        MaxValues = maxValues;
    }

    /// <summary>Gets the smallest number of values accepted.</summary>
    public int MinValues { get; }

    /// <summary>Gets the largest number of values accepted, or <see cref="Unbounded"/>.</summary>
    public int MaxValues { get; }

    /// <summary>Gets an arity that consumes no values, making an option a flag.</summary>
    public static Arity Zero => new(0, 0);

    /// <summary>
    /// Gets an arity whose value is optional, as in <c>--pager[=WHEN]</c>.
    /// </summary>
    /// <remarks>
    /// An optional value is only ever taken from an attached form (<c>--pager=always</c> or
    /// <c>-Palways</c>). A separate token is never consumed, because doing so would make
    /// <c>--pager file.txt</c> ambiguous.
    /// </remarks>
    public static Arity ZeroOrOne => new(0, 1);

    /// <summary>Gets an arity that requires exactly one value.</summary>
    public static Arity ExactlyOne => new(1, 1);

    /// <summary>Gets an arity that accepts any number of values, including none.</summary>
    public static Arity ZeroOrMore => new(0, Unbounded);

    /// <summary>Gets an arity that requires at least one value.</summary>
    public static Arity OneOrMore => new(1, Unbounded);

    /// <summary>Gets a value indicating whether no value is consumed, making this a flag.</summary>
    public bool IsFlag => MaxValues == 0;

    /// <summary>Gets a value indicating whether a value must be supplied.</summary>
    public bool IsValueRequired => MinValues >= 1;

    /// <summary>
    /// Gets a value indicating whether a value may be supplied but is not required.
    /// </summary>
    public bool IsValueOptional => MinValues == 0 && MaxValues >= 1;

    /// <summary>Gets a value indicating whether more than one value may be consumed.</summary>
    public bool IsVariadic => MaxValues > 1;

    /// <summary>Gets a value indicating whether the number of values is unbounded.</summary>
    public bool IsUnbounded => MaxValues == Unbounded;

    /// <summary>
    /// Determines whether the given count of values satisfies this arity.
    /// </summary>
    /// <param name="count">The number of values supplied.</param>
    /// <returns><see langword="true"/> if <paramref name="count"/> is within range.</returns>
    public bool IsSatisfiedBy(int count) => count >= MinValues && count <= MaxValues;

    /// <summary>
    /// Attempts to read an arity from the form <see cref="ToString"/> produces.
    /// </summary>
    /// <param name="text">The text, such as <c>1</c>, <c>0..1</c>, or <c>1..*</c>.</param>
    /// <param name="arity">The parsed arity, or the default value on failure.</param>
    /// <returns><see langword="true"/> if <paramref name="text"/> was understood.</returns>
    /// <remarks>
    /// This round-trips <see cref="ToString"/>, which is what lets an arity travel as a compact
    /// string in serialized form rather than as a pair of numbers with
    /// <see cref="Unbounded"/> showing through as <c>2147483647</c>.
    /// </remarks>
    public static bool TryParse(string? text, out Arity arity)
    {
        arity = default;

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var separator = text.IndexOf("..", StringComparison.Ordinal);

        if (separator < 0)
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var exact))
            {
                return false;
            }

            arity = new Arity(exact, exact);
            return true;
        }

        var minText = text[..separator];
        var maxText = text[(separator + 2)..];

        if (!int.TryParse(minText, NumberStyles.None, CultureInfo.InvariantCulture, out var min))
        {
            return false;
        }

        int max;
        if (maxText is "*")
        {
            max = Unbounded;
        }
        else if (!int.TryParse(maxText, NumberStyles.None, CultureInfo.InvariantCulture, out max))
        {
            return false;
        }

        if (max < min)
        {
            return false;
        }

        arity = new Arity(min, max);
        return true;
    }

    /// <summary>
    /// Reads an arity from the form <see cref="ToString"/> produces.
    /// </summary>
    /// <param name="text">The text, such as <c>1</c>, <c>0..1</c>, or <c>1..*</c>.</param>
    /// <returns>The parsed arity.</returns>
    /// <exception cref="FormatException"><paramref name="text"/> is not a valid arity.</exception>
    public static Arity Parse(string text)
        => TryParse(text, out var arity)
            ? arity
            : throw new FormatException($"'{text}' is not a valid arity. Expected a count such as '1', or a range such as '0..1' or '1..*'.");

    /// <inheritdoc/>
    public override string ToString() => (MinValues, MaxValues) switch
    {
        (0, 0) => "0",
        (0, 1) => "0..1",
        (1, 1) => "1",
        (var min, Unbounded) => $"{min.ToString(CultureInfo.InvariantCulture)}..*",
        var (min, max) when min == max => min.ToString(CultureInfo.InvariantCulture),
        var (min, max) => $"{min.ToString(CultureInfo.InvariantCulture)}..{max.ToString(CultureInfo.InvariantCulture)}",
    };
}
