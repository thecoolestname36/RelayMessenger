namespace RelayMessenger.Client.Services;

/// <summary>
/// Something saved on the device as JSON, handed over as rows: js/rows.js lets the browser's own parser read the JSON and gives all numbers in one array and all
/// texts in one string. Building the same objects from JSON in .NET took a third of a start on a phone.
/// <para>
/// What a row holds, and in which order, is one list for both sides, which the reader passes along: <c>[kind, name]</c> with <c>n</c> a number,
/// <c>f</c> a flag, <c>t</c> a text, <c>s</c> an array of texts, and <c>["a", name, fields]</c> an array of objects. A number that is missing or null
/// comes as NaN, a text or an array as the length -1.
/// </para>
/// </summary>
public sealed class SavedRows(double[] numbers, string text)
{
    private int _n, _t;

    private double? Next()
    {
        var v = numbers[_n++];
        return double.IsNaN(v) ? null : v;
    }

    public double Number() => Next() ?? 0;
    public uint U32() => (uint)Number();
    public int I32() => (int)Number();
    public long I64() => (long)Number();
    public long? I64OrNull() => (long?)Next();
    public bool Flag() => Number() != 0;

    public string? Text()
    {
        var length = I32();
        if (length < 0) return null;
        var s = length == 0 ? "" : text.Substring(_t, length);
        _t += length;
        return s;
    }

    /// <summary>Base64, as JSON has bytes. Null for none.</summary>
    public byte[]? Bytes() => Text() is { Length: > 0 } s ? Convert.FromBase64String(s) : null;

    public string[]? Texts() => Rows(static r => r.Text() ?? "")?.ToArray();

    /// <summary>An array of objects, each read by <paramref name="row"/>; null when it is missing.</summary>
    public List<T>? Rows<T>(Func<SavedRows, T> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var count = I32();
        if (count < 0) return null;
        var rows = new List<T>(count);
        for (var i = 0; i < count; i++) rows.Add(row(this));
        return rows;
    }
}
