namespace XrmTools.Tests.FetchXml;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using Moq;
using XrmTools.Environments;
using XrmTools.FetchXml;
using Xunit;

public class FetchXmlPagingTests
{
    [Fact]
    public async Task EmptyCookieWrapperKeepsTheNextPageAvailableWithoutSendingACookie()
    {
        var requests = new List<XElement>();
        var run = new FetchXmlRun("<fetch><entity name='account'/></fetch>", 500, (xml, _) =>
        {
            requests.Add(XElement.Parse(xml));
            return Task.FromResult(new FetchXmlQueryPage(new JArray(new JObject { ["name"] = "Example" }),
                requests.Count == 1, "<cookie pagenumber='2' pagingcookie='' istracking='False' />"));
        });
        run.Show(1, await run.ReadAsync(1, CancellationToken.None));
        Assert.True(run.HasNext);
        run.Show(2, await run.ReadAsync(2, CancellationToken.None));
        Assert.Equal(2, (int)requests[1].Attribute("page"));
        Assert.Null(requests[1].Attribute("paging-cookie"));
        Assert.False(run.HasNext);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<cookie pagenumber='2' pagingcookie='' istracking='False' />")]
    public void InteractivePagingDoesNotSilentlyFinishAtTheSimplePagingLimit(string cookie)
    {
        var run = new FetchXmlRun("<fetch><entity name='account'/></fetch>", 5000,
            (_, _) => throw new InvalidOperationException("The responses are supplied directly."));
        var rows = new JArray();
        for (int i = 0; i < 5000; i++) rows.Add(new JObject { ["name"] = "Example" });
        var grid = FetchXmlResultSet.Create(new JArray());
        var fullPage = new FetchXmlQueryPage(rows, true, cookie);
        for (int page = 1; page < 10; page++) run.Show(page, (grid, fullPage, 0));
        var error = Assert.Throws<InvalidOperationException>(() =>
            run.Show(10, (grid, fullPage with { More = false }, 0)));
        Assert.Contains("50,000-row simple paging limit", error.Message);
        Assert.Equal(9, run.CurrentPage);
    }

    [Fact]
    public async Task QueryServiceKeepsTheOriginalEnvironmentAndRequestsPagingAnnotations()
    {
        var selected = new DataverseEnvironment { Name = "Dev", ConnectionString = "https://dev.crm.dynamics.com" };
        var environments = new Mock<IEnvironmentProvider>();
        environments.Setup(provider => provider.GetActiveEnvironmentAsync(false)).ReturnsAsync(selected);
        var transport = new Mock<IDataverseConnection>();
        var requests = new List<string>();
        transport.Setup(connection => connection.SendAsync(
                It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), false, It.IsAny<CancellationToken>(), null))
            .Returns(async (DataverseEnvironment environment, HttpRequestMessage request, bool _, CancellationToken ct, string principal) =>
            {
                Assert.Equal("Dev", environment.Name);
                Assert.Equal("https://dev.crm.dynamics.com", environment.Url);
                if (request.Method == HttpMethod.Get)
                {
                    Assert.Contains("EntityDefinitions(LogicalName='account')", request.RequestUri.ToString());
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"EntitySetName\":\"accounts\"}") };
                }

                requests.Add(WebUtility.UrlDecode(await request.Content.ReadAsStringAsync()));
                const string boundary = "fetch-result";
                var result = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"--{boundary}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n\r\n"
                        + "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\n"
                        + "{\"value\":[{\"name\":\"Acme\"}],\"@Microsoft.Dynamics.CRM.morerecords\":true}\r\n"
                        + $"--{boundary}--\r\n", Encoding.UTF8),
                };
                result.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/mixed; boundary={boundary}");
                return result;
            });

        var service = new FetchXmlQueryService(environments.Object, transport.Object);
        var run = await service.StartAsync(new("<fetch count='1'><entity name='account'/></fetch>", "account"), 500, CancellationToken.None);
        run.Show(1, await run.ReadAsync(1, CancellationToken.None));
        selected.Name = "Test";
        selected.ConnectionString = "https://test.crm.dynamics.com";
        Assert.True(run.HasNext);
        Assert.Single((await run.ReadAsync(2, CancellationToken.None)).Rows.Rows);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, request =>
        {
            Assert.Contains("/api/data/v9.2/accounts?fetchXml=", request);
            Assert.Contains("odata.include-annotations", request);
            Assert.Contains("count=\"1\"", request);
        });
        Assert.Contains("page=\"2\"", requests[1]);
        environments.Verify(provider => provider.GetActiveEnvironmentAsync(false), Times.Once);
    }

    [Fact]
    public async Task PagerRefetchesEvictedPagesUsingTheirOriginalCookie()
    {
        var requests = new List<XElement>();
        var run = new FetchXmlRun("<fetch><entity name='account'/></fetch>", 500, (xml, _) =>
        {
            var request = XElement.Parse(xml);
            requests.Add(request);
            int page = (int)request.Attribute("page");
            string cookie = $"<cookie page='{page}' />";
            var wrapper = new XElement("cookie", new XAttribute("pagingcookie", WebUtility.UrlEncode(WebUtility.UrlEncode(cookie))));
            return Task.FromResult(new FetchXmlQueryPage(new JArray(new JObject { ["page"] = page }),
                page != 7, wrapper.ToString()));
        });

        for (int page = 1; page <= 7; page++)
        {
            run.Show(page, await run.ReadAsync(page, CancellationToken.None));
            Assert.Equal(page < 7, run.HasNext);
        }
        Assert.All(requests, request => Assert.Equal(500, (int)request.Attribute("count")));
        Assert.True(run.HasPrevious);
        Assert.Null((await run.ReadAsync(3, CancellationToken.None)).Response);
        Assert.NotNull((await run.ReadAsync(2, CancellationToken.None)).Response);
        Assert.Equal("<cookie page='1' />", (string)requests[7].Attribute("paging-cookie"));
        Assert.Equal(7, run.CurrentPage);
    }

    [Theory]
    [InlineData("Csv")]
    [InlineData("Json")]
    [InlineData("Markdown")]
    public async Task ExportStartsAtPageOneAndIncludesColumnsDiscoveredLater(string formatName)
    {
        var format = (FetchXmlExportFormat)Enum.Parse(typeof(FetchXmlExportFormat), formatName);
        var requests = new List<XElement>();
        var run = new FetchXmlRun("<fetch count='1' page='4' paging-cookie='ignored'><entity name='account'/></fetch>", 500,
            (xml, _) =>
            {
                var request = XElement.Parse(xml);
                requests.Add(request);
                var page = (int)request.Attribute("page");
                return Task.FromResult(page == 1
                    ? new FetchXmlQueryPage(JArray.Parse("[{\"name\":\"Acme\"}]"), true, "<cookie page='1' />")
                    : new FetchXmlQueryPage(JArray.Parse("[{\"status\":1,\"status@OData.Community.Display.V1.FormattedValue\":\"Active\"}]"), false, null));
            });
        var path = Path.GetTempFileName();
        try
        {
            var progress = new List<long>();
            await FetchXmlResultExport.SaveAllAsync(path, format, run, new InlineProgress(progress.Add), CancellationToken.None);
            Assert.Equal(new long[] { 1, 2 }, progress);
            Assert.Equal(1, (int)requests[0].Attribute("page"));
            Assert.Equal(1, (int)requests[0].Attribute("count"));
            Assert.Null(requests[0].Attribute("paging-cookie"));
            Assert.Equal("<cookie page='1' />", (string)requests[1].Attribute("paging-cookie"));
            Assert.Equal(0, run.CurrentPage);

            var output = File.ReadAllText(path);
            switch (format)
            {
                case FetchXmlExportFormat.Csv:
                    Assert.Equal("name,status\r\nAcme,\r\n,Active\r\n", output);
                    break;
                case FetchXmlExportFormat.Json:
                    var records = JArray.Parse(output);
                    Assert.Equal("Acme", (string)records[0]["name"]);
                    Assert.Equal(1, (int)records[1]["status"]);
                    Assert.DoesNotContain("FormattedValue", output);
                    break;
                case FetchXmlExportFormat.Markdown:
                    Assert.Contains("| name | status |", output);
                    Assert.Contains("|  | Active |", output);
                    break;
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ExportCancellationLeavesTheDestinationIntact()
    {
        int requests = 0;
        var run = new FetchXmlRun("<fetch><entity name='account'/></fetch>", 500, (_, _) =>
        {
            requests++;
            return Task.FromResult(new FetchXmlQueryPage(JArray.Parse("[{\"name\":\"Acme\"}]"), true, null));
        });
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "existing");
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FetchXmlResultExport.SaveAllAsync(
                path, FetchXmlExportFormat.Markdown, run, new InlineProgress(_ => cancel.Cancel()), cancel.Token));
            Assert.Equal(1, requests);
            Assert.Equal("existing", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task TopIsPreservedWithoutAddingPagingAttributes()
    {
        XElement request = null;
        var run = new FetchXmlRun("<fetch top='10'><entity name='account'/></fetch>", 500, (xml, _) =>
        {
            request = XElement.Parse(xml);
            return Task.FromResult(new FetchXmlQueryPage(new JArray(), true, null));
        });
        run.Show(1, await run.ReadAsync(1, CancellationToken.None));
        Assert.Equal(10, (int)request.Attribute("top"));
        Assert.Null(request.Attribute("count"));
        Assert.Null(request.Attribute("page"));
        Assert.False(run.HasNext);
    }

    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
