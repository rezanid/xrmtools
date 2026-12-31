#nullable enable
namespace XrmTools.Sql;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;

[Guid("B353797A-587C-4D05-B00E-E82A9CFA6566")]
internal sealed class SqlCodeGenerator : BaseCodeGeneratorWithSiteAsync
{
    internal const string Name = "XrmTools SQL Generator";
    internal const string Description = "Generates C# query methods from Dataverse SQL files.";

    public SqlCodeGenerator() { }

    private const string OutputExtension = ".g.cs";
    protected override string GetDefaultExtension() => OutputExtension;

    protected override async Task<byte[]?> GenerateCodeAsync(string inputFileName, string inputFileContent,
        string defaultNamespace, IVsGeneratorProgress generateProgress, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            SqlCodeGenerationPlan plan;
            if (string.Equals(Path.GetExtension(inputFileName), ".xsql", StringComparison.OrdinalIgnoreCase))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                var services = (IComponentModel?)Package.GetGlobalService(typeof(SComponentModel));
                var editor = services?.GetService<SqlEditor>() ?? throw new InvalidOperationException("The Dataverse SQL planner is unavailable.");
                plan = await editor.PrepareCodeAsync(inputFileContent, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                plan = new(DataverseSqlCompiler.Compile(inputFileContent), []);
            }
            return EncodeGeneratedSource(inputFileName, Render(plan, Path.GetFileNameWithoutExtension(inputFileName), defaultNamespace));
        }
        catch (Exception error) when (error is DataverseSqlException or CliBackendException or InvalidOperationException)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var (line, column) = GetPosition(inputFileContent, error is DataverseSqlException sqlError ? sqlError.Offset : 0);
            generateProgress.GeneratorError(0, 0, error.Message, line, column);
            // Replace old output, so a failed generation cannot leave a callable method for stale SQL.
            return EncodeGeneratedSource(inputFileName, "// Dataverse SQL code generation failed. See the Error List.\n");
        }
    }

    internal static byte[] EncodeGeneratedSource(string inputPath, string source)
    {
        var outputPath = Path.ChangeExtension(Path.GetFullPath(inputPath), OutputExtension);
        var lineEnding = ReadEditorConfig(outputPath) ?? ReadExistingLineEnding(outputPath) ?? "\r\n";
        var normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
        return Encoding.UTF8.GetBytes(lineEnding == "\n" ? normalized : normalized.Replace("\n", lineEnding));
    }

    private static string? ReadEditorConfig(string outputPath)
    {
        var configs = new List<AnalyzerConfig>();
        for (var directory = new FileInfo(outputPath).Directory; directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, ".editorconfig");
            if (ReadOptionalFile(path) is not { } text) continue;
            configs.Add(AnalyzerConfig.Parse(text, path));
        }
        if (configs.Count == 0) return null;
        var options = AnalyzerConfigSet.Create(configs).GetOptionsForSourcePath(outputPath.Replace('\\', '/')).AnalyzerOptions;
        return options.TryGetValue("end_of_line", out var value) ? value.ToLowerInvariant() switch
        {
            "lf" => "\n",
            "crlf" => "\r\n",
            "cr" => "\r",
            _ => null
        } : null;
    }

    private static string? ReadExistingLineEnding(string outputPath)
    {
        if (ReadOptionalFile(outputPath) is not { } existing) return null;
        string? ending = null;
        for (int i = 0; i < existing.Length; i++)
        {
            string current;
            if (existing[i] == '\n') current = "\n";
            else if (existing[i] == '\r')
            {
                current = "\r";
                if (i + 1 < existing.Length && existing[i + 1] == '\n')
                {
                    current = "\r\n";
                    i++;
                }
            }
            else continue;
            if (ending is not null && ending != current) return null;
            ending = current;
        }
        return ending;
    }

    private static string? ReadOptionalFile(string path)
    {
        if (!File.Exists(path)) return null;
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string Render(SqlFetchXmlPlan plan, string queryName, string? targetNamespace) =>
        SqlCodeRenderer.Render(plan, queryName, targetNamespace);

    internal static string Render(SqlCodeGenerationPlan plan, string queryName, string? targetNamespace) =>
        SqlCodeRenderer.Render(plan, queryName, targetNamespace);

    private static (uint Line, uint Column) GetPosition(string text, int offset)
    {
        uint line = 0, column = 0;
        for (var index = 0; index < offset; index++)
        {
            if (text[index] is '\r' or '\n')
            {
                if (text[index] == '\r' || index == 0 || text[index - 1] != '\r') line++;
                column = 0;
            }
            else column++;
        }
        return (line, column);
    }
}
