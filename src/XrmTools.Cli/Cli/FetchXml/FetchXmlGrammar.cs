using System.Globalization;
using Microsoft.Language.Xml;
using static XrmTools.Cli.FetchXml.FetchXmlDocument;

namespace XrmTools.Cli.FetchXml;

internal static class FetchXmlGrammar
{
    private static readonly Dictionary<string, string[]> Children = new(StringComparer.Ordinal)
    {
        ["fetch"] = ["entity"],
        ["entity"] = ["all-attributes", "attribute", "order", "link-entity", "filter"],
        ["link-entity"] = ["all-attributes", "attribute", "order", "link-entity", "filter"],
        ["filter"] = ["condition", "filter", "link-entity"],
        ["condition"] = ["value"],
        ["attribute"] = [],
        ["all-attributes"] = [],
        ["order"] = [],
        ["value"] = [],
    };

    private static readonly Dictionary<string, OperandForm> Operators = CreateOperators();
    private static readonly string[] BooleanValues = ["true", "false"];
    private static readonly string[] FilterLinkTypes = ["any", "not any", "all", "not all"];
    private static readonly string[] JoinLinkTypes = ["inner", "outer", "exists", "in", "matchfirstrowusingcrossapply"];

    internal static IEnumerable<string> GetChildNames(IXmlElementSyntax? parent, IXmlElementSyntax editing)
    {
        if (parent is null)
            return ["fetch"];
        if (!Children.TryGetValue(parent.NameNode.FullName, out var names))
            return [];
        return names.Where(name => name != "entity" || !parent.Elements.Any(child =>
            child.NameNode.FullName == "entity" && child.AsNode.SpanStart != editing.AsNode.SpanStart))
            .Append("param");
    }

    internal static string[] GetAttributeNames(string element) => element switch
    {
        "fetch" => ["aggregate", "aggregatelimit", "count", "datasource", "distinct", "latematerialize", "no-lock",
            "options", "page", "paging-cookie", "returntotalrecordcount", "top", "useraworderby"],
        "entity" or "param" => ["name"],
        "link-entity" => ["name", "from", "to", "alias", "link-type", "intersect"],
        "attribute" => ["name", "alias", "aggregate", "groupby", "distinct", "dategrouping", "usertimezone", "rowaggregate"],
        "order" => ["attribute", "alias", "descending", "entityname"],
        "filter" => ["type", "hint", "isquickfindfields", "overridequickfindrecordlimitenabled", "overridequickfindrecordlimitdisabled"],
        "condition" => ["attribute", "operator", "entityname", "value", "valueof"],
        _ => []
    };

    internal static IEnumerable<string> GetAttributeValues(IXmlElementSyntax element, string attribute) =>
        (element.NameNode.FullName, attribute) switch
        {
            ("link-entity", "link-type") => element.Parent?.NameNode.FullName == "filter" ? FilterLinkTypes : JoinLinkTypes,
            ("condition", "operator") => Operators.Keys,
            (var elementName, _) => GetLiteralValues(elementName, attribute) ?? []
        };

    private static string[]? GetLiteralValues(string element, string attribute) =>
        (element, attribute) switch
        {
            ("fetch", "datasource") => ["retained", "bin"],
            ("fetch", "aggregate" or "distinct" or "latematerialize" or "no-lock" or "returntotalrecordcount" or "useraworderby") => BooleanValues,
            ("link-entity", "intersect") => BooleanValues,
            ("attribute", "aggregate") => ["avg", "count", "countcolumn", "max", "min", "sum"],
            ("attribute", "dategrouping") => ["day", "week", "month", "quarter", "year", "fiscal-period", "fiscal-year"],
            ("attribute", "rowaggregate") => ["CountChildren"],
            ("attribute", "groupby" or "distinct" or "usertimezone") => BooleanValues,
            ("order", "descending") => BooleanValues,
            ("filter", "type") => ["and", "or"],
            ("filter", "hint") => ["union"],
            ("filter", "isquickfindfields" or "overridequickfindrecordlimitenabled" or "overridequickfindrecordlimitdisabled") => BooleanValues,
            _ => null
        };

    internal static void Validate(XmlDocumentSyntax root, List<FetchXmlDiagnostic> diagnostics)
    {
        if (root.RootSyntax is not { NameNode.FullName: "fetch" } fetch)
        {
            AddDiagnostic(diagnostics, root.RootSyntax?.NameNode ?? (SyntaxNode)root.Eof,
                "FX001", "Expected a fetch root element.");
            return;
        }

        var entityCount = fetch.Elements.Count(element => element.NameNode.FullName == "entity");
        if (entityCount > 1 || entityCount == 0 && !HasFragmentParameter(fetch))
            AddDiagnostic(diagnostics, fetch.NameNode, "FX002", "A fetch element requires exactly one entity.");

        var pending = new Stack<IXmlElementSyntax>();
        pending.Push(fetch);
        while (pending.TryPop(out var element))
        {
            var name = element.NameNode.FullName;
            ValidateAttributeValues(element, name, diagnostics);
            switch (name)
            {
                case "entity":
                case "attribute":
                    RequireAttribute(element, "name", diagnostics);
                    break;
                case "link-entity":
                    RequireAttribute(element, "name", diagnostics);
                    ValidateLinkType(element, diagnostics);
                    break;
                case "condition":
                    ValidateCondition(element, diagnostics);
                    break;
                case "order":
                    if (string.IsNullOrWhiteSpace(element.GetAttribute("attribute")?.Value) &&
                        string.IsNullOrWhiteSpace(element.GetAttribute("alias")?.Value))
                        AddDiagnostic(diagnostics, element.NameNode, "FX003", "An order requires an attribute or alias.");
                    break;
            }

            foreach (var child in element.Elements.Reverse())
            {
                var childName = child.NameNode.FullName;
                // Xrm Tools fragment parameters are expanded separately from the query grammar.
                if (childName == "param")
                    continue;
                if (Array.IndexOf(Children[name], childName) >= 0)
                    pending.Push(child);
                else
                    AddDiagnostic(diagnostics, child.NameNode, "FX004", $"Element '{childName}' is not valid inside '{name}'.");
            }
        }
    }

    private static void ValidateAttributeValues(IXmlElementSyntax element, string elementName, List<FetchXmlDiagnostic> diagnostics)
    {
        foreach (var attribute in element.Attributes)
        {
            var value = attribute.Value;
            if (IsValueParameter(value))
                continue;

            var name = attribute.NameNode.FullName;
            string? expected = null;
            if (elementName == "fetch" && name is "top" or "count" or "page" or "aggregatelimit")
            {
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) || number <= 0)
                    expected = "a positive integer";
            }
            else if (GetLiteralValues(elementName, name) is { } allowed)
            {
                if (ReferenceEquals(allowed, BooleanValues))
                {
                    if (!bool.TryParse(value, out _) && value.Trim() is not ("1" or "0"))
                        expected = "a Boolean value (true, false, 1, or 0)";
                }
                else if (Array.IndexOf(allowed, value) < 0)
                    expected = "one of " + string.Join(", ", allowed);
            }

            if (expected is not null)
                AddDiagnostic(diagnostics, attribute.ValueNode, "FX009", $"Attribute '{name}' on '{elementName}' requires {expected}.");
        }
    }

    private static void ValidateLinkType(IXmlElementSyntax element, List<FetchXmlDiagnostic> diagnostics)
    {
        var attribute = element.GetAttribute("link-type");
        var type = attribute?.Value;
        if (IsValueParameter(type))
            return;

        var inFilter = element.Parent?.NameNode.FullName == "filter";
        var valid = inFilter
            ? Array.IndexOf(FilterLinkTypes, type) >= 0
            : type is null || Array.IndexOf(JoinLinkTypes, type) >= 0;
        if (!valid)
        {
            var expected = inFilter ? "any, not any, all, or not all" : "inner, outer, exists, in, or matchfirstrowusingcrossapply";
            AddDiagnostic(diagnostics, attribute?.ValueNode ?? (SyntaxNode)element.NameNode, "FX005", $"Expected link-type {expected}.");
        }
    }

    private static void ValidateCondition(IXmlElementSyntax element, List<FetchXmlDiagnostic> diagnostics)
    {
        RequireAttribute(element, "attribute", diagnostics);
        if (!RequireAttribute(element, "operator", diagnostics))
            return;

        var operation = element.GetAttribute("operator")!;
        if (IsValueParameter(operation.Value))
            return;

        if (!Operators.TryGetValue(operation.Value, out var form))
        {
            AddDiagnostic(diagnostics, operation.ValueNode, "FX006", $"Unknown FetchXML operator '{operation.Value}'.");
            return;
        }

        if (HasFragmentParameter(element))
            return;

        var hasValue = element.GetAttribute("value") is not null;
        var valueOf = element.GetAttribute("valueof");
        var hasColumn = valueOf is not null;
        var hasColumnName = !string.IsNullOrWhiteSpace(valueOf?.Value);
        var values = element.Elements.Count(child => child.NameNode.FullName == "value");
        var valid = form switch
        {
            OperandForm.None => !hasValue && !hasColumn && values == 0,
            OperandForm.Value => hasValue && !hasColumn && values == 0,
            OperandForm.Comparison => (hasValue && !hasColumn || !hasValue && hasColumnName) && values == 0,
            OperandForm.Pair => !hasValue && !hasColumn && values == 2,
            OperandForm.List => !hasValue && !hasColumn && values > 0,
            _ => false,
        };
        if (!valid)
        {
            var expected = form switch
            {
                OperandForm.None => "no operand",
                OperandForm.Value => "a value attribute",
                OperandForm.Comparison => "either a value attribute or a non-empty valueof attribute",
                OperandForm.Pair => "exactly two value elements",
                OperandForm.List => "one or more value elements",
                _ => throw new InvalidOperationException(),
            };
            AddDiagnostic(diagnostics, operation.ValueNode, "FX007", $"Operator '{operation.Value}' requires {expected}.");
        }
    }

    private static bool IsValueParameter(string? value) =>
        value is not null && value.StartsWith("{{", StringComparison.Ordinal) && value.EndsWith("}}", StringComparison.Ordinal);

    private static bool HasFragmentParameter(IXmlElementSyntax element) =>
        element.Elements.Any(child => child.NameNode.FullName == "param");

    private static bool RequireAttribute(IXmlElementSyntax element, string name, List<FetchXmlDiagnostic> diagnostics)
    {
        var attribute = element.GetAttribute(name);
        if (!string.IsNullOrWhiteSpace(attribute?.Value))
            return true;

        AddDiagnostic(diagnostics, attribute?.NameNode ?? (SyntaxNode)element.NameNode, "FX008",
            $"Element '{element.NameNode.FullName}' requires a non-empty '{name}' attribute.");
        return false;
    }

    private static Dictionary<string, OperandForm> CreateOperators()
    {
        var operators = new Dictionary<string, OperandForm>(StringComparer.Ordinal);
        Register(OperandForm.None, [
            "null", "not-null", "eq-businessid", "ne-businessid", "eq-userid", "ne-userid", "eq-userlanguage",
            "eq-userteams", "eq-useroruserteams", "eq-useroruserhierarchy", "eq-useroruserhierarchyandteams",
            "yesterday", "today", "tomorrow", "last-seven-days", "next-seven-days",
            "last-week", "this-week", "next-week", "last-month", "this-month", "next-month",
            "last-year", "this-year", "next-year", "last-fiscal-period", "this-fiscal-period", "next-fiscal-period",
            "last-fiscal-year", "this-fiscal-year", "next-fiscal-year",
        ]);
        Register(OperandForm.Comparison, ["eq", "ne", "gt", "ge", "lt", "le"]);
        Register(OperandForm.Value, [
            "neq", "like", "not-like", "begins-with", "not-begin-with", "ends-with", "not-end-with",
            "above", "eq-or-above", "under", "eq-or-under", "not-under",
            "on", "on-or-after", "on-or-before", "in-fiscal-period", "in-fiscal-year",
            "last-x-hours", "last-x-days", "last-x-weeks", "last-x-months", "last-x-years",
            "last-x-fiscal-periods", "last-x-fiscal-years", "next-x-hours", "next-x-days", "next-x-weeks",
            "next-x-months", "next-x-years", "next-x-fiscal-periods", "next-x-fiscal-years",
            "olderthan-x-minutes", "olderthan-x-hours", "olderthan-x-days", "olderthan-x-weeks",
            "olderthan-x-months", "olderthan-x-years",
        ]);
        Register(OperandForm.Pair, ["between", "not-between", "in-fiscal-period-and-year",
            "in-or-after-fiscal-period-and-year", "in-or-before-fiscal-period-and-year"]);
        Register(OperandForm.List, ["in", "not-in", "contain-values", "not-contain-values"]);
        return operators;

        void Register(OperandForm form, string[] names)
        {
            foreach (var name in names)
                operators.Add(name, form);
        }
    }

    internal static string? ExplainOperator(string operation)
    {
        if (!Operators.TryGetValue(operation, out var form)) return null;
        var meaning = operation switch
        {
            "eq" => "Tests whether the operands are equal.",
            "ne" or "neq" => "Tests whether the operands differ.",
            "gt" => "Tests whether the column is greater than the operand.",
            "ge" => "Tests whether the column is greater than or equal to the operand.",
            "lt" => "Tests whether the column is less than the operand.",
            "le" => "Tests whether the column is less than or equal to the operand.",
            "null" => "Tests whether the column has no value.",
            "not-null" => "Tests whether the column has a value.",
            "in" => "Tests whether the column matches any value in the list.",
            "not-in" => "Tests whether the column matches none of the values in the list.",
            "like" => "Matches a text pattern. Use % for any sequence of characters.",
            "not-like" => "Excludes text that matches the pattern.",
            "eq-userid" => "Tests whether the column matches the calling user's ID.",
            "contain-values" => "Tests whether a multi-select choice includes the specified options.",
            "not-contain-values" => "Tests whether a multi-select choice excludes the specified options.",
            _ => null
        };
        var operands = form switch
        {
            OperandForm.None => "Takes no value.",
            OperandForm.Value => "Supply a value attribute.",
            OperandForm.Comparison => "Supply a value attribute or use valueof to compare with another column.",
            OperandForm.Pair => "Supply two <value> elements.",
            OperandForm.List => "Supply one or more <value> elements.",
            _ => null
        };
        return operation + "\n" + (meaning is null ? "" : meaning + "\n") + operands;
    }

    private enum OperandForm { None, Value, Comparison, Pair, List }
}
