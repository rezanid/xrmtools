using System.Net;
using System.Net.Http.Headers;
using BenchmarkDotNet.Attributes;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;

namespace XrmTools.Cli.Benchmarks;

public enum RelayScenario
{
    SmallGet,
    Download8MiB,
    Upload8MiB,
    MultipartBatch
}

[MemoryDiagnoser]
public class RelayBenchmarks
{
    private const string Accounts = DataverseWebApi.ApiRoot + "accounts";
    private const int LargeSize = 8 * 1024 * 1024;
    private static readonly EnvironmentProfile Profile = new("Bench", new Uri("https://contoso.crm.dynamics.com"));
    private static readonly byte[] SmallResponse = "sample response"u8.ToArray();

    private BackendHarness? backend;
    private HttpClient? directHttp;
    private DataverseWebApi direct = null!;
    private HttpMethod method = null!;
    private string path = "";
    private byte[]? body;
    private string? contentType;
    private byte[] response = SmallResponse;
    private string? responseContentType;
    private int responseStatus = 200;

    [ParamsAllValues]
    public RelayScenario Scenario { get; set; }

    [GlobalSetup]
    public async Task SetupAsync()
    {
        method = HttpMethod.Get;
        path = Accounts;
        switch (Scenario)
        {
            case RelayScenario.Download8MiB:
                response = new byte[LargeSize];
                break;
            case RelayScenario.Upload8MiB:
                method = HttpMethod.Patch;
                path += "(sample)";
                body = new byte[LargeSize];
                contentType = "application/octet-stream";
                break;
            case RelayScenario.MultipartBatch:
                method = HttpMethod.Post;
                path = DataverseWebApi.ApiRoot + "$batch";
                using (var read = new HttpRequestMessage(HttpMethod.Get, Accounts))
                using (var batch = new DataverseBatchContent(Profile, [new DataverseBatchOperation(read)]))
                {
                    contentType = batch.Headers.ContentType!.ToString();
                    body = await batch.ReadAsByteArrayAsync();
                }
                responseContentType = "multipart/mixed; boundary=sample";
                response = "--sample\r\nContent-Type: application/http\r\n\r\nHTTP/1.1 204 No Content\r\n\r\n\r\n--sample--\r\n"u8.ToArray();
                break;
        }

        Console.WriteLine(BackendHarness.RestrictedPipesAvailable.Value
            ? "Body pipes use production current-user restrictions."
            : "Body pipes use test-only default permissions because this session denied access to a restricted pipe.");
        directHttp = new HttpClient(new StubDataverseHandler(RespondAsync));
        direct = new DataverseWebApi(directHttp, new BackendAuthentication());
        backend = await BackendHarness.CreateAsync(Profile, RespondAsync, CancellationToken.None);
        await RelayAsync();
    }

    [Benchmark(Baseline = true)]
    public async Task DirectAsync()
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType!);
        }
        using var result = await direct.SendAsync(Profile, request, CancellationToken.None);
        if ((int)result.StatusCode != responseStatus)
            throw new InvalidOperationException("Unexpected direct HTTP status.");
        await using var resultBody = await result.Content.ReadAsStreamAsync();
        await resultBody.CopyToAsync(Stream.Null);
    }

    [Benchmark]
    public async Task RelayAsync()
    {
        using var upload = body is null ? null : new MemoryStream(body, writable: false);
        if (await backend!.TransferAsync(method, path, upload, Stream.Null, contentType) != responseStatus)
            throw new InvalidOperationException("Unexpected backend HTTP status.");
    }

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        try
        {
            if (backend is not null)
                await backend.DisposeAsync();
        }
        finally { directHttp?.Dispose(); }
    }

    private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Content is not null)
            await request.Content.CopyToAsync(Stream.Null, token);

        var content = new StreamContent(new MemoryStream(response, writable: false));
        if (responseContentType is not null)
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(responseContentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}
