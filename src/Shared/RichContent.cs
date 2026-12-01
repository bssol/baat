using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Baat.Shared;

// A small document model keeps clipboard HTML out of the database and renderer.
public sealed class RichDocument
{
    public int Version { get; set; } = 1;
    public List<RichNode> Nodes { get; set; } = [];
}

public sealed class RichNode
{
    public string? Tag { get; set; }
    public string? Text { get; set; }
    public List<RichNode>? Children { get; set; }
    public Dictionary<string, string>? Styles { get; set; }
    public string? Href { get; set; }
    public int? ColSpan { get; set; }
    public int? RowSpan { get; set; }
}

public static class RichContent
{
    public const int MaxTextLength = 100_000;
    public const int MaxDocumentLength = 1_000_000;
    public const int TableRowLimit = 50;
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Tags = new(StringComparer.Ordinal)
    {
        "p", "div", "span", "br", "strong", "b", "em", "i", "u", "s", "del", "sub", "sup",
        "ul", "ol", "li", "blockquote", "pre", "code", "h1", "h2", "h3", "h4", "h5", "h6",
        "a", "table", "thead", "tbody", "tfoot", "tr", "td", "th"
    };
    private static readonly HashSet<string> StyleNames = new(StringComparer.Ordinal)
    {
        "color", "background-color", "font-weight", "font-style", "font-size", "font-family",
        "text-decoration", "text-align", "white-space", "vertical-align",
        "border-top", "border-right", "border-bottom", "border-left"
    };
    private static readonly Regex StyleValue = new("^[a-zA-Z0-9\\s#(),.%+\\-\"'/]+$", RegexOptions.CultureInvariant);

    public static bool SafeStyle(string name, string value) => value is not null && StyleNames.Contains(name) &&
        value.Length is > 0 and <= 160 && StyleValue.IsMatch(value) &&
        !Regex.IsMatch(value, @"(?:url|expression|var|attr)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool SafeLink(string href) => href.Length <= 2048 &&
        Uri.TryCreate(href, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "mailto";

    public static bool TryRead(string? json, out RichDocument? document, out string? error)
    {
        document = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json)) return true;
        if (json.Length > MaxDocumentLength) { error = "Formatted message is too large."; return false; }
        try
        {
            var parsed = JsonSerializer.Deserialize<RichDocument>(json, JsonOptions);
            var count = 0;
            var rows = 0;
            if (parsed is null || parsed.Version != 1 || parsed.Nodes is null ||
                !Check(parsed.Nodes, 0, ref count, ref rows))
            {
                error = "Invalid formatted message.";
                return false;
            }
            if (rows >= TableRowLimit)
            {
                error = "Paste 50 or more table rows as a file attachment.";
                return false;
            }
            if (PlainText(parsed).Length > MaxTextLength)
            {
                error = "Message is too long.";
                return false;
            }
            document = parsed;
            return true;
        }
        catch (JsonException) { error = "Invalid formatted message."; return false; }
    }

    private static bool Check(IEnumerable<RichNode> nodes, int depth, ref int count, ref int rows)
    {
        if (depth > 40) return false;
        foreach (var node in nodes)
        {
            if (node is null || ++count > 20_000) return false;
            if (node.Tag is null)
            {
                if (node.Text is null || node.Children is not null || node.Styles is not null ||
                    node.Href is not null || node.ColSpan is not null || node.RowSpan is not null) return false;
                continue;
            }
            if (!Tags.Contains(node.Tag) || node.Text is not null) return false;
            if (node.Tag == "tr") rows++;
            if (node.Href is not null && (node.Tag != "a" || !SafeLink(node.Href))) return false;
            if (node.ColSpan is not null && (node.Tag is not ("td" or "th") || node.ColSpan is < 1 or > 1000)) return false;
            if (node.RowSpan is not null && (node.Tag is not ("td" or "th") || node.RowSpan is < 1 or >= TableRowLimit)) return false;
            if (node.Styles is not null && node.Styles.Any(style => !SafeStyle(style.Key, style.Value))) return false;
            if (node.Children is not null && !Check(node.Children, depth + 1, ref count, ref rows)) return false;
        }
        return true;
    }

    public static string PlainText(RichDocument document)
    {
        var text = new StringBuilder();
        void Append(IEnumerable<RichNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.Tag is null) { text.Append(node.Text); continue; }
                if (node.Tag == "br") { text.Append('\n'); continue; }
                if (node.Children is not null) Append(node.Children);
                if (node.Tag is "td" or "th") text.Append('\t');
                if (node.Tag is "p" or "div" or "li" or "tr" or "pre" or "blockquote" or
                    "h1" or "h2" or "h3" or "h4" or "h5" or "h6") text.Append('\n');
            }
        }
        Append(document.Nodes);
        return text.ToString().TrimEnd('\n', '\t');
    }

    public static string Write(RichDocument document) => JsonSerializer.Serialize(document, JsonOptions);
}
