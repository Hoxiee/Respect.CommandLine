using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Respect.CommandLine;

/// <summary>
/// A validated, lazily materialized view of a completion snapshot body.
/// </summary>
/// <remarks>
/// The body is scanned once with <see cref="Utf8JsonReader"/>: that pass proves the whole file is
/// structurally valid (an unvisited descriptor is still a miss when corrupt) and records compact
/// node, scope and name tables as offsets into the body. Routing then touches only the matched
/// nodes and their descriptors, and no whole-body DOM is built. All offsets are relative to the
/// body bytes; the reader must stay alive until completion returns.
/// </remarks>
internal sealed class CompletionSnapshotReader : IDisposable
{
    // The live catalog builder allows at most 10,000 commands and 32 levels of nesting. A
    // snapshot claiming more than that cannot have come from a valid catalog and must not be able
    // to turn a keypress into an unbounded walk.
    private const int MaxNodes = 10_000;
    private const int MaxDepth = 32;

    private readonly ReadOnlyMemory<byte> _body;
    private readonly NodeInfo[] _nodes;
    private readonly NameEntry[] _names;
    private readonly ScopeInfo[] _scopes;
    private readonly Dictionary<int, string>? _escapedNames;
    private bool _disposed;

    private CompletionSnapshotReader(
        ReadOnlyMemory<byte> body,
        ParserOptions parser,
        int maxItems,
        NodeInfo[] nodes,
        NameEntry[] names,
        ScopeInfo[] scopes,
        Dictionary<int, string>? escapedNames)
    {
        _body = body;
        Parser = parser;
        MaxItems = maxItems;
        _nodes = nodes;
        _names = names;
        _scopes = scopes;
        _escapedNames = escapedNames;
    }

    public ParserOptions Parser { get; }

    public int MaxItems { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ArrayPool<NodeInfo>.Shared.Return(_nodes);
        ArrayPool<NameEntry>.Shared.Return(_names);
        ArrayPool<ScopeInfo>.Shared.Return(_scopes);
    }

    public static bool TryParse(ReadOnlyMemory<byte> body, out CompletionSnapshotReader? reader)
    {
        reader = null;

        try
        {
            return TryParseCore(body, out reader);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static bool TryParseCore(ReadOnlyMemory<byte> body, out CompletionSnapshotReader? result)
    {
        result = null;
        var span = body.Span;
        var json = new Utf8JsonReader(span, new JsonReaderOptions { MaxDepth = 128 });

        if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        var hasParser = false;
        var hasMaxItems = false;
        var hasRoot = false;
        var parserStart = 0;
        var parserLength = 0;
        var rootStart = 0;
        var rootLength = 0;
        var maxItems = 0;

        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (json.ValueTextEquals("maxItems"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.Number || !json.TryGetInt32(out var value))
                {
                    return false;
                }

                maxItems = Math.Max(0, value);
                hasMaxItems = true;
            }
            else if (json.ValueTextEquals("parser"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
                {
                    return false;
                }

                parserStart = (int)json.TokenStartIndex;
                if (!SkipValue(ref json))
                {
                    return false;
                }

                parserLength = (int)json.BytesConsumed - parserStart;
                hasParser = true;
            }
            else if (json.ValueTextEquals("root"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
                {
                    return false;
                }

                rootStart = (int)json.TokenStartIndex;
                if (!SkipValue(ref json))
                {
                    return false;
                }

                rootLength = (int)json.BytesConsumed - rootStart;
                hasRoot = true;
            }
            else
            {
                if (!json.Read() || !SkipValue(ref json))
                {
                    return false;
                }
            }
        }

        if (!hasParser || !hasMaxItems || !hasRoot || json.Read())
        {
            return false;
        }

        var parser = JsonSerializer.Deserialize(
            span.Slice(parserStart, parserLength),
            CompletionSnapshotJson.Default.ParserOptions);

        if (parser is null || !CompletionSnapshot.ValidOptions(parser.GlobalOptions))
        {
            return false;
        }

        var nodes = new PooledList<NodeInfo>(Math.Max(16, span.Length / 256));
        var names = new PooledList<NameEntry>(Math.Max(16, span.Length / 128));
        var scopes = new PooledList<ScopeInfo>(Math.Max(16, span.Length / 4096));
        var transferred = false;

        try
        {
            scopes.Add(default);
            Dictionary<int, string>? escapedNames = null;
            var queue = new Queue<ScopeSlice>();
            queue.Enqueue(new ScopeSlice(rootStart, rootLength, ScopeId: 0, Depth: 1));

            while (queue.Count > 0)
            {
                var slice = queue.Dequeue();

                if (!ParseScope(span, slice, nodes, names, scopes, queue, ref escapedNames))
                {
                    return false;
                }
            }

            result = new CompletionSnapshotReader(
                body,
                parser,
                maxItems,
                nodes.Items,
                names.Items,
                scopes.Items,
                escapedNames);
            transferred = true;
            return true;
        }
        finally
        {
            if (!transferred)
            {
                nodes.Dispose();
                names.Dispose();
                scopes.Dispose();
            }
        }
    }

    private sealed class PooledList<T>(int capacity) : IDisposable
    {
        private T[] _items = ArrayPool<T>.Shared.Rent(Math.Max(16, capacity));
        private bool _returned;

        public int Count { get; private set; }

        public T[] Items => _items;

        public T this[int index]
        {
            get => _items[index];
            set => _items[index] = value;
        }

        public void Add(T item)
        {
            if (Count == _items.Length)
            {
                var grown = ArrayPool<T>.Shared.Rent(_items.Length * 2);
                Array.Copy(_items, grown, Count);
                ArrayPool<T>.Shared.Return(_items);
                _items = grown;
            }

            _items[Count++] = item;
        }

        public void Dispose()
        {
            if (_returned)
            {
                return;
            }

            _returned = true;
            ArrayPool<T>.Shared.Return(_items);
        }
    }

    private static bool ParseScope(
        ReadOnlySpan<byte> body,
        ScopeSlice slice,
        PooledList<NodeInfo> nodes,
        PooledList<NameEntry> names,
        PooledList<ScopeInfo> scopes,
        Queue<ScopeSlice> queue,
        ref Dictionary<int, string>? escapedNames)
    {
        var span = body.Slice(slice.Start, slice.Length);
        var json = new Utf8JsonReader(span, new JsonReaderOptions { MaxDepth = 128 });

        if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        var nodeStart = nodes.Count;
        var nodeCount = 0;
        var hasNodes = false;
        var namesStart = -1;
        var namesLength = 0;

        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (json.ValueTextEquals("nodes"u8))
            {
                if (hasNodes
                    || !json.Read() || json.TokenType != JsonTokenType.StartArray
                    || !json.Read() || json.TokenType == JsonTokenType.EndArray)
                {
                    return false;
                }

                while (true)
                {
                    if (json.TokenType != JsonTokenType.StartObject
                        || !ParseNode(
                            body,
                            slice.Start,
                            slice.Depth,
                            ref json,
                            nodes,
                            scopes,
                            queue))
                    {
                        return false;
                    }

                    nodeCount++;

                    if (nodes.Count > MaxNodes || !json.Read())
                    {
                        return false;
                    }

                    if (json.TokenType == JsonTokenType.EndArray)
                    {
                        break;
                    }
                }

                hasNodes = true;
            }
            else if (json.ValueTextEquals("names"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
                {
                    return false;
                }

                namesStart = slice.Start + (int)json.TokenStartIndex;
                if (!SkipValue(ref json))
                {
                    return false;
                }

                namesLength = slice.Start + (int)json.BytesConsumed - namesStart;
            }
            else
            {
                if (!json.Read() || !SkipValue(ref json))
                {
                    return false;
                }
            }
        }

        if (!hasNodes || namesStart < 0)
        {
            return false;
        }

        var nameStart = names.Count;

        if (!ParseNames(body, namesStart, namesLength, nodeCount, names, ref escapedNames))
        {
            return false;
        }

        var nameCount = names.Count - nameStart;
        if (nameCount == 0)
        {
            return false;
        }

        scopes[slice.ScopeId] = new ScopeInfo(nodeStart, nodeCount, nameStart, nameCount);
        return true;
    }

    private static bool ParseNode(
        ReadOnlySpan<byte> body,
        int baseOffset,
        int depth,
        ref Utf8JsonReader json,
        PooledList<NodeInfo> nodes,
        PooledList<ScopeInfo> scopes,
        Queue<ScopeSlice> queue)
    {
        var descriptorStart = -1;
        var descriptorLength = 0;
        var sourceStart = -1;
        var sourceLength = 0;
        var childScope = -1;
        var shadowed = false;

        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (json.ValueTextEquals("descriptor"u8))
            {
                if (descriptorStart >= 0
                    || !json.Read() || json.TokenType != JsonTokenType.StartObject)
                {
                    return false;
                }

                descriptorStart = baseOffset + (int)json.TokenStartIndex;

                if (!ValidateDescriptor(ref json))
                {
                    return false;
                }

                descriptorLength = baseOffset + (int)json.BytesConsumed - descriptorStart;
            }
            else if (json.ValueTextEquals("source"u8))
            {
                if (sourceStart >= 0 || !json.Read() || json.TokenType != JsonTokenType.String)
                {
                    return false;
                }

                sourceStart = baseOffset + (int)json.TokenStartIndex;
                sourceLength = baseOffset + (int)json.BytesConsumed - sourceStart;
            }
            else if (json.ValueTextEquals("shadowed"u8))
            {
                if (!json.Read()
                    || json.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                {
                    return false;
                }

                shadowed = json.TokenType == JsonTokenType.True;
            }
            else if (json.ValueTextEquals("children"u8))
            {
                if (childScope >= 0
                    || !json.Read() || json.TokenType != JsonTokenType.StartObject
                    || depth >= MaxDepth)
                {
                    return false;
                }

                var childStart = baseOffset + (int)json.TokenStartIndex;

                if (!SkipValue(ref json))
                {
                    return false;
                }

                var childLength = baseOffset + (int)json.BytesConsumed - childStart;
                childScope = scopes.Count;
                scopes.Add(default);
                queue.Enqueue(new ScopeSlice(childStart, childLength, childScope, depth + 1));
            }
            else
            {
                if (!json.Read() || !SkipValue(ref json))
                {
                    return false;
                }
            }
        }

        if (descriptorStart < 0 || sourceStart < 0)
        {
            return false;
        }

        nodes.Add(new NodeInfo(
            descriptorStart, descriptorLength, sourceStart, sourceLength, childScope, shadowed));
        return true;
    }

    private static bool ValidateDescriptor(ref Utf8JsonReader json)
    {
        var hasId = false;
        var hasName = false;

        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                return hasId && hasName;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (json.ValueTextEquals("id"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.String
                    || json.ValueTextEquals(""u8) || !IsValidCommandId(ref json))
                {
                    return false;
                }

                hasId = true;
            }
            else if (json.ValueTextEquals("name"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.String || json.ValueTextEquals(""u8))
                {
                    return false;
                }

                hasName = true;
            }
            else if (json.ValueTextEquals("summary"u8) || json.ValueTextEquals("deprecationMessage"u8))
            {
                if (!json.Read()
                    || json.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("visibility"u8))
            {
                if (!json.Read()
                    || json.TokenType != JsonTokenType.Number
                    || !json.TryGetInt32(out var visibility)
                    || visibility < (int)CommandVisibility.Normal
                    || visibility > (int)CommandVisibility.Deprecated)
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("aliases"u8))
            {
                if (!json.Read() || !ValidateStringArray(ref json, nonEmpty: true))
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("allowUnmatchedTokens"u8))
            {
                if (!json.Read() || json.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("subcommands"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.StartArray
                    || !json.Read() || json.TokenType != JsonTokenType.EndArray)
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("options"u8))
            {
                if (!json.Read() || !ValidateParameterArray(ref json, aliases: true))
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("arguments"u8))
            {
                if (!json.Read() || !ValidateParameterArray(ref json, aliases: false))
                {
                    return false;
                }
            }
            else
            {
                if (!json.Read() || !SkipValue(ref json))
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static bool ValidateParameterArray(ref Utf8JsonReader json, bool aliases)
    {
        if (json.TokenType != JsonTokenType.StartArray || !json.Read())
        {
            return false;
        }

        if (json.TokenType == JsonTokenType.EndArray)
        {
            return true;
        }

        while (true)
        {
            if (json.TokenType != JsonTokenType.StartObject
                || !ValidateParameterObject(ref json, aliases)
                || !json.Read())
            {
                return false;
            }

            if (json.TokenType == JsonTokenType.EndArray)
            {
                return true;
            }
        }
    }

    private static bool ValidateParameterObject(ref Utf8JsonReader json, bool aliases)
    {
        var hasName = false;

        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                return hasName;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (json.ValueTextEquals("name"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.String || json.ValueTextEquals(""u8))
                {
                    return false;
                }

                hasName = true;
            }
            else if (aliases && json.ValueTextEquals("aliases"u8))
            {
                if (!json.Read() || !ValidateStringArray(ref json, nonEmpty: true))
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("allowedValues"u8))
            {
                if (!json.Read() || !ValidateStringArray(ref json, nonEmpty: false))
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("completion"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
                {
                    return false;
                }

                if (!ValidateCompletionHint(ref json))
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("recursive"u8)
                || json.ValueTextEquals("hidden"u8)
                || json.ValueTextEquals("required"u8)
                || json.ValueTextEquals("repeatable"u8)
                || json.ValueTextEquals("supportsNegation"u8))
            {
                if (!json.Read() || json.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                {
                    return false;
                }
            }
            else
            {
                if (!json.Read() || !SkipValue(ref json))
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static bool ValidateStringArray(ref Utf8JsonReader json, bool nonEmpty)
    {
        if (json.TokenType != JsonTokenType.StartArray || !json.Read())
        {
            return false;
        }

        if (json.TokenType == JsonTokenType.EndArray)
        {
            return true;
        }

        while (true)
        {
            if (json.TokenType != JsonTokenType.String
                || (nonEmpty && json.ValueTextEquals(""u8))
                || !json.Read())
            {
                return false;
            }

            if (json.TokenType == JsonTokenType.EndArray)
            {
                return true;
            }
        }
    }

    private static bool ValidateCompletionHint(ref Utf8JsonReader json)
    {
        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            if (json.ValueTextEquals("values"u8))
            {
                if (!json.Read() || !ValidateStringArray(ref json, nonEmpty: false))
                {
                    return false;
                }
            }
            else if (json.ValueTextEquals("filePattern"u8))
            {
                if (!json.Read() || json.TokenType != JsonTokenType.String)
                {
                    return false;
                }

                var pattern = json.GetString();

                if (pattern is null || !IsSafeFilePattern(pattern))
                {
                    return false;
                }
            }
            else if (!json.Read() || !SkipValue(ref json))
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsSafeFilePattern(string pattern)
    {
        foreach (var character in pattern)
        {
            if (char.IsControl(character) || character is '(' or ')')
            {
                return false;
            }
        }

        return true;
    }

    private static bool ParseNames(
        ReadOnlySpan<byte> body,
        int offset,
        int length,
        int nodeCount,
        PooledList<NameEntry> names,
        ref Dictionary<int, string>? escapedNames)
    {
        var span = body.Slice(offset, length);
        var json = new Utf8JsonReader(span, new JsonReaderOptions { MaxDepth = 128 });

        if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        var any = false;

        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                return any;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                return false;
            }

            var rawStart = -1;
            var rawLength = 0;
            string? decoded = null;

            if (json.ValueIsEscaped)
            {
                decoded = json.GetString();

                if (decoded is null)
                {
                    return false;
                }
            }
            else
            {
                rawStart = offset + (int)json.TokenStartIndex + 1;
                rawLength = (int)(json.BytesConsumed - json.TokenStartIndex - 3);
            }

            if (!json.Read()
                || json.TokenType != JsonTokenType.Number
                || !json.TryGetInt32(out var index)
                || index < 0
                || index >= nodeCount)
            {
                return false;
            }

            var entryIndex = names.Count;
            names.Add(new NameEntry(rawStart, rawLength, index));

            if (decoded is not null)
            {
                escapedNames ??= new Dictionary<int, string>();
                escapedNames.Add(entryIndex, decoded);
            }

            any = true;
        }

        return false;
    }

    private static bool IsValidCommandId(ref Utf8JsonReader json)
    {
        if (!json.ValueIsEscaped && !json.HasValueSequence)
        {
            var value = json.ValueSpan;

            if (value.IsEmpty)
            {
                return false;
            }

            var segmentStart = true;

            foreach (var c in value)
            {
                if (c == (byte)'.')
                {
                    if (segmentStart)
                    {
                        return false;
                    }

                    segmentStart = true;
                    continue;
                }

                var valid = segmentStart
                    ? (c >= (byte)'a' && c <= (byte)'z') || (c >= (byte)'0' && c <= (byte)'9')
                    : (c >= (byte)'a' && c <= (byte)'z') || (c >= (byte)'0' && c <= (byte)'9') || c == (byte)'-';

                if (!valid)
                {
                    return false;
                }

                segmentStart = false;
            }

            return !segmentStart;
        }

        var text = json.GetString();
        return text is not null && CommandId.TryCreate(text, out _, out _);
    }

    private static bool SkipValue(ref Utf8JsonReader json)
    {
        if (json.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
        {
            return true;
        }

        var depth = 1;

        while (depth > 0)
        {
            if (!json.Read())
            {
                return false;
            }

            if (json.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                depth++;
            }
            else if (json.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
            {
                depth--;
            }
        }

        return true;
    }

    public bool TryLookup(
        int scopeId,
        ImmutableArray<string> parentPath,
        string name,
        out CatalogCommand? command)
    {
        command = null;
        var scope = _scopes[scopeId];
        var byteCount = Encoding.UTF8.GetByteCount(name);
        byte[]? rented = null;
        Span<byte> buffer = byteCount <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));

        try
        {
            var written = Encoding.UTF8.GetBytes(name, buffer);
            var token = buffer[..written];
            var body = _body.Span;

            for (var offset = 0; offset < scope.NameCount; offset++)
            {
                var entryIndex = scope.NameStart + offset;
                var entry = _names[entryIndex];
                bool match;

                if (_escapedNames is not null && _escapedNames.TryGetValue(entryIndex, out var decoded))
                {
                    match = string.Equals(decoded, name, StringComparison.Ordinal);
                }
                else
                {
                    match = body.Slice(entry.NameStart, entry.NameLength).SequenceEqual(token);
                }

                if (!match)
                {
                    continue;
                }

                var node = _nodes[scope.NodeStart + entry.NodeIndex];
                string? lastSource = null;
                var lastSourceStart = -1;
                var lastSourceLength = -1;
                command = CreateCommand(node, parentPath, ref lastSource, ref lastSourceStart, ref lastSourceLength);
                return true;
            }

            return false;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public ImmutableArray<CatalogCommand> MaterializeScope(int scopeId, ImmutableArray<string> parentPath)
    {
        var scope = _scopes[scopeId];
        var builder = ImmutableArray.CreateBuilder<CatalogCommand>(scope.NodeCount);
        string? lastSource = null;
        var lastSourceStart = -1;
        var lastSourceLength = -1;

        for (var offset = 0; offset < scope.NodeCount; offset++)
        {
            var node = _nodes[scope.NodeStart + offset];
            builder.Add(CreateCommand(node, parentPath, ref lastSource, ref lastSourceStart, ref lastSourceLength));
        }

        return builder.MoveToImmutable();
    }

    public bool TryListCompletion(
        string prefix,
        bool includeHidden,
        out ImmutableArray<CompletionItem> items)
    {
        var scope = _scopes[0];
        var builder = ImmutableArray.CreateBuilder<CompletionItem>(scope.NodeCount);
        string? lastSource = null;
        var lastSourceStart = -1;
        var lastSourceLength = -1;

        for (var offset = 0; offset < scope.NodeCount; offset++)
        {
            var node = _nodes[scope.NodeStart + offset];
            var listing = ReadListing(_body.Span.Slice(node.DescriptorStart, node.DescriptorLength));

            if (listing.Visibility == CommandVisibility.Hidden && !includeHidden)
            {
                continue;
            }

            string name;

            if (node.Shadowed)
            {
                var source = ReadSource(node, ref lastSource, ref lastSourceStart, ref lastSourceLength);
                name = source + ":" + listing.Name;
            }
            else
            {
                name = listing.Name;
            }

            if (!name.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            builder.Add(CompletionEngine.CommandItem(
                name,
                listing.Summary,
                listing.DeprecationMessage,
                listing.Visibility,
                node.Shadowed));
        }

        items = builder.Count == builder.Capacity
            ? builder.MoveToImmutable()
            : builder.ToImmutable();
        return true;
    }

    private string ReadSource(
        NodeInfo node,
        ref string? lastSource,
        ref int lastSourceStart,
        ref int lastSourceLength)
    {
        string source;

        if (lastSource is not null
            && node.SourceStart == lastSourceStart
            && node.SourceLength == lastSourceLength)
        {
            source = lastSource;
        }
        else
        {
            source = ReadStringToken(_body.Span.Slice(node.SourceStart, node.SourceLength));
            lastSource = source;
            lastSourceStart = node.SourceStart;
            lastSourceLength = node.SourceLength;
        }

        return source;
    }

    private CatalogCommand CreateCommand(
        NodeInfo node,
        ImmutableArray<string> parentPath,
        ref string? lastSource,
        ref int lastSourceStart,
        ref int lastSourceLength)
    {
        var source = ReadSource(node, ref lastSource, ref lastSourceStart, ref lastSourceLength);
        var descriptorSpan = _body.Span.Slice(node.DescriptorStart, node.DescriptorLength);
        var descriptor = ReadMinimalDescriptor(descriptorSpan);
        var path = parentPath.Add(node.Shadowed ? source + ":" + descriptor.Name : descriptor.Name);

        return new CatalogCommand(
            descriptor,
            path,
            source,
            node.Shadowed,
            new SnapshotCatalogNode(
                this,
                node.DescriptorStart,
                node.DescriptorLength,
                node.ChildScope));
    }

    private static string ReadStringToken(ReadOnlySpan<byte> token)
    {
        var json = new Utf8JsonReader(token);

        if (!json.Read() || json.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected a completion string.");
        }

        return json.GetString() ?? throw new JsonException("Expected a completion string.");
    }

    private static CommandDescriptor ReadMinimalDescriptor(ReadOnlySpan<byte> span)
    {
        var json = new Utf8JsonReader(span);
        var id = string.Empty;
        var name = string.Empty;
        string? summary = null;
        string? deprecation = null;
        var visibility = CommandVisibility.Normal;

        if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected a completion descriptor.");
        }

        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected a completion descriptor.");
            }

            if (json.ValueTextEquals("id"u8))
            {
                _ = json.Read();
                id = json.GetString() ?? string.Empty;
            }
            else if (json.ValueTextEquals("name"u8))
            {
                _ = json.Read();
                name = json.GetString() ?? string.Empty;
            }
            else if (json.ValueTextEquals("summary"u8))
            {
                _ = json.Read();
                summary = json.TokenType == JsonTokenType.String ? json.GetString() : null;
            }
            else if (json.ValueTextEquals("deprecationMessage"u8))
            {
                _ = json.Read();
                deprecation = json.TokenType == JsonTokenType.String ? json.GetString() : null;
            }
            else if (json.ValueTextEquals("visibility"u8))
            {
                _ = json.Read();
                visibility = (CommandVisibility)json.GetInt32();
            }
            else
            {
                _ = json.Read();
                _ = SkipValue(ref json);
            }
        }

        return new CommandDescriptor
        {
            Id = new CommandId(id),
            Name = name,
            Summary = summary,
            Visibility = visibility,
            DeprecationMessage = deprecation,
        };
    }

    private readonly record struct ListingDescriptor(
        string Name,
        string? Summary,
        string? DeprecationMessage,
        CommandVisibility Visibility);

    private static ListingDescriptor ReadListing(ReadOnlySpan<byte> span)
    {
        var json = new Utf8JsonReader(span);
        var name = string.Empty;
        string? summary = null;
        string? deprecation = null;
        var visibility = CommandVisibility.Normal;

        if (!json.Read() || json.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected a completion descriptor.");
        }

        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (json.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected a completion descriptor.");
            }

            if (json.ValueTextEquals("name"u8))
            {
                _ = json.Read();
                name = json.GetString() ?? string.Empty;
            }
            else if (json.ValueTextEquals("summary"u8))
            {
                _ = json.Read();
                summary = json.TokenType == JsonTokenType.String ? json.GetString() : null;
            }
            else if (json.ValueTextEquals("deprecationMessage"u8))
            {
                _ = json.Read();
                deprecation = json.TokenType == JsonTokenType.String ? json.GetString() : null;
            }
            else if (json.ValueTextEquals("visibility"u8))
            {
                _ = json.Read();
                visibility = (CommandVisibility)json.GetInt32();
            }
            else
            {
                _ = json.Read();
                _ = SkipValue(ref json);
            }
        }

        return new ListingDescriptor(name, summary, deprecation, visibility);
    }

    private readonly record struct ScopeSlice(int Start, int Length, int ScopeId, int Depth);

    private readonly record struct NodeInfo(
        int DescriptorStart,
        int DescriptorLength,
        int SourceStart,
        int SourceLength,
        int ChildScope,
        bool Shadowed);

    private readonly record struct NameEntry(int NameStart, int NameLength, int NodeIndex);

    private readonly record struct ScopeInfo(int NodeStart, int NodeCount, int NameStart, int NameCount);

    private sealed class SnapshotCatalogNode : LazyCatalogCommand
    {
        private readonly CompletionSnapshotReader _owner;
        private readonly int _descriptorStart;
        private readonly int _descriptorLength;
        private readonly int _childScope;
        private CommandDescriptor? _full;
        private ImmutableArray<CatalogCommand> _materializedChildren;
        private bool _childrenMaterialized;

        public SnapshotCatalogNode(
            CompletionSnapshotReader owner,
            int descriptorStart,
            int descriptorLength,
            int childScope)
        {
            _owner = owner;
            _descriptorStart = descriptorStart;
            _descriptorLength = descriptorLength;
            _childScope = childScope;
        }

        public override bool HasChildren(CatalogCommand command) => _childScope >= 0;

        public override bool TryGetChild(CatalogCommand command, string name, out CatalogCommand? child)
        {
            if (_childScope >= 0)
            {
                return _owner.TryLookup(_childScope, command.Path, name, out child);
            }

            child = null;
            return false;
        }

        public override ImmutableArray<CatalogCommand> GetChildren(CatalogCommand command)
        {
            if (!_childrenMaterialized)
            {
                _materializedChildren = _childScope >= 0
                    ? _owner.MaterializeScope(_childScope, command.Path)
                    : [];
                _childrenMaterialized = true;
            }

            return _materializedChildren;
        }

        public override CommandDescriptor GetFullDescriptor(CatalogCommand command)
        {
            if (_full is null)
            {
                var span = _owner._body.Span.Slice(_descriptorStart, _descriptorLength);
                var full = JsonSerializer.Deserialize(
                    span, CompletionSnapshotJson.Default.CommandDescriptor)
                    ?? throw new JsonException("Expected a completion descriptor.");

                if (!full.Id.Equals(command.Descriptor.Id)
                    || !string.Equals(full.Name, command.Descriptor.Name, StringComparison.Ordinal)
                    || !full.Subcommands.IsEmpty
                    || !CompletionSnapshot.ValidOptions(full.Options)
                    || !CompletionSnapshot.ValidArguments(full.Arguments))
                {
                    throw new JsonException("Expected a completion descriptor.");
                }

                _full = full;
            }

            return _full;
        }
    }
}

internal sealed class SnapshotCatalogRoots(CompletionSnapshotReader reader) : LazyCatalogRoots
{
    private ImmutableArray<CatalogCommand> _roots;
    private bool _materialized;

    public override ImmutableArray<CatalogCommand> GetRoots()
    {
        if (!_materialized)
        {
            _roots = reader.MaterializeScope(0, []);
            _materialized = true;
        }

        return _roots;
    }

    public override bool TryGetRoot(string name, out CatalogCommand? command)
        => reader.TryLookup(0, [], name, out command);

    public override bool TryListCompletion(
        string prefix,
        bool includeHidden,
        out ImmutableArray<CompletionItem> items)
        => reader.TryListCompletion(prefix, includeHidden, out items);
}
