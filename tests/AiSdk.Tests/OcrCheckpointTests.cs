using System.Collections.Concurrent;
using System.Text;
using AiSdk.Documents;

namespace AiSdk.Tests;

/// <summary>
/// OCR reanudable: el resultado de cada página se guarda (checkpoint) y una conversión interrumpida continúa donde
/// quedó; una página que falla o tarda demasiado no bota el documento.
/// </summary>
public sealed class OcrCheckpointTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aisdk-ocr-checkpoint-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>PDF de páginas sin texto pero con un dibujo (como un escaneo): todas necesitan OCR.</summary>
    private static byte[] ScannedPdf(int pages)
    {
        var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
        for (var i = 0; i < pages; i++)
        {
            builder.AddPage(595, 842).DrawRectangle(new UglyToad.PdfPig.Core.PdfPoint(50, 50), 100, 100, 1, fill: true);
        }

        return builder.Build();
    }

    /// <summary>Rasterizador falso: PNG mínimo que termina con el número de página; registra las páginas pedidas.</summary>
    private sealed class PageRasterizer : IPdfRasterizer
    {
        public ConcurrentQueue<int> Pages { get; } = new();

        public Task<IReadOnlyDictionary<int, byte[]>> RenderAsync(byte[] pdf, IReadOnlyList<int> pages, int dpi = 200, CancellationToken cancellationToken = default)
        {
            foreach (var page in pages)
            {
                Pages.Enqueue(page);
            }

            return Task.FromResult<IReadOnlyDictionary<int, byte[]>>(pages.ToDictionary(p => p, p => (byte[])[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, .. Encoding.ASCII.GetBytes($"-{p}")]));
        }
    }

    /// <summary>OCR falso que devuelve "pagina N" y permite tardar, fallar o no terminar en ciertas páginas.</summary>
    private sealed class PageOcr : IOcrEngine
    {
        public ConcurrentQueue<int> Pages { get; } = new();

        public TimeSpan Delay { get; init; }

        public HashSet<int> Failing { get; init; } = [];

        public HashSet<int> Hanging { get; init; } = [];

        public string Name => "page";

        public bool Supports(string mediaType) => mediaType.StartsWith("image/", StringComparison.Ordinal);

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default)
        {
            var page = int.Parse(Encoding.ASCII.GetString(request.Data, 9, request.Data.Length - 9), System.Globalization.CultureInfo.InvariantCulture);
            Pages.Enqueue(page);
            if (Hanging.Contains(page))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            return Failing.Contains(page)
                ? throw new InvalidOperationException($"tesseract falló en la página {page}")
                : new OcrResult([new OcrPage(1, $"pagina {page}")]);
        }
    }

    [Fact]
    public async Task AnInterruptedOcrContinuesFromTheCheckpointWithoutRepeatingPages()
    {
        var pdf = ScannedPdf(12);
        var checkpoint = new FileOcrCheckpoint(Path.Combine(_root, "doc"), key: "v1|spa");

        // Primera pasada: el presupuesto de tiempo alcanza solo para algunas páginas.
        var firstOcr = new PageOcr { Delay = TimeSpan.FromMilliseconds(60) };
        var first = await new MarkdownConverter(new()
        {
            Ocr = firstOcr,
            PdfRasterizer = new PageRasterizer(),
            MaxConcurrency = 1,
            MaxOcrDuration = TimeSpan.FromMilliseconds(200),
            OcrCheckpoint = checkpoint,
        }).ConvertAsync(pdf, MediaTypes.Pdf, cancellationToken: Ct);

        var done = first.Pages.Count(p => p.Source == PageTextSource.Ocr);
        Assert.InRange(done, 1, 11);
        Assert.Equal(12 - done, first.OcrPagesPending);
        Assert.Equal(done, checkpoint.Count);

        // Segunda pasada (como tras un reinicio: otro conversor y otro objeto de checkpoint sobre la misma carpeta):
        // solo se rasterizan y reconocen las páginas que faltaban, aunque ya no quede presupuesto.
        var secondOcr = new PageOcr();
        var rasterizer = new PageRasterizer();
        var progress = new List<DocumentConversionProgress>();
        var second = await new MarkdownConverter(new()
        {
            Ocr = secondOcr,
            PdfRasterizer = rasterizer,
            MaxConcurrency = 1,
            OcrCheckpoint = new FileOcrCheckpoint(Path.Combine(_root, "doc"), key: "v1|spa"),
            Progress = new SyncProgress(progress),
        }).ConvertAsync(pdf, MediaTypes.Pdf, cancellationToken: Ct);

        Assert.Equal(0, second.OcrPagesPending);
        Assert.Empty(second.Warnings);
        Assert.Equal(Enumerable.Range(1, 12).Select(n => $"pagina {n}"), second.Pages.Select(p => p.Markdown));
        Assert.All(second.Pages, p => Assert.Equal(PageTextSource.Ocr, p.Source));
        Assert.Equal(12 - done, secondOcr.Pages.Count);
        Assert.Empty(secondOcr.Pages.Intersect(firstOcr.Pages));           // ninguna página se reconoció dos veces
        Assert.Equal(secondOcr.Pages.Order(), rasterizer.Pages.Order());    // ni se rasterizó de nuevo
        Assert.Equal(12, progress.Max(p => p.OcrPagesDone));                // las reanudadas también cuentan en el avance
        Assert.Equal(12, checkpoint.Count);
    }

    [Fact]
    public async Task CheckpointedPagesAreUsedEvenWhenTheTimeBudgetIsAlreadySpent()
    {
        var checkpoint = new FileOcrCheckpoint(Path.Combine(_root, "doc"));
        await checkpoint.SaveAsync(1, new OcrCheckpointPage("guardada 1"), Ct);
        await checkpoint.SaveAsync(2, new OcrCheckpointPage("guardada 2", PageTextSource.Vision), Ct);
        await checkpoint.SaveAsync(3, new OcrCheckpointPage(string.Empty), Ct); // reconocida, sin texto: no se repite

        var ocr = new PageOcr();
        var result = await new MarkdownConverter(new()
        {
            Ocr = ocr,
            PdfRasterizer = new PageRasterizer(),
            MaxOcrDuration = TimeSpan.FromTicks(1),
            OcrCheckpoint = checkpoint,
        }).ConvertAsync(ScannedPdf(4), MediaTypes.Pdf, cancellationToken: Ct);

        Assert.Equal(["guardada 1", "guardada 2"], result.Pages.Take(2).Select(p => p.Markdown));
        Assert.Equal([PageTextSource.Ocr, PageTextSource.Vision, PageTextSource.Text, PageTextSource.Text], result.Pages.Select(p => p.Source));
        Assert.Equal(1, result.OcrPagesPending); // solo la página 4 queda pendiente
        Assert.Empty(ocr.Pages);
    }

    [Fact]
    public async Task APageThatFailsDoesNotFailTheDocumentAndIsRetriedOnTheNextConversion()
    {
        var pdf = ScannedPdf(6);
        var checkpoint = new FileOcrCheckpoint(Path.Combine(_root, "doc"));
        MarkdownConverterOptions Options(IOcrEngine ocr) => new() { Ocr = ocr, PdfRasterizer = new PageRasterizer(), OcrCheckpoint = checkpoint };

        var result = await new MarkdownConverter(Options(new PageOcr { Failing = [3, 5] })).ConvertAsync(pdf, MediaTypes.Pdf, cancellationToken: Ct);

        Assert.Equal(["pagina 1", "pagina 2", "", "pagina 4", "", "pagina 6"], result.Pages.Select(p => p.Markdown));
        Assert.Equal(0, result.OcrPagesPending);
        Assert.Contains(result.Warnings, w => w.StartsWith("OCR failed on 2 page(s)", StringComparison.Ordinal) && w.Contains("tesseract falló en la página", StringComparison.Ordinal));
        Assert.Equal(4, checkpoint.Count); // las que fallaron no se guardan: se intentan de nuevo

        var retry = new PageOcr();
        var again = await new MarkdownConverter(Options(retry)).ConvertAsync(pdf, MediaTypes.Pdf, cancellationToken: Ct);
        Assert.Equal([3, 5], retry.Pages.Order());
        Assert.Equal(Enumerable.Range(1, 6).Select(n => $"pagina {n}"), again.Pages.Select(p => p.Markdown));
        Assert.Empty(again.Warnings);
    }

    [Fact]
    public async Task WhenNoPageCanBeReadTheEngineErrorIsThrown()
    {
        // Motor mal instalado o sin idioma: todas las páginas fallan. Se informa el error, no un documento vacío.
        var options = new MarkdownConverterOptions { Ocr = new PageOcr { Failing = [1, 2, 3] }, PdfRasterizer = new PageRasterizer() };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new MarkdownConverter(options).ConvertAsync(ScannedPdf(3), MediaTypes.Pdf, cancellationToken: Ct));
        Assert.Contains("tesseract falló", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APageOverTheTimeLimitIsSkippedAndTheRestAreRead()
    {
        var result = await new MarkdownConverter(new()
        {
            Ocr = new PageOcr { Hanging = [2] },
            PdfRasterizer = new PageRasterizer(),
            OcrPageTimeout = TimeSpan.FromMilliseconds(150),
        }).ConvertAsync(ScannedPdf(4), MediaTypes.Pdf, cancellationToken: Ct);

        Assert.Equal(["pagina 1", "", "pagina 3", "pagina 4"], result.Pages.Select(p => p.Markdown));
        Assert.Contains(result.Warnings, w => w.StartsWith("1 page(s) were left unread", StringComparison.Ordinal) && w.Contains("OcrPageTimeout", StringComparison.Ordinal));
        Assert.Equal(0, result.OcrPagesPending);
    }

    [Fact]
    public async Task CancellationStillCancelsTheConversionAndKeepsTheCheckpoint()
    {
        var checkpoint = new FileOcrCheckpoint(Path.Combine(_root, "doc"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var ocr = new PageOcr { Hanging = [3] };
        var conversion = new MarkdownConverter(new() { Ocr = ocr, PdfRasterizer = new PageRasterizer(), MaxConcurrency = 1, OcrCheckpoint = checkpoint })
            .ConvertAsync(ScannedPdf(5), MediaTypes.Pdf, cancellationToken: stop.Token);

        // Se detiene el servicio (reinicio) mientras reconoce la página 3: las dos primeras ya quedaron guardadas.
        await WaitUntilAsync(() => ocr.Pages.Contains(3));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conversion);
        Assert.Equal(2, checkpoint.Count);
        Assert.Equal("pagina 2", (await checkpoint.TryGetAsync(2, Ct))!.Text);
    }

    [Fact]
    public async Task FileCheckpointDiscardsPagesOfAnotherKeyAndIgnoresDamagedFiles()
    {
        var directory = Path.Combine(_root, "doc");
        var checkpoint = new FileOcrCheckpoint(directory, key: "hash-a|spa");
        await checkpoint.SaveAsync(1, new OcrCheckpointPage("uno"), Ct);
        await checkpoint.SaveAsync(2, new OcrCheckpointPage("dos", PageTextSource.Vision), Ct);
        Assert.Equal(2, checkpoint.Count);
        Assert.Empty(Directory.GetFiles(directory, "*.tmp")); // escritura atómica: no quedan temporales

        // Misma clave: se conserva. Archivo dañado: cuenta como página sin reconocer.
        var same = new FileOcrCheckpoint(directory, key: "hash-a|spa");
        Assert.Equal(new OcrCheckpointPage("dos", PageTextSource.Vision), await same.TryGetAsync(2, Ct));
        await File.WriteAllTextAsync(Path.Combine(directory, "1.json"), "{ dañado", Ct);
        Assert.Null(await same.TryGetAsync(1, Ct));
        Assert.Null(await same.TryGetAsync(99, Ct));

        // Otra clave (el archivo cambió, u otro idioma de OCR): lo guardado no sirve y se descarta.
        var other = new FileOcrCheckpoint(directory, key: "hash-b|spa");
        Assert.Equal(0, other.Count);
        Assert.Null(await other.TryGetAsync(2, Ct));

        other.Delete();
        Assert.False(Directory.Exists(directory));
        other.Delete(); // idempotente
    }

    [Fact]
    public async Task ABrokenCheckpointStoreNeverFailsTheConversion()
    {
        var result = await new MarkdownConverter(new() { Ocr = new PageOcr(), PdfRasterizer = new PageRasterizer(), OcrCheckpoint = new BrokenCheckpoint() })
            .ConvertAsync(ScannedPdf(3), MediaTypes.Pdf, cancellationToken: Ct);
        Assert.Equal(["pagina 1", "pagina 2", "pagina 3"], result.Pages.Select(p => p.Markdown));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var limit = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "La condición no se cumplió a tiempo.");
            await Task.Delay(10, Ct);
        }
    }

    private sealed class SyncProgress(List<DocumentConversionProgress> reports) : IProgress<DocumentConversionProgress>
    {
        public void Report(DocumentConversionProgress value)
        {
            lock (reports)
            {
                reports.Add(value);
            }
        }
    }

    private sealed class BrokenCheckpoint : IOcrCheckpoint
    {
        public ValueTask<OcrCheckpointPage?> TryGetAsync(int pageNumber, CancellationToken cancellationToken = default) => throw new IOException("disco no disponible");

        public ValueTask SaveAsync(int pageNumber, OcrCheckpointPage page, CancellationToken cancellationToken = default) => throw new IOException("disco lleno");
    }
}
