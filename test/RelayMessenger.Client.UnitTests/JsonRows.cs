using System.Text;
using System.Text.Json;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;

namespace RelayMessenger.Client.UnitTests;

/// <summary>js/rows.js for tests: what a storage holds as JSON, as <see cref="SavedRows"/>, by the field list of its reader.</summary>
internal sealed class JsonRows(IStorageInterop storage) : ISavedRows
{
    public async Task<SavedRows?> ReadAsync(string key, string fields)
        => await storage.GetItemAsync(key) is { Length: > 0 } json ? Of(json, fields) : null;

    public static SavedRows Of(string json, string fields)
    {
        var numbers = new List<double>();
        var text = new StringBuilder();
        using var saved = JsonDocument.Parse(json);
        using var order = JsonDocument.Parse(fields);
        Row(saved.RootElement, order.RootElement);
        return new SavedRows([.. numbers], text.ToString());

        void Row(JsonElement o, JsonElement row)
        {
            foreach (var field in row.EnumerateArray())
            {
                var value = o.TryGetProperty(field[1].GetString()!, out var v) && v.ValueKind != JsonValueKind.Null ? v : (JsonElement?)null;
                switch (field[0].GetString())
                {
                    case "n": numbers.Add(value?.GetDouble() ?? double.NaN); break;
                    case "f": numbers.Add(value?.GetBoolean() == true ? 1 : 0); break;
                    case "t": Text(value); break;
                    case "s": numbers.Add(value?.GetArrayLength() ?? -1); foreach (var x in Items(value)) Text(x); break;
                    case "a": numbers.Add(value?.GetArrayLength() ?? -1); foreach (var x in Items(value)) Row(x, field[2]); break;
                    default: throw new ArgumentException($"No such kind of field: {field}");
                }
            }
        }

        void Text(JsonElement? value)
        {
            var s = value?.GetString();
            numbers.Add(s?.Length ?? -1);
            text.Append(s);
        }

        static IEnumerable<JsonElement> Items(JsonElement? array) => array is { } a ? a.EnumerateArray() : [];
    }
}
