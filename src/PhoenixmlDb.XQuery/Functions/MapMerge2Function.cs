using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;

namespace PhoenixmlDb.XQuery.Functions;

/// <summary>
/// map:merge($maps as map(*)*, $options as map(*)) as map(*)
/// </summary>
public sealed class MapMerge2Function : XQueryFunction
{
    public override QName Name => new(FunctionNamespaces.Map, "merge");
    public override XdmSequenceType ReturnType => new() { ItemType = ItemType.Map, Occurrence = Occurrence.ExactlyOne };
    public override IReadOnlyList<FunctionParameterDef> Parameters =>
        [new() { Name = new QName(NamespaceId.None, "maps"), Type = new() { ItemType = ItemType.Map, Occurrence = Occurrence.ZeroOrMore } },
         new() { Name = new QName(NamespaceId.None, "options"), Type = new() { ItemType = ItemType.Map, Occurrence = Occurrence.ExactlyOne } }];

    public override ValueTask<object?> InvokeAsync(
        IReadOnlyList<object?> arguments,
        Ast.ExecutionContext context)
    {
        var duplicatesPolicy = "use-first";
        if (arguments.Count > 1)
        {
            if (arguments[1] is null)
                throw new XQueryRuntimeException("XPTY0004",
                    "Second argument to map:merge must be a map, got empty sequence");
            if (arguments[1] is IDictionary<object, object?> opts
                && opts.TryGetValue("duplicates", out var dup) && dup != null)
                duplicatesPolicy = dup.ToString()!;
        }

        if (duplicatesPolicy == "combine")
            return ValueTask.FromResult<object?>(Combine(arguments[0]));

        var result = MapHelper.NewMap();

        void MergeMaps(IDictionary<object, object?> dict)
        {
            foreach (var (key, value) in dict)
            {
                if (result.ContainsKey(key))
                {
                    switch (duplicatesPolicy)
                    {
                        case "use-first": break;
                        case "use-last":
                        case "use-any":
                            MapKeyHelper.RemoveByKey(result, key);
                            result[key] = value;
                            break;
                        case "reject":
                            throw new XQueryRuntimeException("FOJS0003",
                                $"Duplicate key in map:merge with duplicates='reject'");
                    }
                }
                else
                    result[key] = value;
            }
        }

        if (arguments[0] is IDictionary<object, object?> singleMap)
            MergeMaps(singleMap);
        else if (arguments[0] is IEnumerable<object?> maps)
            foreach (var map in maps)
                if (map is IDictionary<object, object?> dict)
                    MergeMaps(dict);

        return ValueTask.FromResult<object?>(result);
    }

    /// <summary>
    /// duplicates="combine": the values of a key are collected once and made one sequence at the
    /// end. A key that comes again takes the later key object and moves to the later position, as
    /// if its entry were removed and added again.
    /// </summary>
    private static OrderedXdmMap Combine(object? maps)
    {
        var entries = new Dictionary<object, CombinedEntry>(XdmMapKeyComparer.Instance);
        // Every key read, in order. Each entry is written at its last position here: removing it
        // from the result map at each duplicate would search the map's list of keys each time.
        var occurrences = new List<CombinedEntry>();

        if (maps is IDictionary<object, object?> singleMap)
            Collect(singleMap);
        else if (maps is IEnumerable<object?> sequence)
            foreach (var map in sequence)
                if (map is IDictionary<object, object?> dict)
                    Collect(dict);

        var result = MapHelper.NewMap();
        for (var i = 0; i < occurrences.Count; i++)
        {
            var entry = occurrences[i];
            if (entry.LastPosition == i)
                result[entry.Key] = entry.Value;
        }
        return result;

        void Collect(IDictionary<object, object?> map)
        {
            foreach (var (key, value) in map)
            {
                if (entries.TryGetValue(key, out var entry))
                {
                    entry.Key = key;
                    entry.Append(value);
                }
                else
                    entries[key] = entry = new CombinedEntry(key, value);
                entry.LastPosition = occurrences.Count;
                occurrences.Add(entry);
            }
        }
    }

    /// <summary>One key of a combined map and its values, in order.</summary>
    private sealed class CombinedEntry(object key, object? value)
    {
        private List<object?>? _items;

        public object Key { get; set; } = key;
        public int LastPosition { get; set; }
        public object? Value => _items is null
            ? value
            : _items.Count switch { 0 => null, 1 => _items[0], _ => _items.ToArray() };

        /// <summary>Adds the items of a sequence, or one item. An array (a List) is one item.</summary>
        public void Append(object? next)
        {
            if (_items is null)
            {
                _items = [];
                AddItems(_items, value);
            }
            AddItems(_items, next);
        }

        private static void AddItems(List<object?> items, object? next)
        {
            if (next is object?[] sequence)
                items.AddRange(sequence);
            else if (next is not null)
                items.Add(next);
        }
    }
}
