#nullable enable
namespace XrmTools.OData;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;

internal enum ODataExportTab { Body, Headers, Raw, Assertions }

internal sealed class ODataResponseExport : IDisposable
{
    private readonly ODataStoredBody? stored;
    private readonly byte[]? bytes;
    private readonly string text;
    public string FileName { get; }

    private ODataResponseExport(string fileName, string text, byte[]? bytes = null, ODataStoredBody? stored = null)
    {
        FileName = fileName;
        this.text = text;
        this.bytes = bytes;
        this.stored = stored?.Retain();
    }

    // Called while the coordinator owns the response. A large body stays alive through the save dialog and copy.
    public static ODataResponseExport Capture(ODataExecutionRow row, ODataExportTab tab)
    {
        var response = row.Response!;
        string name = GetFileName(row, tab);
        return tab switch
        {
            ODataExportTab.Headers => new(name, response.Headers),
            ODataExportTab.Raw => new(name, response.Raw),
            ODataExportTab.Assertions => new(name, ODataResponseFormatter.AssertionDetails(response)),
            _ => new(name, response.Body, response.BodyBytes, response.StoredBody)
        };
    }

    internal static string GetFileName(ODataExecutionRow row, ODataExportTab tab) =>
        SafeName(row.Request.RequestName, row.Request.Name, row.Id) + (tab switch
        {
            ODataExportTab.Headers => ".headers.txt",
            ODataExportTab.Raw => ".raw.txt",
            ODataExportTab.Assertions => ".assertions.txt",
            _ => BodyExtension(row.Response!)
        });

    internal static string SafeName(string requestName, string heading, int id)
    {
        string name = string.IsNullOrWhiteSpace(requestName) ? heading : requestName;
        var safe = new StringBuilder(Math.Min(name.Length, 80));
        foreach (char character in name)
        {
            if (safe.Length == 80) break;
            safe.Append(char.IsLetterOrDigit(character) || character is '_' or '-' ? character : '-');
        }
        name = safe.ToString().Trim('-');
        if (name.Length == 0) return $"response-{id + 1}";
        string device = name.ToUpperInvariant();
        return device is "CON" or "PRN" or "AUX" or "NUL" ||
            (device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) ||
                device.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(device[3]))
            ? "request-" + name : name;
    }

    private static string BodyExtension(ODataResponse response)
    {
        var media = response.MediaType?.ToLowerInvariant();
        if (response.IsJson || media?.EndsWith("+json", StringComparison.Ordinal) == true) return ".json";
        if (media?.EndsWith("+xml", StringComparison.Ordinal) == true) return ".xml";
        return media switch
        {
            "application/json" => ".json",
            "application/xml" or "text/xml" => ".xml",
            "text/csv" => ".csv",
            "text/html" => ".html",
            "application/pdf" => ".pdf",
            "application/zip" => ".zip",
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            null => ".txt",
            _ => media.StartsWith("text/", StringComparison.Ordinal) ? ".txt" : ".bin"
        };
    }

    public static Task SaveAsync(string destination, IReadOnlyList<ODataResponseExport> files, bool archive) =>
        Task.Run(async () =>
        {
            bool overwrite = File.Exists(destination);
            string directory = Path.GetDirectoryName(destination) ?? throw new ArgumentException("Choose a destination file.", nameof(destination));
            string temporary = Path.Combine(directory, $".xrmtools-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    if (archive)
                    {
                        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var file in files)
                        {
                            string entryName = file.FileName;
                            string stem = Path.GetFileNameWithoutExtension(entryName);
                            string extension = Path.GetExtension(entryName);
                            for (int suffix = 2; !used.Add(entryName); suffix++)
                                entryName = $"{stem}-{suffix}{extension}";
                            using var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest).Open();
                            await file.CopyAsync(entry).ConfigureAwait(false);
                        }
                    }
                    else
                        await files[0].CopyAsync(output).ConfigureAwait(false);
                }
                if (overwrite) File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });

    private async Task CopyAsync(Stream output)
    {
        if (stored is not null)
        {
            using var input = stored.Open();
            await input.CopyToAsync(output).ConfigureAwait(false);
        }
        else
        {
            byte[] data = bytes ?? Encoding.UTF8.GetBytes(text);
            await output.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
        }
    }

    public void Dispose() => stored?.Release();
}
