#nullable enable
namespace XrmTools.CodeCompletion;

using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Newtonsoft.Json.Linq;
using System;
using System.Threading.Tasks;
internal sealed class DataverseCompletionMiddleLayer : ILanguageClientMiddleLayer
{
    public static readonly DataverseCompletionMiddleLayer Instance = new();

    public bool CanHandle(string methodName) => methodName == "textDocument/completion";

    public Task HandleNotificationAsync(string methodName, JToken methodParam, Func<JToken, Task> sendNotification)
        => sendNotification(methodParam);

    public async Task<JToken?> HandleRequestAsync(string methodName, JToken methodParam, Func<JToken, Task<JToken?>> sendRequest)
    {
        var result = await sendRequest(methodParam).ConfigureAwait(false);
        var items = result as JArray ?? (result as JObject)?["items"] as JArray;
        if (items is null) return result;

        foreach (var item in items)
        {
            if (item is not JObject entry || entry["data"] is not JObject data ||
                data["xrmtoolsSymbol"] is not JValue { Value: string symbol }) continue;

            var category = $"Dataverse {symbol}";
            if (GetFilter(category) is not { } filter) continue;

            entry["_vs_icon"] = new JObject
            {
                ["ImageId"] = new JObject { ["Guid"] = filter.Image.ImageId.Guid, ["Id"] = filter.Image.ImageId.Id },
                ["AutomationName"] = category
            };

            // Visual Studio adds its built-in filter from kind before the item manager runs.
            // Table suggestions already have a Dataverse category and icon.
            if (symbol is "table" or "standardTable" or "activityTable" or "elasticTable" or "virtualTable")
                entry.Remove("kind");
        }
        return result;
    }

    private static readonly CompletionFilter TableFilter = new("Tables", "T", XrmEntityCompletionFilters.StandardTableIcon);

    internal static CompletionFilter? GetFilter(string? category) => category switch
    {
        "Dataverse table" => TableFilter,
        "Dataverse standardTable" => XrmEntityCompletionFilters.StandardTableFilters[0],
        "Dataverse activityTable" => XrmEntityCompletionFilters.ActivityTableFilters[0],
        "Dataverse elasticTable" => XrmEntityCompletionFilters.ElasticTableFilters[0],
        "Dataverse virtualTable" => XrmEntityCompletionFilters.VirtualTableFilters[0],
        "Dataverse text" => XrmAttributeCompletionFilters.StringColumnFilters[0],
        "Dataverse boolean" => XrmAttributeCompletionFilters.BooleanColumnFilters[0],
        "Dataverse number" => XrmAttributeCompletionFilters.NumberColumnFilters[0],
        "Dataverse dateTime" => XrmAttributeCompletionFilters.DateTimeColumnFilters[0],
        "Dataverse lookup" or "Dataverse navigation" => XrmAttributeCompletionFilters.LookupColumnFilters[0],
        "Dataverse column" => XrmAttributeCompletionFilters.MiscColumnFilters[0],
        _ => null
    };
}
