#nullable enable
namespace XrmTools.FetchXml;

using System;
using System.Linq;
using System.Windows;
using XrmTools.DataverseExplorer.Models;

internal sealed record FetchXmlJoin(string Table, string From, string To);

internal sealed record FetchXmlExplorerDragItem(
    string Table, string? Column = null, string? PrimaryColumn = null, FetchXmlJoin? Join = null)
{
    internal const string Format = "XrmTools.DataverseExplorer.FetchXml";

    internal static FetchXmlExplorerDragItem? FromNode(ExplorerNodeBase node) => node switch
    {
        TableNode table when IsLogicalName(table.LogicalName) =>
            new(table.LogicalName, PrimaryColumn: PrimaryColumnFor(table)),
        TableColumnNode { Parent.Parent: TableNode owner } column
            when IsLogicalName(owner.LogicalName) && IsLogicalName(column.LogicalName) =>
            new(owner.LogicalName, Column: column.LogicalName),
        TableRelationshipNode { Parent.Parent: TableNode owner } relationship
            when IsLogicalName(owner.LogicalName) && GetJoin(owner.LogicalName, relationship) is { } join =>
            new(owner.LogicalName, Join: join),
        _ => null,
    };

    internal static string? PrimaryColumnFor(TableNode table) =>
        IsLogicalName(table.PrimaryNameAttribute) ? table.PrimaryNameAttribute :
        IsLogicalName(table.PrimaryIdAttribute) ? table.PrimaryIdAttribute : null;

    internal static bool IsLogicalName(string? name) =>
        name is { Length: > 0 } && name.All(c => char.IsLetterOrDigit(c) || c == '_');

    private static FetchXmlJoin? GetJoin(string owner, TableRelationshipNode relation)
    {
        if (relation.ReferencedEntity is not { } referenced ||
            relation.ReferencedAttribute is not { } primary ||
            relation.ReferencingEntity is not { } referencing ||
            relation.ReferencingAttribute is not { } lookup ||
            !IsLogicalName(referenced) || !IsLogicalName(primary) ||
            !IsLogicalName(referencing) || !IsLogicalName(lookup))
            return null;

        return relation.RelationType switch
        {
            "Many-To-One" when string.Equals(owner, referencing, StringComparison.OrdinalIgnoreCase) =>
                new(referenced, primary, lookup),
            "One-To-Many" when string.Equals(owner, referenced, StringComparison.OrdinalIgnoreCase) =>
                new(referencing, lookup, primary),
            _ => null,
        };
    }

    internal void WriteTo(DataObject data) => data.SetData(Format,
        string.Join("\t", Table, Column, PrimaryColumn, Join?.Table, Join?.From, Join?.To), autoConvert: false);

    internal static FetchXmlExplorerDragItem? Read(IDataObject data)
    {
        if (data.GetData(Format, autoConvert: false) is not string payload) return null;
        var fields = payload.Split('\t');
        if (fields.Length != 6 || !IsLogicalName(fields[0]) ||
            fields.Any(field => field.Length > 0 && !IsLogicalName(field)))
            return null;

        return fields switch
        {
            [var table, "", var primary, "", "", ""] => new(table, PrimaryColumn: primary.Length > 0 ? primary : null),
            [var table, { Length: > 0 } column, "", "", "", ""] => new(table, Column: column),
            [var table, "", "", { Length: > 0 } partner, { Length: > 0 } from, { Length: > 0 } to] =>
                new(table, Join: new(partner, from, to)),
            _ => null,
        };
    }
}
