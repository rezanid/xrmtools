#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.BraceCompletion;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using System.ComponentModel.Composition;

[Export(typeof(IBraceCompletionContextProvider))]
[ContentType(FetchXmlLspContentType.Name)]
[BracePair('"', '"', SupportsAutoSurround = false)]
[BracePair('\'', '\'', SupportsAutoSurround = false)]
internal sealed class FetchXmlQuoteCompletion : IBraceCompletionContextProvider
{
    public bool TryCreateContext(ITextView textView, SnapshotPoint openingPoint, char openingBrace,
        char closingBrace, out IBraceCompletionContext? context)
    {
        context = null;
        var snapshot = openingPoint.Snapshot;
        var position = openingPoint.Position;
        var previous = position;
        while (previous > 0 && char.IsWhiteSpace(snapshot[previous - 1]))
            previous--;
        if (previous == 0 || snapshot[previous - 1] != '=' ||
            FetchXmlAttributeQuotes.FindAttribute(snapshot.GetText(), previous) is not { } attribute)
            return false;

        var value = attribute.ValueNode;
        if (value.StartQuoteToken.Width > 0 &&
            (value.StartQuoteToken.SpanStart != position || value.EndQuoteToken.Width > 0))
            return false;

        context = AttributeQuotes.Instance;
        return true;
    }

    private sealed class AttributeQuotes : IBraceCompletionContext
    {
        internal static readonly AttributeQuotes Instance = new();

        public void Start(IBraceCompletionSession session) { }
        public void Finish(IBraceCompletionSession session) { }
        public void OnReturn(IBraceCompletionSession session) { }
        public bool AllowOverType(IBraceCompletionSession session) => true;
    }
}
