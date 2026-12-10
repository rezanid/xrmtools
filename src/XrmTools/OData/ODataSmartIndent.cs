#nullable enable
namespace XrmTools.OData;

using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.OptionsExtensionMethods;
using Microsoft.VisualStudio.Utilities;
using System;
using System.ComponentModel.Composition;

[Export(typeof(ISmartIndentProvider))]
[Name(nameof(ODataSmartIndentProvider))]
[ContentType(ODataContentType.Name)]
internal sealed class ODataSmartIndentProvider : ISmartIndentProvider
{
    public ISmartIndent CreateSmartIndent(ITextView textView) => new SmartIndent(textView.Options);

    private sealed class SmartIndent(IEditorOptions options) : ISmartIndent
    {
        public int? GetDesiredIndentation(ITextSnapshotLine line)
        {
            int tabSize = Math.Max(1, options.GetTabSize());
            int indentSize = Math.Max(1, options.GetIndentSize());
            string unit = options.IsConvertTabsToSpacesEnabled()
                ? new string(' ', indentSize)
                : new string('\t', indentSize / tabSize) + new string(' ', indentSize % tabSize);
            string? indent = ODataContinuationIndent.GetIndentation(
                number => line.Snapshot.GetLineFromLineNumber(number).GetText(), line.LineNumber, unit);
            return indent is null ? null : ODataContinuationIndent.Columns(indent, tabSize);
        }

        public void Dispose() { }
    }
}
