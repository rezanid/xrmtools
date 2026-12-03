#nullable enable
namespace XrmTools.OData;

using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Text.Adornments;
using Newtonsoft.Json.Linq;
using System;
using System.Threading.Tasks;
using XrmTools.CodeCompletion;

internal sealed class ODataCompletionMiddleLayer : ILanguageClientMiddleLayer
{
    public static readonly ODataCompletionMiddleLayer Instance = new();

    public bool CanHandle(string methodName) => methodName == "textDocument/completion";

    public Task HandleNotificationAsync(string methodName, JToken methodParam, Func<JToken, Task> sendNotification)
        => sendNotification(methodParam);

    public async Task<JToken> HandleRequestAsync(string methodName, JToken methodParam, Func<JToken, Task<JToken>> sendRequest)
    {
        var result = await sendRequest(methodParam).ConfigureAwait(false);
        var items = result as JArray ?? (result as JObject)?["items"] as JArray;
        if (items is not null)
            foreach (var item in items)
                if (item is JObject entry && entry["data"] is JObject data &&
                    data["xrmtoolsSymbol"] is JValue { Value: string symbol } && GetIcon(symbol) is { } icon)
                    entry["_vs_icon"] = new JObject
                    {
                        ["ImageId"] = new JObject { ["Guid"] = icon.ImageId.Guid, ["Id"] = icon.ImageId.Id },
                        ["AutomationName"] = symbol == "table" ? "Dataverse table" : icon.AutomationName
                    };
        return result;
    }

    private static ImageElement? GetIcon(string symbol) => symbol switch
    {
        "table" => XrmEntityCompletionFilters.StandardTableIcon,
        "text" => XrmAttributeCompletionFilters.StringColumnIcon,
        "boolean" => XrmAttributeCompletionFilters.BooleanColumnIcon,
        "number" => XrmAttributeCompletionFilters.NumberColumnIcon,
        "dateTime" => XrmAttributeCompletionFilters.DateTimeColumnIcon,
        "lookup" or "navigation" => XrmAttributeCompletionFilters.LookupColumnIcon,
        "column" => XrmAttributeCompletionFilters.MiscColumnIcon,
        _ => null
    };
}
