using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Вымарывание: содержимое под областью УНИЧТОЖАЕТСЯ (страница растеризуется),
/// а не прикрывается прямоугольником.
/// </summary>
public sealed class RedactionTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    [Fact]
    public async Task Redacted_Text_Is_Physically_Absent_From_Saved_File()
    {
        // Фикстура: текст на 72,72 от низа (24pt) — вымарка накрывает его.
        var path = PdfFixture.WriteToTemp("secret.pdf",
            new PdfFixture.PageSpec(612, 792, Text: "TOPSECRET42 visible"));
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            // Текст на странице есть до вымарки.
            Assert.Contains("TOPSECRET42",
                await document.PrimaryHandle.GetPageTextAsync(0, CancellationToken.None));

            // Вымарка всей нижней трети страницы (текст фикстуры внизу).
            document.Session.Apply(new AddOverlayOperation(0,
                new RedactionDraft(0, 792 - 260, 612, 260)));

            var saved = Path.Combine(Path.GetDirectoryName(path)!, "redacted.pdf");
            await new SaveService(_engine).SaveCopyAsync(document, saved, CancellationToken.None);

            // 1) Текста нет в текстовом слое (страница растеризована целиком).
            await using var reopened = await _engine.OpenAsync(saved, null, CancellationToken.None);
            var text = await reopened.GetPageTextAsync(0, CancellationToken.None);
            Assert.DoesNotContain("TOPSECRET42", text);
            Assert.DoesNotContain("visible", text);

            // 2) Строки нет и в БАЙТАХ файла — «отклеить» вымарку невозможно.
            var bytes = System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(saved));
            Assert.DoesNotContain("TOPSECRET42", bytes);

            // 3) Область вымарки на рендере — чёрная.
            var render = await reopened.RenderPageAsync(0, 612, 792, 0, CancellationToken.None);
            var probe = ((792 - 130) * render.Stride) + (306 * 4);
            Assert.True(render.Bgra[probe] < 30 && render.Bgra[probe + 1] < 30 && render.Bgra[probe + 2] < 30,
                "Центр вымарки обязан быть чёрным.");

            // 4) Верх страницы остался белым (страница не «залита» целиком).
            var top = (60 * render.Stride) + (306 * 4);
            Assert.True(render.Bgra[top] > 240, "Верх страницы должен остаться нетронутым.");

            Assert.Equal(1, reopened.Info.PageCount);
        }
    }

    [Fact]
    public async Task Pages_Without_Redactions_Keep_Their_Text()
    {
        var path = PdfFixture.WriteToTemp("partial.pdf",
            new PdfFixture.PageSpec(612, 792, Text: "Secret page"),
            new PdfFixture.PageSpec(612, 792, Text: "Public page"));
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            document.Session.Apply(new AddOverlayOperation(0,
                new RedactionDraft(0, 0, 612, 792))); // вся первая страница

            var saved = Path.Combine(Path.GetDirectoryName(path)!, "partial-redacted.pdf");
            await new SaveService(_engine).SaveCopyAsync(document, saved, CancellationToken.None);

            await using var reopened = await _engine.OpenAsync(saved, null, CancellationToken.None);
            Assert.Equal(2, reopened.Info.PageCount);
            Assert.DoesNotContain("Secret",
                await reopened.GetPageTextAsync(0, CancellationToken.None));
            // Вторая страница не тронута: текст жив.
            Assert.Contains("Public page",
                await reopened.GetPageTextAsync(1, CancellationToken.None));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ocr_Layer_Words_Under_Redaction_Do_Not_Leak(bool erase)
    {
        // Репро утечки из ревизии: OCR-слой со словами, одно из которых под
        // вымаркой — оно НЕ должно вернуться невидимым текстом поверх чёрного.
        var path = PdfFixture.WriteToTemp("ocrleak.pdf",
            new PdfFixture.PageSpec(612, 792, Text: " "));
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            document.Session.Apply(new AddOverlayOperation(0, new OcrTextLayerOverlay(new[]
            {
                new OcrWordBox("PUBLICWORD", 50, 100, 120, 14),
                new OcrWordBox("HIDDENWORD", 50, 400, 120, 14),
            })));
            PageOverlay mask = erase
                ? new RegionEraseDraft(30, 380, 200, 60, 0xffffffff)
                : new RedactionDraft(30, 380, 200, 60);
            document.Session.Apply(new AddOverlayOperation(0, mask)); // накрывает HIDDENWORD
            Assert.True(SaveService.ChangesSignedContent(document));
            Assert.False(SaveService.CanSaveDirectWithOverlays(document));

            await using (var page = await document.AcquireTextPageAsync(0, CancellationToken.None))
            {
                var draft = await page.Handle.GetPageTextAsync(page.PageIndex, CancellationToken.None);
                Assert.Contains("PUBLICWORD", draft);
                Assert.DoesNotContain("HIDDENWORD", draft);
            }

            var saved = Path.Combine(Path.GetDirectoryName(path)!, "ocrleak-redacted.pdf");
            await new SaveService(_engine).SaveCopyAsync(document, saved, CancellationToken.None);

            await using var reopened = await _engine.OpenAsync(saved, null, CancellationToken.None);
            var text = await reopened.GetPageTextAsync(0, CancellationToken.None);
            Assert.Contains("PUBLICWORD", text);       // слова вне вымарки живы
            Assert.DoesNotContain("HIDDENWORD", text); // под вымаркой — уничтожено
            var bytes = System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(saved));
            Assert.DoesNotContain("HIDDENWORD", bytes);
        }
    }

    [Fact]
    public async Task Redaction_Draft_Is_Undoable_Before_Save()
    {
        var path = PdfFixture.WriteToTemp("undo.pdf", new PdfFixture.PageSpec(612, 792));
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            document.Session.Apply(new AddOverlayOperation(0, new RedactionDraft(10, 10, 100, 50)));
            Assert.Single(document.Session.Model.Pages[0].OverlayList);
            document.Session.Undo();
            Assert.Empty(document.Session.Model.Pages[0].OverlayList);
        }
    }
}
