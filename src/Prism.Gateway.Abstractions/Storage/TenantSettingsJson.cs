using System.Text.Json;

namespace Prism.Gateway.Storage;

/// <summary>How tenant settings are serialised for storage and export: snake-case keys, references to secrets only.</summary>
public static class TenantSettingsJson
{
    /// <summary>The serialiser options.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        Converters = { new ModelRefJsonConverter(), new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    /// <summary>The format stored settings are written in.</summary>
    public const int FormatVersion = 1;
}

/// <summary>Writes a <see cref="ModelRef"/> as its text form.</summary>
public sealed class ModelRefJsonConverter : System.Text.Json.Serialization.JsonConverter<ModelRef>
{
    /// <inheritdoc />
    public override ModelRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => ModelRef.Parse(reader.GetString()!);

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ModelRef value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString());
    }

    /// <inheritdoc />
    public override ModelRef ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => ModelRef.Parse(reader.GetString()!);

    /// <inheritdoc />
    public override void WriteAsPropertyName(Utf8JsonWriter writer, ModelRef value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePropertyName(value.ToString());
    }
}
