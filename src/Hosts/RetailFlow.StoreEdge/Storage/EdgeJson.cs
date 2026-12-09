using System.Text.Json;
using System.Text.Json.Serialization;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.StoreEdge.Storage;

/// <summary>
/// How aggregates are stored as documents in the Edge's SQLite. Enums as names: a stored
/// document must survive an enum being reordered in a later release of the Edge.
/// </summary>
internal static class EdgeJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(), new BusinessDateConverter() },
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)
        ?? throw new InvalidOperationException($"Stored {typeof(T).Name} is empty.");
}

/// <summary>BusinessDate has no public constructor - on purpose - so it travels as its date.</summary>
internal sealed class BusinessDateConverter : JsonConverter<BusinessDate>
{
    public override BusinessDate Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        BusinessDate.From(DateOnly.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture));

    public override void Write(Utf8JsonWriter writer, BusinessDate value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }
}

/// <summary>Someone else saved the document since it was read: reload and redo, never overwrite.</summary>
internal sealed class EdgeConcurrencyException(string what) : Exception($"{what} changed since it was read.");
