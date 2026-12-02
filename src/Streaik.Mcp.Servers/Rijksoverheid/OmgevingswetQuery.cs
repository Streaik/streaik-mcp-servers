namespace Streaik.Mcp.Servers.Rijksoverheid;

/// <summary>OpenAPI form encoding: filter arrays are CSV, expand arrays use repeated parameters.</summary>
public sealed class OmgevingswetQuery
{
    private readonly List<KeyValuePair<string, string>> values = [];

    public OmgevingswetQuery Add(string name, string? value)
    {
        if (value is not null) values.Add(new(name, value));
        return this;
    }

    public OmgevingswetQuery Add(string name, int value) => Add(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public OmgevingswetQuery Add(string name, bool? value) => Add(name, value?.ToString().ToLowerInvariant());

    public OmgevingswetQuery Add(string name, IEnumerable<string>? items, bool explode = false)
    {
        if (items is null) return this;
        var array = items.ToArray();
        if (array.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException($"{name} cannot contain empty values.");
        if (explode)
            foreach (var item in array) Add(name, item);
        else if (array.Length > 0) Add(name, string.Join(',', array));
        return this;
    }

    public static OmgevingswetQuery Page(int page, int pageSize, bool information = false)
    {
        if (page < 0) throw new ArgumentOutOfRangeException(nameof(page), "Page numbering starts at zero.");
        if (information ? pageSize is < 1 or > 200 : pageSize is not (10 or 20 or 50 or 100))
            throw new ArgumentOutOfRangeException(nameof(pageSize), information ? "Size must be 1–200." : "Page size must be 10, 20, 50 or 100.");
        return new OmgevingswetQuery().Add("page", page).Add(information ? "size" : "pageSize", pageSize);
    }

    public override string ToString() => values.Count == 0 ? "" : "?" + string.Join('&', values.Select(pair =>
        $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
}
