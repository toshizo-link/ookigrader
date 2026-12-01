using SkiaSharp;

namespace OokiGrader.Preprocessing.Tests;

public sealed class PdfPageRangeExtractorTests
{
    [Theory]
    [InlineData(90, 2, 3)]
    [InlineData(180, 3, 2)]
    [InlineData(270, 2, 3)]
    public async Task QuarterTurnIsExplicitAndDoesNotChangeDeskew(
        int degrees,
        int expectedWidth,
        int expectedHeight)
    {
        var service = CreateService();
        var input = CreatePng(3, 2, canvas =>
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Red };
            canvas.DrawPoint(0, 0, paint);
        });
        var processed = await service.ProcessAsync(
            new MemoryStream(input),
            new PreprocessingInput("image/png", "page.png"));
        var page = Assert.Single(processed.Pages) with { DeskewAngle = 1.25 };

        var rotated = PageQuarterTurnRotator.Rotate(
            page,
            degrees,
            "gemini",
            0.98);

        Assert.Equal(expectedWidth, rotated.Width);
        Assert.Equal(expectedHeight, rotated.Height);
        Assert.Equal(degrees, rotated.AppliedRotationDegrees);
        Assert.Equal(1.25, rotated.DeskewAngle);
        Assert.Equal("gemini", rotated.OrientationSource);
        Assert.Equal(0.98, rotated.OrientationConfidence);
        Assert.Equal(Fingerprinting.Sha256(rotated.NormalizedPng.Bytes),
            rotated.NormalizedPng.Sha256);
    }

    [Fact]
    public async Task ExtractsInclusivePageRangeInOrderAndIsDeterministic()
    {
        var service = CreateService();
        var sourcePages = new[] { SKColors.Red, SKColors.Green, SKColors.Blue }
            .Select((color, index) => CreateProcessedPage(service, color, index + 1))
            .ToArray();
        var pages = await Task.WhenAll(sourcePages);
        var sourcePdf = PreprocessedDocumentEncoder.ToPdf(pages);
        var extractor = new PdfPageRangeExtractor(service);

        var first = await extractor.ExtractAsync(
            new MemoryStream(sourcePdf),
            "source.pdf",
            2,
            3,
            new Dictionary<int, int> { [3] = 180 });
        var second = await extractor.ExtractAsync(
            new MemoryStream(sourcePdf),
            "source.pdf",
            2,
            3,
            new Dictionary<int, int> { [3] = 180 });

        Assert.Equal(2, first.PageCount);
        Assert.Equal(2, first.FirstPage);
        Assert.Equal(3, first.LastPage);
        Assert.Equal(first.Sha256, second.Sha256);
        Assert.Equal(first.Bytes, second.Bytes);
        Assert.Equal([0, 180], first.AppliedRotations.Select(item => item.ClockwiseDegrees));

        var output = await service.ProcessAsync(
            new MemoryStream(first.Bytes),
            new PreprocessingInput("application/pdf", "derived.pdf"));
        Assert.Equal(2, output.Pages.Count);
    }

    [Fact]
    public async Task CapturesTheWholeUprightReviewImageSetOnlyWhenRequestedAndWithinLimit()
    {
        var service = CreateService();
        var pages = await Task.WhenAll(CreateProcessedPage(service, SKColors.Blue, 1),
            CreateProcessedPage(service, SKColors.Red, 2));
        var source = PreprocessedDocumentEncoder.ToPdf(pages);
        var extractor = new PdfPageRangeExtractor(service);
        var rotations = new Dictionary<int, int> { [2] = 90 };
        var plain = await extractor.ExtractForProviderAsync(new MemoryStream(source), "paper.pdf", 1, 2, rotations, 1_000_000);
        var reviewed = await extractor.ExtractWithReviewPagesAsync(new MemoryStream(source), "paper.pdf", 1, 2, rotations, 1_000_000);
        var small = await extractor.ExtractWithReviewPagesAsync(new MemoryStream(source), "paper.pdf", 1, 2, rotations, 1);
        Assert.Empty(plain.ReviewPageImages);
        Assert.Empty(small.ReviewPageImages);
        Assert.Equal(plain.Sha256, reviewed.Sha256);
        Assert.Equal(plain.Sha256, small.Sha256);
        Assert.Equal(2, reviewed.ReviewPageImages.Count);
        Assert.All(reviewed.ReviewPageImages, page => Assert.Equal("image/png", page.MimeType));
        Assert.Equal(reviewed.ReviewPageImages[0].Height, reviewed.ReviewPageImages[1].Width);
        Assert.Equal(reviewed.ReviewPageImages[0].Width, reviewed.ReviewPageImages[1].Height);
    }

    [Fact]
    public async Task ExtractsAnEarlyRangeWithoutTreatingItAsADocumentPageLimit()
    {
        var service = CreateService();
        var sourcePages = Enumerable.Range(1, 6)
            .Select(index => CreateProcessedPage(
                service,
                index % 2 == 0 ? SKColors.Orange : SKColors.Purple,
                index))
            .ToArray();
        var pages = await Task.WhenAll(sourcePages);
        var sourcePdf = PreprocessedDocumentEncoder.ToPdf(pages);
        var extractor = new PdfPageRangeExtractor(service);

        var result = await extractor.ExtractAsync(
            new MemoryStream(sourcePdf),
            "source.pdf",
            1,
            1,
            new Dictionary<int, int>(),
            CancellationToken.None);

        Assert.Equal(1, result.PageCount);
        Assert.Equal(1, result.FirstPage);
        Assert.Equal(1, result.LastPage);
        Assert.Single(result.AppliedRotations);
    }

    [Fact]
    public async Task RejectsRotationOutsideSelectedRangeBeforeReadingSource()
    {
        var extractor = new PdfPageRangeExtractor(CreateService());
        await Assert.ThrowsAsync<ArgumentException>(() => extractor.ExtractAsync(
            Stream.Null,
            "source.pdf",
            2,
            3,
            new Dictionary<int, int> { [1] = 90 }));
    }

    [Theory]
    [InlineData(true, false, 2)]
    [InlineData(true, true, 0)]
    [InlineData(false, false, 0)]
    public async Task AttachesBothBookPanelsOnlyForASpreadThatFitsTheRequest(
        bool hasGutter, bool tightBudget, int expectedViews)
    {
        var service = new PreprocessingService(new PreprocessingOptions { ImageDpi = 72, PdfDpi = 72 });
        var png = CreatePng(1400, 900, canvas =>
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Navy };
            for (var y = 70; y < 840; y += 15)
            {
                canvas.DrawRect(new SKRect(45, y, hasGutter ? 645 : 740, y + 5), paint);
                paint.Color = SKColors.Maroon;
                canvas.DrawRect(new SKRect(740, y, 1355, y + 5), paint);
                paint.Color = SKColors.Navy;
            }
        });
        var page = await service.ProcessAsync(new MemoryStream(png), new PreprocessingInput("image/png", "spread.png"));
        var pdf = PreprocessedDocumentEncoder.ToPdf(page.Pages);
        var extractor = new PdfPageRangeExtractor(service);
        var result = await extractor.ExtractForProviderAsync(new MemoryStream(pdf), "spread.pdf", 1, 1,
            new Dictionary<int, int>(), maximumProviderMediaBytes: tightBudget ? 1 : 2 * 1024 * 1024);

        Assert.Equal(1, result.PageCount);
        Assert.Equal(expectedViews, result.BookSpreadDetails.Count);
        if (expectedViews == 0) return;
        Assert.Equal(["left", "right"], result.BookSpreadDetails.Select(view => view.Side));
        Assert.All(result.BookSpreadDetails, view =>
        {
            Assert.Equal(1, view.OriginalPageNumber);
            Assert.Equal("image/jpeg", view.Image.MimeType);
            Assert.Equal(Fingerprinting.Sha256(view.Image.Bytes), view.Image.Sha256);
            Assert.True(view.Image.Width < view.Image.Height);
        });
        using var left = SKBitmap.Decode(result.BookSpreadDetails[0].Image.Bytes);
        using var right = SKBitmap.Decode(result.BookSpreadDetails[1].Image.Bytes);
        Assert.True(left.GetPixel(200, 72).Blue > left.GetPixel(200, 72).Red);
        Assert.True(right.GetPixel(200, 72).Red > right.GetPixel(200, 72).Blue);
    }

    private static PreprocessingService CreateService() => new(
        new PreprocessingOptions
        {
            PdfDpi = 72,
            ImageDpi = 72,
            MaxPixelsPerPage = 100_000,
            MaxTotalPixels = 400_000,
            MaxNormalizedArtifactBytes = 4 * 1024 * 1024,
        });

    private static async Task<PreprocessedPage> CreateProcessedPage(
        PreprocessingService service,
        SKColor color,
        int pageNumber)
    {
        var png = CreatePng(40, 30, canvas => canvas.Clear(color));
        var result = await service.ProcessAsync(
            new MemoryStream(png),
            new PreprocessingInput("image/png", $"page-{pageNumber}.png"));
        return Assert.Single(result.Pages) with { PageNumber = pageNumber };
    }

    private static byte[] CreatePng(
        int width,
        int height,
        Action<SKCanvas> draw)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        draw(canvas);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
