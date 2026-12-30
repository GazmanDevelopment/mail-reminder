using System.Globalization;
using System.Text.Json;

namespace MailReminder.Infrastructure.Ollama;

/// <summary>Strict parser for the model's JSON. Anything off-schema throws <see cref="ExtractionParseException"/>.</summary>
public static class ExtractionParser
{
    public const int MaxItems = 4;   // four quarterly instalments, or any email with up to four dates

    public static IReadOnlyList<ExtractedItem> Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new ExtractionParseException("The reply is not valid JSON.", ex); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new ExtractionParseException("The reply has no 'items' array.");
            if (items.GetArrayLength() > MaxItems)
                throw new ExtractionParseException($"The reply has more than {MaxItems} items.");

            var result = new List<ExtractedItem>();
            var index = 0;
            foreach (var el in items.EnumerateArray())
                result.Add(ParseItem(el, index++));
            return result;
        }
    }

    private static ExtractedItem ParseItem(JsonElement el, int index)
    {
        if (el.ValueKind != JsonValueKind.Object) throw Bad(index, "is not an object");

        var kindText = Str(el, index, "kind");
        var kind = kindText switch
        {
            "bill" => ItemKind.Bill,
            "appointment" => ItemKind.Appointment,
            _ => throw Bad(index, "has an unknown kind"),
        };

        return new ExtractedItem(
            kind, Str(el, index, "title"), Str(el, index, "counterparty"),
            NullableStr(el, index, "due_date"), NullableStr(el, index, "start"), NullableStr(el, index, "end"),
            Bool(el, index, "all_day"), NullableStr(el, index, "location"), NullableDecimal(el, index, "amount"),
            NullableStr(el, index, "reference"), Str(el, index, "source_date_text"),
            Bool(el, index, "invite_spouse"), NullableStr(el, index, "invite_evidence"), Double(el, index, "confidence"));
    }

    private static JsonElement Prop(JsonElement el, int index, string name) =>
        el.TryGetProperty(name, out var p) ? p : throw Bad(index, $"is missing '{name}'");

    private static string Str(JsonElement el, int index, string name)
    {
        var p = Prop(el, index, name);
        return p.ValueKind == JsonValueKind.String ? p.GetString()! : throw Bad(index, $"'{name}' must be a string");
    }

    private static string? NullableStr(JsonElement el, int index, string name)
    {
        var p = Prop(el, index, name);
        return p.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => p.GetString(),
            _ => throw Bad(index, $"'{name}' must be a string or null"),
        };
    }

    private static bool Bool(JsonElement el, int index, string name)
    {
        var p = Prop(el, index, name);
        return p.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Bad(index, $"'{name}' must be true or false"),
        };
    }

    private static decimal? NullableDecimal(JsonElement el, int index, string name)
    {
        var p = Prop(el, index, name);
        if (p.ValueKind == JsonValueKind.Null) return null;
        if (p.ValueKind == JsonValueKind.Number && decimal.TryParse(p.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw Bad(index, $"'{name}' must be a number or null");
    }

    private static double Double(JsonElement el, int index, string name)
    {
        var p = Prop(el, index, name);
        if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d)) return d;
        throw Bad(index, $"'{name}' must be a number");
    }

    private static ExtractionParseException Bad(int index, string what) => new($"Item {index} {what}.");
}
