using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiSdk.Documents;

/// <summary>The text recognized on one page, as stored in an <see cref="IOcrCheckpoint"/>.</summary>
/// <param name="Text">The recognized text (empty when the page was read and had no text).</param>
/// <param name="Source">How the text was obtained: OCR or a vision model.</param>
public sealed record OcrCheckpointPage(string Text, PageTextSource Source = PageTextSource.Ocr);

/// <summary>
/// Stores the OCR result of each page of a PDF as it is recognized, so a conversion that was interrupted (process
/// restart, <see cref="MarkdownConverterOptions.MaxOcrDuration"/>, cancellation or an error) continues where it stopped
/// instead of recognizing every page again. Set it in <see cref="MarkdownConverterOptions.OcrCheckpoint"/>.
/// </summary>
/// <remarks>
/// One checkpoint belongs to one document and one OCR configuration: use a different store (or key) for another file,
/// engine or language. Pages found in the checkpoint are not rasterized or sent to the engine and do not consume the
/// time budget. Implementations must be safe for concurrent calls with different page numbers. A failure to read or
/// save a page is ignored by the converter (the page is simply recognized again).
/// </remarks>
public interface IOcrCheckpoint
{
    /// <summary>Returns the stored result of a page, or <see langword="null"/> if the page has not been recognized yet.</summary>
    /// <param name="pageNumber">The 1-based page number.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    ValueTask<OcrCheckpointPage?> TryGetAsync(int pageNumber, CancellationToken cancellationToken = default);

    /// <summary>Stores the result of a page.</summary>
    /// <param name="pageNumber">The 1-based page number.</param>
    /// <param name="page">The recognized text and its source.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    ValueTask SaveAsync(int pageNumber, OcrCheckpointPage page, CancellationToken cancellationToken = default);
}

/// <summary>
/// An <see cref="IOcrCheckpoint"/> that keeps one small JSON file per page in a directory. Each page is written to a
/// temporary file and renamed, so a crash never leaves a half-written page; an unreadable file counts as a page that
/// has not been recognized.
/// </summary>
/// <example>
/// <code>
/// var checkpoint = new FileOcrCheckpoint("/data/ocr/report-123", key: fileHash + "|spa");
/// var converter = new MarkdownConverter(new() { Ocr = ocr, OcrCheckpoint = checkpoint, MaxOcrDuration = TimeSpan.FromMinutes(10) });
/// var result = await converter.ConvertFileAsync("report.pdf");
/// while (result.OcrPagesPending > 0)
/// {
///     result = await converter.ConvertFileAsync("report.pdf");   // only the pages that are still missing are recognized
/// }
///
/// checkpoint.Delete();
/// </code>
/// </example>
public sealed class FileOcrCheckpoint : IOcrCheckpoint
{
    private const string KeyFileName = "key";
    private static readonly JsonSerializerOptions s_json = new() { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Opens (or creates) the checkpoint stored in <paramref name="directory"/>.</summary>
    /// <param name="directory">The directory that holds the pages of one document. It is created if it does not exist.</param>
    /// <param name="key">
    /// Identifies the document version and the OCR configuration (for example a hash of the file plus the engine and
    /// language). If the directory holds pages saved under a different key, they are discarded. <see langword="null"/>
    /// keeps whatever is stored.
    /// </param>
    public FileOcrCheckpoint(string directory, string? key = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        DirectoryPath = Path.GetFullPath(directory);
        Directory.CreateDirectory(DirectoryPath);
        if (key is null)
        {
            return;
        }

        var keyFile = Path.Combine(DirectoryPath, KeyFileName);
        string? stored = null;
        try
        {
            stored = File.Exists(keyFile) ? File.ReadAllText(keyFile) : null;
        }
        catch (IOException)
        {
        }

        if (stored != key)
        {
            foreach (var file in Directory.EnumerateFiles(DirectoryPath, "*.json"))
            {
                File.Delete(file);
            }

            WriteAtomically(keyFile, key);
        }
    }

    /// <summary>Gets the full path of the directory that holds the pages.</summary>
    public string DirectoryPath { get; }

    /// <summary>Gets the number of pages stored.</summary>
    public int Count => Directory.Exists(DirectoryPath) ? Directory.EnumerateFiles(DirectoryPath, "*.json").Count() : 0;

    /// <inheritdoc />
    public async ValueTask<OcrCheckpointPage?> TryGetAsync(int pageNumber, CancellationToken cancellationToken = default)
    {
        var file = PageFile(pageNumber);
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            var json = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<OcrCheckpointPage>(json, s_json) is { Text: not null } page ? page : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null; // archivo dañado o ilegible: la página se reconoce de nuevo
        }
    }

    /// <inheritdoc />
    public ValueTask SaveAsync(int pageNumber, OcrCheckpointPage page, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(DirectoryPath);
        WriteAtomically(PageFile(pageNumber), JsonSerializer.Serialize(page, s_json));
        return ValueTask.CompletedTask;
    }

    /// <summary>Deletes the directory and every stored page (call it when the document has been converted).</summary>
    public void Delete()
    {
        try
        {
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string PageFile(int pageNumber) => Path.Combine(DirectoryPath, pageNumber.ToString(CultureInfo.InvariantCulture) + ".json");

    /// <summary>Escribe en un temporal y renombra: un corte nunca deja una página a medio escribir.</summary>
    private static void WriteAtomically(string path, string content)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }
}
