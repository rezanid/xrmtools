using System.Buffers;
using System.Text;
using System.Text.Json;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace XrmTools.Cli;

internal sealed class LspFormatter : SystemTextJsonFormatter, IJsonRpcMessageTextFormatter
{
    JsonRpcMessage IJsonRpcMessageFormatter.Deserialize(ReadOnlySequence<byte> content) => DeserializeMessage(content, Encoding);

    JsonRpcMessage IJsonRpcMessageTextFormatter.Deserialize(ReadOnlySequence<byte> content, Encoding encoding) =>
        DeserializeMessage(content, encoding);

    private JsonRpcMessage DeserializeMessage(ReadOnlySequence<byte> content, Encoding encoding)
    {
        try
        {
            return Deserialize(content, encoding);
        }
        catch (InvalidOperationException) when (encoding.CodePage == Encoding.UTF8.CodePage)
        {
            // The old formatter accepted explicit null params on parameterless messages.
            // StreamJsonRpc's UTF-8 formatter expects an object, an array, or an omitted member.
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("params", out var args) || args.ValueKind != JsonValueKind.Null)
                throw;

            var bytes = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(bytes))
            {
                writer.WriteStartObject();
                foreach (var property in root.EnumerateObject())
                    if (!property.NameEquals("params")) property.WriteTo(writer);
                writer.WriteEndObject();
            }
            return Deserialize(new ReadOnlySequence<byte>(bytes.WrittenMemory), encoding);
        }
    }
}
