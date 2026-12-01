#nullable enable
namespace XrmTools.Tests.WebApi;

using System;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Moq;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.WebApi;

public sealed class CliWebApiTransportTests
{
    [Fact]
    public async Task SharedWebApiReturnsSignInRequiredToBackgroundCallerWithoutSigningIn()
    {
        var environment = new DataverseEnvironment { Name = "dev", ConnectionString = "https://contoso.crm.dynamics.com" };
        var provider = new Mock<IEnvironmentProvider>(MockBehavior.Strict);
        provider.Setup(p => p.GetActiveEnvironmentAsync(false)).ReturnsAsync(environment);
        var relay = new CliWebApiTransport((_, _, _, _) => throw new CliBackendException("signInRequired", "Sign in first."));
        var service = new WebApiService(new CliDataverseConnection(null!, relay), provider.Object, Mock.Of<ILogger<WebApiService>>());
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("WhoAmI", UriKind.Relative));
        var error = await Assert.ThrowsAsync<CliBackendException>(() => service.SendAsync(request, TestContext.Current.CancellationToken));
        Assert.Equal("signInRequired", error.Code);
        provider.Verify(p => p.GetActiveEnvironmentAsync(false), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelaysBatchBytesAndChecksTerminalStatus(bool failDownload)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var environment = new DataverseEnvironment { Name = "dev", ConnectionString = "https://contoso.crm.dynamics.com" };
        var data = new byte[256 * 1024];
        new Random(1).NextBytes(data);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("$batch", UriKind.Relative))
        {
            Content = new ByteArrayContent(data)
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "multipart/mixed; boundary=batch");

        var relay = new CliWebApiTransport(async (operation, arguments, emit, token) =>
        {
            var fields = JsonSerializer.SerializeToElement(arguments);
            Assert.Equal("http.send", operation);
            Assert.Equal("dev", fields.GetProperty("environment").GetString());
            Assert.Equal("https://contoso.crm.dynamics.com", fields.GetProperty("organizationUrl").GetString());
            Assert.Equal("/api/data/v9.2/$batch", fields.GetProperty("path").GetString());
            Assert.Equal(data.Length, fields.GetProperty("contentLength").GetInt32());
            Assert.Equal("multipart/mixed; boundary=batch", fields.GetProperty("headers").GetProperty("Content-Type")[0].GetString());

            var uploadName = "xrmtools-" + Guid.NewGuid().ToString("N");
            using var upload = new NamedPipeServerStream(uploadName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var uploadControl = emit(JsonSerializer.SerializeToElement(new { kind = "upload", pipe = uploadName }));
            await AwaitConnectionAsync(upload, uploadControl, token);
            using var received = new MemoryStream();
            await upload.CopyToAsync(received, 81920, token);
            await uploadControl;
            Assert.Equal(data, received.ToArray());

            var downloadName = "xrmtools-" + Guid.NewGuid().ToString("N");
            using (var download = new NamedPipeServerStream(downloadName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                var downloadControl = emit(JsonSerializer.SerializeToElement(new
                {
                    kind = "headers",
                    status = 200,
                    pipe = downloadName,
                    headers = new System.Collections.Generic.Dictionary<string, string[]>
                    {
                        ["Content-Type"] = ["multipart/mixed; boundary=result"]
                    }
                }));
                await AwaitConnectionAsync(download, downloadControl, token);
                await downloadControl;
                await download.WriteAsync(data, 0, data.Length, token);
            }
            if (failDownload)
                throw new CliBackendException("transport", "Download failed.");
            return default;
        });

        using var response = await relay.SendAsync(environment, request, timeout.Token);
        Assert.Equal("multipart/mixed", response.Content.Headers.ContentType.MediaType);
        using var stream = await response.Content.ReadAsStreamAsync();
        using var result = new MemoryStream();
        if (failDownload)
            await Assert.ThrowsAsync<CliBackendException>(() => stream.CopyToAsync(result, 81920, timeout.Token));
        else
            await stream.CopyToAsync(result, 81920, timeout.Token);
        Assert.Equal(data, result.ToArray());
    }

    private static async Task AwaitConnectionAsync(NamedPipeServerStream pipe, Task relay, CancellationToken token)
    {
        var connection = pipe.WaitForConnectionAsync(token);
        if (await Task.WhenAny(connection, relay) == relay)
            await relay;
        await connection;
    }

    [Theory]
    [InlineData("https://other.crm.dynamics.com/api/data/v9.2/accounts")]
    [InlineData("https://contoso.crm.dynamics.com/other/accounts")]
    public async Task RejectsRequestsOutsideSelectedWebApi(string url)
    {
        var relay = new CliWebApiTransport((_, _, _, _) => throw new InvalidOperationException("Unexpected backend call."));
        var environment = new DataverseEnvironment { Name = "dev", ConnectionString = "https://contoso.crm.dynamics.com" };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => relay.SendAsync(environment, request, TestContext.Current.CancellationToken));
        Assert.Contains("selected environment", error.Message);
    }
}
