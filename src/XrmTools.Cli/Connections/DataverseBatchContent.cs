using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace XrmTools.Connections;

public abstract record DataverseBatchItem;

public sealed record DataverseBatchOperation(HttpRequestMessage Request, string? ContentId = null) : DataverseBatchItem;

public sealed record DataverseChangeSet(IReadOnlyList<DataverseBatchOperation> Operations) : DataverseBatchItem;

/// <summary>Writes a Dataverse multipart batch without buffering its operation bodies.</summary>
public sealed class DataverseBatchContent : HttpContent
{
    private readonly string boundary = "batch_" + Guid.NewGuid().ToString("N");
    private readonly Part[] parts;
    private static readonly byte[] CrLf = "\r\n"u8.ToArray();

    public DataverseBatchContent(EnvironmentProfile profile, IReadOnlyList<DataverseBatchItem> items)
    {
        var parts = new List<Part>();
        var count = 0;
        foreach (var item in items)
        {
            if (item is DataverseBatchOperation operation)
                parts.Add(CreateOperation(profile, boundary, operation, inChangeSet: false));
            else if (item is DataverseChangeSet { Operations.Count: > 0 } changes)
            {
                var changeBoundary = "changeset_" + Guid.NewGuid().ToString("N");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                parts.Add(new Part($"--{boundary}\r\nContent-Type: multipart/mixed; boundary={changeBoundary}\r\n\r\n", null));
                for (var index = 0; index < changes.Operations.Count; index++)
                {
                    var change = changes.Operations[index];
                    var id = change.ContentId;
                    if (id is null || id.Length == 0 || !id.All(char.IsAsciiDigit) || !ids.Add(id))
                        throw new ConnectionConfigurationException("Each change-set operation needs a unique numeric content ID.");
                    parts.Add(CreateOperation(profile, changeBoundary, change, inChangeSet: true));
                }
                parts.Add(new Part($"--{changeBoundary}--\r\n\r\n", null));
                count += changes.Operations.Count - 1;
            }
            else
                throw new ConnectionConfigurationException("A batch requires operations or non-empty change sets.");
            if (++count > 1000)
                throw new ConnectionConfigurationException("A Dataverse batch supports at most 1000 operations.");
        }
        if (count == 0)
            throw new ConnectionConfigurationException("A batch requires at least one operation.");

        parts.Add(new Part($"--{boundary}--\r\n", null));
        this.parts = [.. parts];
        Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/mixed; boundary={boundary}");
    }

    private static Part CreateOperation(EnvironmentProfile profile, string boundary, DataverseBatchOperation operation, bool inChangeSet)
    {
        var request = operation.Request;
        var path = request.RequestUri?.OriginalString ?? "";
        var target = DataverseWebApi.ResolveTarget(profile, path);
        if (Uri.UnescapeDataString(target.AbsolutePath).TrimEnd('/') == DataverseWebApi.ApiRoot + "$batch")
            throw new ConnectionConfigurationException("Dataverse does not support nested batches.");
        if (inChangeSet && request.Method is { } method && (method == HttpMethod.Get || method == HttpMethod.Head))
            throw new ConnectionConfigurationException("Read operations belong outside a change set.");
        var text = new StringBuilder($"--{boundary}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n");
        if (inChangeSet)
            text.Append($"Content-ID: {operation.ContentId}\r\n");
        text.Append($"\r\n{request.Method.Method} {target.AbsoluteUri} HTTP/1.1\r\n");
        AppendHeaders(text, request.Headers);
        if (request.Content is not null)
            AppendHeaders(text, request.Content.Headers);
        text.Append("\r\n");
        if (request.Content is null)
            text.Append("\r\n");
        return new Part(text.ToString(), request.Content);
    }

    private static void AppendHeaders(StringBuilder text, HttpHeaders headers)
    {
        foreach (var (name, values) in headers)
        {
            if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                throw new ConnectionConfigurationException("Batch authentication comes from the selected profile.");
            var value = string.Join(", ", values);
            if (value.Contains('\r') || value.Contains('\n'))
                throw new ConnectionConfigurationException("A batch header cannot contain a line break.");
            text.Append($"{name}: {value}\r\n");
        }
    }

    protected override bool TryComputeLength(out long length) { length = 0; return false; }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        foreach (var part in parts)
        {
            await stream.WriteAsync(part.Preamble, cancellationToken).ConfigureAwait(false);
            if (part.Body is not null)
            {
                await part.Body.CopyToAsync(stream, context, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(CrLf, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Operation requests and their bodies remain owned by the caller.
    private sealed record Part(byte[] Preamble, HttpContent? Body)
    {
        public Part(string preamble, HttpContent? body) : this(Encoding.UTF8.GetBytes(preamble), body) { }
    }
}
