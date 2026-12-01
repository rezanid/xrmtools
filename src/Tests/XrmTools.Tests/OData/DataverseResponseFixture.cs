namespace XrmTools.Tests.OData;

using System.Net;
using System.Net.Http;
using System.Text;

internal static class DataverseResponseFixture
{
    public static HttpResponseMessage HttpResponse(int statusCode, string body = "", bool includeTestHeader = false)
    {
        var response = new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (includeTestHeader) response.Headers.Add("X-Test", "value");
        return response;
    }
}
