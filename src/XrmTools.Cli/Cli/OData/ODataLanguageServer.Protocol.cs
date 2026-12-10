using XrmTools.OData;
using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace XrmTools.Cli;

internal sealed partial class ODataLanguageServer
{
    public sealed record InitializeRequest(ClientCapabilities? Capabilities);
    public sealed record ClientCapabilities(TextDocumentCapabilities? TextDocument, WorkspaceCapabilities? Workspace);
    public sealed record TextDocumentCapabilities(CompletionCapabilities? Completion, DocumentSymbolCapabilities? DocumentSymbol,
        RenameCapabilities? Rename);
    public sealed record CompletionCapabilities(CompletionItemCapabilities? CompletionItem, CompletionListCapabilities? CompletionList);
    public sealed record CompletionItemCapabilities(bool SnippetSupport);
    public sealed record CompletionListCapabilities(string[]? ItemDefaults);
    public sealed record DocumentSymbolCapabilities(bool HierarchicalDocumentSymbolSupport);
    public sealed record RenameCapabilities(bool PrepareSupport);
    public sealed record WorkspaceCapabilities(WorkspaceEditCapabilities? WorkspaceEdit);
    public sealed record WorkspaceEditCapabilities(bool DocumentChanges);

    public sealed record InitializeResult(ServerCapabilities Capabilities, ServerInfo ServerInfo);
    public sealed record ServerInfo(string Name);
    public sealed record ServerCapabilities(string PositionEncoding, TextDocumentSync TextDocumentSync,
        bool DocumentFormattingProvider, OnTypeFormattingOptions DocumentOnTypeFormattingProvider, object RenameProvider,
        bool HoverProvider, TriggerOptions SignatureHelpProvider,
        CodeActionOptions CodeActionProvider, bool FoldingRangeProvider, bool DocumentSymbolProvider, TriggerOptions CompletionProvider);
    public sealed record TextDocumentSync(bool OpenClose, int Change);
    public sealed record RenameOptions(bool PrepareProvider);
    public sealed record TriggerOptions(string[] TriggerCharacters);
    public sealed record OnTypeFormattingOptions(string FirstTriggerCharacter);
    public sealed record CodeActionOptions(string[] CodeActionKinds);

    internal sealed record CompletionList(bool IsIncomplete, CompletionItem[] Items, CompletionDefaults? ItemDefaults = null);
    internal sealed record CompletionDefaults(Range EditRange);
    internal sealed record CompletionItem(string Label, string Detail, int Kind, int InsertTextFormat,
        string FilterText, string[]? CommitCharacters, CompletionData? Data, TextEdit TextEdit);
    internal sealed record CompletionData(string XrmtoolsSymbol);
    public readonly record struct TextEdit(Range Range, string NewText);
    public sealed record HoverResult(Range Range, MarkupContent Contents);
    public sealed record MarkupContent(string Kind, string Value);
    public sealed record SignatureHelpResult(Signature[] Signatures, int ActiveSignature, int ActiveParameter);
    public sealed record Signature(string Label, SignatureParameter[] Parameters, int ActiveParameter);
    public sealed record SignatureParameter(string Label);
    public readonly record struct FoldingRange(int StartLine, int EndLine, string Kind);
    internal sealed record SymbolLocation(string Uri, Range Range);
    internal sealed record SymbolInformation(string Name, int Kind, SymbolLocation Location);
    internal sealed record DocumentSymbol(string Name, string Detail, int Kind, Range Range, Range SelectionRange);
    public sealed record CodeAction(string Title, string Kind, WorkspaceEdit Edit);
    public sealed record WorkspaceEdit(Dictionary<string, TextEdit[]>? Changes = null, DocumentEdit[]? DocumentChanges = null);
    public sealed record DocumentEdit(VersionedDocument TextDocument, TextEdit[] Edits);
    public sealed record PrepareRenameResult(Range Range, string Placeholder);
    internal sealed record DiagnosticsNotification(string Uri, Diagnostic[] Diagnostics, int? Version = null);
    internal sealed record MessageNotification(int Type, string Message);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(InitializeRequest))]
    [JsonSerializable(typeof(InitializeResult))]
    [JsonSerializable(typeof(RenameOptions))]
    [JsonSerializable(typeof(bool))]
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(EnvironmentSelection))]
    [JsonSerializable(typeof(OpenDocument))]
    [JsonSerializable(typeof(ChangeDocument))]
    [JsonSerializable(typeof(DocumentRequest))]
    [JsonSerializable(typeof(FormattingRequest))]
    [JsonSerializable(typeof(OnTypeFormattingRequest))]
    [JsonSerializable(typeof(CompletionRequest))]
    [JsonSerializable(typeof(CompletionList))]
    [JsonSerializable(typeof(CompletionItem[]))]
    [JsonSerializable(typeof(HoverResult))]
    [JsonSerializable(typeof(SignatureHelpResult))]
    [JsonSerializable(typeof(object[]))]
    [JsonSerializable(typeof(SymbolInformation))]
    [JsonSerializable(typeof(DocumentSymbol))]
    [JsonSerializable(typeof(FoldingRange[]))]
    [JsonSerializable(typeof(CodeActionRequest))]
    [JsonSerializable(typeof(CodeAction[]))]
    [JsonSerializable(typeof(RenameRequest))]
    [JsonSerializable(typeof(PrepareRenameResult))]
    [JsonSerializable(typeof(WorkspaceEdit))]
    [JsonSerializable(typeof(TextEdit[]))]
    [JsonSerializable(typeof(DiagnosticsNotification))]
    [JsonSerializable(typeof(MessageNotification))]
    [JsonSerializable(typeof(ODataRunDocument))]
    [JsonSerializable(typeof(ODataStartRun))]
    [JsonSerializable(typeof(ODataRunQuery))]
    [JsonSerializable(typeof(ODataSessionKey))]
    [JsonSerializable(typeof(ODataRunProgress))]
    [JsonSerializable(typeof(ODataRunResponseQuery))]
    [JsonSerializable(typeof(ODataRunResponse))]
    [JsonSerializable(typeof(ODataRunExport))]
    [JsonSerializable(typeof(ODataRunCompleteReference))]
    [JsonSerializable(typeof(ODataRunInspect))]
    [JsonSerializable(typeof(ODataInspectionPreview))]
    [JsonSerializable(typeof(ODataCompletionItem[]))]
    [JsonSerializable(typeof(ODataDiagnostic[]))]
    [JsonSerializable(typeof(ODataExplorerDrop))]
    [JsonSerializable(typeof(ODataExplorerDropEdit[]))]
    [JsonSerializable(typeof(int))]
    // StreamJsonRpc uses these contracts for error responses and $/cancelRequest.
    [JsonSerializable(typeof(CommonErrorData))]
    [JsonSerializable(typeof(RequestId))]
    internal sealed partial class ProtocolJson : JsonSerializerContext;

    private sealed class LspFormatter : SystemTextJsonFormatter, IJsonRpcMessageTextFormatter
    {
        JsonRpcMessage IJsonRpcMessageFormatter.Deserialize(ReadOnlySequence<byte> content) => DeserializeMessage(content, Encoding);

        JsonRpcMessage IJsonRpcMessageTextFormatter.Deserialize(ReadOnlySequence<byte> content, Encoding encoding) =>
            DeserializeMessage(content, encoding);

        private JsonRpcMessage DeserializeMessage(ReadOnlySequence<byte> content, Encoding encoding)
        {
            try
            {
                return Deserialize(content, encoding);
            }
            catch (InvalidOperationException) when (encoding.CodePage == Encoding.UTF8.CodePage)
            {
                // The old formatter accepted explicit null params on parameterless messages.
                // StreamJsonRpc's UTF-8 formatter expects an object, an array, or an omitted member.
                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String ||
                    !root.TryGetProperty("params", out var args) || args.ValueKind != JsonValueKind.Null)
                    throw;

                var bytes = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(bytes))
                {
                    writer.WriteStartObject();
                    foreach (var property in root.EnumerateObject())
                        if (!property.NameEquals("params")) property.WriteTo(writer);
                    writer.WriteEndObject();
                }
                return Deserialize(new ReadOnlySequence<byte>(bytes.WrittenMemory), encoding);
            }
        }
    }
}
