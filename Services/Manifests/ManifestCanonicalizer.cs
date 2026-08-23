using System.Buffers;
using System.Text.Json;

namespace CitusManager.Services.Manifests;

public static class ManifestCanonicalizer
{
    public static byte[] Canonicalize(JsonElement root, bool omitSignatureValue = false)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false });
        Write(root, writer, omitSignatureValue, parentName: null, depth: 0);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(JsonElement value, Utf8JsonWriter writer, bool omitSignatureValue, string? parentName, int depth)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    if (omitSignatureValue && depth == 1 && parentName == "signature" && property.Name == "value") continue;
                    writer.WritePropertyName(property.Name);
                    Write(property.Value, writer, omitSignatureValue, property.Name, depth + 1);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) Write(item, writer, omitSignatureValue, parentName, depth + 1);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
