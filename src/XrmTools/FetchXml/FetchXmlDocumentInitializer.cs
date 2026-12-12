#nullable enable
namespace XrmTools.FetchXml;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using System;
using System.ComponentModel.Composition;
using XrmTools.FetchXml.Margin;
using XrmTools.Options;

[Export(typeof(IWpfTextViewCreationListener))]
[ContentType(FetchXmlLspContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class FetchXmlDocumentInitializer : IWpfTextViewCreationListener
{
    private static readonly object SubscriptionKey = new();

    [Import] private ITextDocumentFactoryService DocumentFactory { get; set; } = null!;

    public void TextViewCreated(IWpfTextView textView)
    {
        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var buffer = textView.TextBuffer;
            if (textView.IsClosed || buffer.Properties.ContainsProperty(SubscriptionKey)) return;
            buffer.Properties.AddProperty(SubscriptionKey, true);

            if (DocumentFactory.TryGetTextDocument(buffer, out var document))
            {
                Attach(textView, document);
                return;
            }

            DocumentFactory.TextDocumentCreated += DocumentCreated;
            textView.Closed += ViewClosed;

            void DocumentCreated(object sender, TextDocumentEventArgs e)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (e.TextDocument.TextBuffer != buffer) return;
                DocumentFactory.TextDocumentCreated -= DocumentCreated;
                textView.Closed -= ViewClosed;
                Attach(textView, e.TextDocument);
            }

            void ViewClosed(object sender, EventArgs e)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                DocumentFactory.TextDocumentCreated -= DocumentCreated;
                textView.Closed -= ViewClosed;
                buffer.Properties.RemoveProperty(SubscriptionKey);
            }
        }).FireAndForget();
    }

    private void Attach(IWpfTextView view, ITextDocument document)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var buffer = view.TextBuffer;
        document.FileActionOccurred += FileActionOccurred;
        DocumentFactory.TextDocumentDisposed += DocumentDisposed;

        void FileActionOccurred(object sender, TextDocumentFileActionEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!e.FileActionType.HasFlag(FileActionTypes.ContentSavedToDisk)) return;

            var options = FetchXmlOptions.Instance;
            if (options.EnableFetchXmlPreviewWindow && options.FetchXmlExecution == FetchXmlExecutionMode.OnSave &&
                view.Properties.TryGetProperty(typeof(BrowserMargin), out BrowserMargin margin))
                margin.TriggerFetch(immediate: true);
        }

        void DocumentDisposed(object sender, TextDocumentEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.TextDocument != document) return;

            document.FileActionOccurred -= FileActionOccurred;
            DocumentFactory.TextDocumentDisposed -= DocumentDisposed;
            buffer.Properties.RemoveProperty(SubscriptionKey);
        }
    }
}
