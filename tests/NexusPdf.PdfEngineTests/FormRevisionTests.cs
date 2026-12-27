using System.Globalization;
using System.Text;
using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.MuPdf;
using MuDocument = MuPDF.NET.Document;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Сохранение формы в том виде, в каком формы рассылают ведомства: файл
/// зашифрован AES-256 с пустым паролем на открытие, ссылки хранятся потоком
/// (/Type /XRef) и потоками объектов, есть метаданные XMP и подпись прав
/// Reader (/Perms /UR3), без которой Reader не даёт скриптам формы строить
/// поля. Здесь закреплено, что после заполнения такой файл остаётся
/// корректным: исходные байты не тронуты, таблица ссылок читается без
/// починки, дописано только изменённое, метаданные читаются, а при полной
/// перезаписи заведомо нарушенная подпись прав убирается.
/// </summary>
public sealed class FormRevisionTests : IAsyncLifetime
{
    private const int FieldCount = 30;
    // pdf_write_options.do_encrypt у MuPDF.
    private const int Unencrypted = 1, Rc4Bits40 = 2, Rc4Bits128 = 3, AesV2 = 4, AesV3 = 5;
    private const string FieldName = "vessel";
    // Виджет поля «vessel» — первый в столбце: PDF-координаты [60 713.837 300 733.837].
    private static readonly (double X, double Y) VesselAt = (150, 792 - 723.837);

    private const string Xmp =
        "<?xpacket begin=\"﻿\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n" +
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
        "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:format>application/pdf</dc:format>" +
        "</rdf:Description></rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>";

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    [Fact]
    public async Task Incremental_Save_Of_An_Xref_Stream_File_Writes_A_Complete_Table()
    {
        // Без движка ревизий — ровно то, что пишет сам движок документов.
        await using var bare = TestEngine.Create();
        var path = BuildAgencyForm(usageRights: false);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "appended.pdf");
        await using (var doc = await bare.OpenAsync(path, null, CancellationToken.None))
        {
            Assert.True(await doc.InitFormsAsync(CancellationToken.None));
            await Type(doc, VesselAt, "North");
            await doc.FormKillFocusAsync(CancellationToken.None);
            await doc.SaveCurrentAsync(target, incremental: true, CancellationToken.None);
        }

        AssertStartsWith(path, target);
        var tail = Encoding.Latin1.GetString(File.ReadAllBytes(target)[(int)new FileInfo(path).Length..]);
        Assert.Contains("/Type/XRef", tail);
        // Поток таблицы закрыт целиком (PDFium пишет CRLF, MuPDF — LF).
        Assert.Matches(@"endstream\r?\nendobj\s+startxref", tail);
        using var mu = new MuDocument(target);
        Assert.False(mu.IsRepaired, "MuPDF перестроил таблицу ссылок — Acrobat сделал бы то же");
    }

    [Fact]
    public async Task Saving_A_Form_With_Reader_Rights_Appends_Only_What_Changed()
    {
        var path = BuildAgencyForm(usageRights: true);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "filled.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            Assert.True(await handle.InitFormsAsync(CancellationToken.None));
            await Type(handle, VesselAt, "North Star");
            await handle.FormKillFocusAsync(CancellationToken.None);
            var result = await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
            Assert.True(result.SignaturesPreserved, "форма с подписью прав Reader сохранена перезаписью");
        }

        AssertStartsWith(path, target);
        var appended = File.ReadAllBytes(target)[(int)new FileInfo(path).Length..];
        // Поле, его внешний вид со шрифтом и таблица ссылок. PDFium дописал бы
        // заново все FieldCount виджетов (у каждого — числа с округлением).
        var objects = CountObjects(appended);
        Assert.InRange(objects, 2, 8);

        using (var mu = new MuDocument(target))
        {
            Assert.False(mu.IsRepaired);
            Assert.Equal("dict", mu.XrefGetKey(mu.PdfCatalog, "Perms").type);
            Assert.StartsWith("<?xpacket", mu.GetXmlMetadata());
        }
        await using var reopened = await _engine.OpenAsync(target, null, CancellationToken.None);
        Assert.NotEqual(0xFFFFFFFFu, await reopened.GetPermissionsAsync(CancellationToken.None));
        Assert.Equal("North Star", (await FieldValues(reopened))[FieldName]);
    }

    [Fact]
    public async Task ReplacingAllPagesCannotOverwriteAnotherSignedOriginal()
    {
        var path = BuildAgencyForm(usageRights: true);
        var before = await File.ReadAllBytesAsync(path);
        var replacement = Path.Combine(Path.GetDirectoryName(path)!, "replacement.pdf");
        var white = new ImagePageSpec(Enumerable.Repeat((byte)255, 4 * 32 * 32).ToArray(), 32, 32, 595, 842);
        await _engine.CreateImageDocumentAsync([white], replacement, default);
        await using var document = await OpenedDocument.OpenAsync(_engine, path, null, default);
        var id = Guid.NewGuid();
        document.Handles[id] = await _engine.OpenAsync(replacement, null, default);
        document.Session.Model.Sources[id] = replacement;
        document.Session.Apply(new ReplacePagesWithSourceOperation(id, 1));
        var error = await Assert.ThrowsAsync<Infrastructure.SaveFailedException>(() =>
            new SaveService(_engine).SaveAsAsync(document, path, false, default));
        Assert.Equal(Infrastructure.SaveFailure.SignedOriginal, error.Failure);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ErasingAnAreaRequiresACopyOfTheSignedOriginal()
    {
        var path = BuildAgencyForm(usageRights: true);
        var before = await File.ReadAllBytesAsync(path);
        await using var document = await OpenedDocument.OpenAsync(_engine, path, null, default);
        Assert.False(SaveService.ChangesSignedContent(document));
        document.Session.Apply(new AddOverlayOperation(0, new RegionEraseDraft(10, 20, 40, 80, 0xffffffff)));
        Assert.True(SaveService.ChangesSignedContent(document));
        Assert.False(SaveService.CanSaveDirectWithOverlays(document));
        var error = await Assert.ThrowsAsync<Infrastructure.SaveFailedException>(() =>
            new SaveService(_engine).SaveAsAsync(document, path, false, default));
        Assert.Equal(Infrastructure.SaveFailure.SignedOriginal, error.Failure);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        document.Session.Undo();
        Assert.False(SaveService.ChangesSignedContent(document));
    }

    [Fact]
    public async Task StructuralEditOfSignedOriginalRequiresSeparateCopy()
    {
        var path = BuildAgencyForm(usageRights: true);
        var before = await File.ReadAllBytesAsync(path);
        await using var document = await OpenedDocument.OpenAsync(_engine, path, null, default);
        document.Session.Apply(new RotatePagesOperation(new[] { 1 }, 1));
        var error = await Assert.ThrowsAsync<Infrastructure.SaveFailedException>(() =>
            new SaveService(_engine).SaveAsAsync(document, path, false, default));
        Assert.Equal(Infrastructure.SaveFailure.SignedOriginal, error.Failure);
        Assert.True(document.Session.IsDirty);
        Assert.True(document.Session.History.CanUndo);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Repeated_Saves_Keep_One_Small_Revision_Each()
    {
        var path = BuildAgencyForm(usageRights: true);
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        var lengths = new List<long> { new FileInfo(path).Length };
        await using (document)
        {
            var handle = document.PrimaryHandle;
            Assert.True(await handle.InitFormsAsync(CancellationToken.None));
            foreach (var text in new[] { "A", "B" })
            {
                handle = document.PrimaryHandle;
                Assert.True(await handle.InitFormsAsync(CancellationToken.None));
                await Type(handle, VesselAt, text);
                await handle.FormKillFocusAsync(CancellationToken.None);
                var result = await new SaveService(_engine).SaveAsAsync(document, path, keepBackup: false, CancellationToken.None);
                Assert.True(result.SignaturesPreserved);
                lengths.Add(new FileInfo(path).Length);
            }
        }
        using var mu = new MuDocument(path);
        Assert.False(mu.IsRepaired);
        // Каждое сохранение — несколько килобайт, а не весь документ заново.
        Assert.All(lengths.Zip(lengths.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 1, 8 * 1024));
    }

    [Fact]
    public async Task Full_Rewrite_Keeps_Metadata_Readable_And_Drops_Broken_Reader_Rights()
    {
        var path = BuildAgencyForm(usageRights: true);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "rotated.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            Assert.True(await handle.InitFormsAsync(CancellationToken.None));
            await Type(handle, VesselAt, "ROTATED");
            await handle.FormKillFocusAsync(CancellationToken.None);
            // Поворот страницы — состав меняется, файл пишется заново целиком.
            document.Session.Apply(new RotatePagesOperation(new[] { 1 }, 1));
            var result = await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
            Assert.False(result.SignaturesPreserved);
        }

        using (var mu = new MuDocument(target))
        {
            Assert.False(mu.IsRepaired);
            Assert.Equal("null", mu.XrefGetKey(mu.PdfCatalog, "Perms").type);
            // PDFium пишет XMP незашифрованным в зашифрованный файл — читатель получил бы мусор.
            Assert.StartsWith("<?xpacket", mu.GetXmlMetadata());
        }
        await using var reopened = await _engine.OpenAsync(target, null, CancellationToken.None);
        Assert.NotEqual(0xFFFFFFFFu, await reopened.GetPermissionsAsync(CancellationToken.None));
        Assert.Equal("ROTATED", (await FieldValues(reopened))[FieldName]);
    }

    [Fact]
    public async Task Read_Only_Original_Still_Gets_One_Small_Revision()
    {
        // Вложение письма или файл с носителя часто только для чтения.
        var path = BuildAgencyForm(usageRights: true);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "from-mail.pdf");
        try
        {
            var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
            await using (document)
            {
                var handle = document.PrimaryHandle;
                Assert.True(await handle.InitFormsAsync(CancellationToken.None));
                await Type(handle, VesselAt, "From mail");
                await handle.FormKillFocusAsync(CancellationToken.None);
                await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
            }
            AssertStartsWith(path, target);
            Assert.InRange(CountObjects(File.ReadAllBytes(target)[(int)new FileInfo(path).Length..]), 2, 8);
            await AssertReadable(target, encrypted: true, "From mail", usageRights: true);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Saving_Without_Changes_Leaves_The_File_As_It_Was()
    {
        var path = BuildAgencyForm(usageRights: true);
        var original = File.ReadAllBytes(path);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "untouched.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
            await new SaveService(_engine).SaveCopyAsync(document, target, CancellationToken.None);
        // Ни одного изменения по смыслу — ни одной дописанной ревизии.
        Assert.Equal(original, File.ReadAllBytes(target));
    }

    /// <summary>Все виды шифрования стандартного обработчика и оба вида таблицы ссылок.</summary>
    public static TheoryData<int, bool> Encodings()
    {
        var data = new TheoryData<int, bool>();
        foreach (var encryption in new[] { Unencrypted, Rc4Bits40, Rc4Bits128, AesV2, AesV3 })
        {
            data.Add(encryption, false);
            data.Add(encryption, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public async Task Filled_Form_Is_Appended_Cleanly_With_Any_Encryption(int encryption, bool objectStreams)
    {
        var path = BuildAgencyForm(usageRights: true, encryption, objectStreams);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "filled.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            Assert.True(await handle.InitFormsAsync(CancellationToken.None));
            await Type(handle, VesselAt, "Sea Star");
            await handle.FormKillFocusAsync(CancellationToken.None);
            Assert.True((await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None))
                .SignaturesPreserved);
        }

        AssertStartsWith(path, target);
        Assert.InRange(CountObjects(File.ReadAllBytes(target)[(int)new FileInfo(path).Length..]), 2, 8);
        await AssertReadable(target, encrypted: encryption != Unencrypted, "Sea Star", usageRights: true);
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public async Task Rewritten_Form_Stays_Correct_With_Any_Encryption(int encryption, bool objectStreams)
    {
        var path = BuildAgencyForm(usageRights: true, encryption, objectStreams);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "rewritten.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            Assert.True(await handle.InitFormsAsync(CancellationToken.None));
            await Type(handle, VesselAt, "Sea Star");
            await handle.FormKillFocusAsync(CancellationToken.None);
            document.Session.Apply(new RotatePagesOperation(new[] { 1 }, 1));
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }
        await AssertReadable(target, encrypted: encryption != Unencrypted, "Sea Star", usageRights: false);
    }

    [Fact]
    public async Task Digital_Signature_Stays_Valid_After_Filling_The_Form()
    {
        // Подписывается исходная форма с классической таблицей ссылок — как
        // и в остальных тестах подписи (модуль подписи читает такие файлы).
        var dir = Path.GetDirectoryName(BuildAgencyForm(usageRights: false, Unencrypted, objectStreams: false))!;
        var path = Path.Combine(dir, "plain.pdf");
        var signed = Path.Combine(dir, "signed.pdf");
        using (var certificate = MakeSelfSigned())
            NexusPdf.Signing.PdfIncrementalSigner.Sign(path, signed, certificate, "", "");
        var target = Path.Combine(Path.GetDirectoryName(path)!, "signed-filled.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, signed, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            Assert.True(await handle.InitFormsAsync(CancellationToken.None));
            await Type(handle, VesselAt, "After signing");
            await handle.FormKillFocusAsync(CancellationToken.None);
            Assert.True((await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None))
                .SignaturesPreserved);
        }

        AssertStartsWith(signed, target);
        // Словарь подписи не повторён в дописанном: подпись одна и верна.
        var signature = Assert.Single(await NexusPdf.Signing.PdfSignatureInspector.InspectAsync(target, CancellationToken.None));
        Assert.True(signature.IsCryptoValid, signature.Error);
        Assert.False(signature.CoversWholeDocument);
        await AssertReadable(target, encrypted: false, "After signing", usageRights: false, xmp: false);
    }

    [Fact]
    public async Task Text_Added_On_A_Form_With_Reader_Rights_Drops_The_Rights_In_The_Same_Revision()
    {
        var path = BuildAgencyForm(usageRights: true);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "annotated.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            document.Session.Apply(new AddOverlayOperation(1, new TextOverlay("Received on board", 100, 100, 12, 0xFF000000, 0)));
            Assert.True((await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None))
                .SignaturesPreserved);
        }

        // Дописано, а не переписано; права Reader надпись на странице не
        // разрешают — они убраны, чтобы Reader не сообщал о нарушении.
        AssertStartsWith(path, target);
        await AssertReadable(target, encrypted: true, "value 0", usageRights: false);
        await using var reopened = await _engine.OpenAsync(target, null, CancellationToken.None);
        Assert.Contains("Received on board", await reopened.GetPageTextAsync(1, CancellationToken.None));
    }

    [Fact]
    public async Task Comments_And_Field_Values_Keep_The_Reader_Rights()
    {
        var path = BuildAgencyForm(usageRights: true);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "commented.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            Assert.True(await handle.InitFormsAsync(CancellationToken.None));
            await Type(handle, VesselAt, "With note");
            await handle.FormKillFocusAsync(CancellationToken.None);
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }
        await AssertReadable(target, encrypted: true, "With note", usageRights: true);
    }

    /// <summary>
    /// Файл читается без починки; шифрование, метаданные XMP и значение поля
    /// на месте; подпись прав Reader есть или убрана — как ожидается.
    /// </summary>
    private async Task AssertReadable(string path, bool encrypted, string vesselValue, bool usageRights, bool xmp = true)
    {
        using (var mu = new MuDocument(path))
        {
            Assert.False(mu.IsRepaired, "таблица ссылок не читается — Acrobat перестроил бы файл");
            if (xmp)
                Assert.StartsWith("<?xpacket", mu.GetXmlMetadata());
            Assert.Equal(usageRights ? "dict" : "null", mu.XrefGetKey(mu.PdfCatalog, "Perms").type);
            Assert.Equal(encrypted, mu.XrefGetKey(-1, "Encrypt").type != "null");
        }
        await using var reopened = await _engine.OpenAsync(path, null, CancellationToken.None);
        Assert.Equal(vesselValue, (await FieldValues(reopened))[FieldName]);
        Assert.Equal("value 7", (await FieldValues(reopened))["field7"]);
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 MakeSelfSigned()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Form Test", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
    }

    /// <summary>
    /// Форма как у ведомств: FieldCount текстовых полей с фоном /MK (числа
    /// вроде 0.279999, которые PDFium переписывает как 0.27999899), две
    /// страницы, XMP, AES-256 с пустым паролем на открытие, ссылки потоком.
    /// <paramref name="usageRights"/> — плюс /Perms /UR3, дописанные отдельной
    /// ревизией несжатым каталогом, как это делает Acrobat.
    /// </summary>
    private static string BuildAgencyForm(bool usageRights, int encryption = AesV3, bool objectStreams = true)
    {
        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var plain = Path.Combine(dir, "plain.pdf");
        File.WriteAllBytes(plain, BuildPlainForm());

        var path = Path.Combine(dir, "agency.pdf");
        using (var mu = new MuDocument(plain))
        {
            mu.SetXmlMetadata(Xmp);
            mu.Save(path, garbage: 1, encryption: encryption, userPW: "", ownerPW: encryption == Unencrypted ? null! : "agency",
                // Печать, копирование, комментарии, заполнение форм; без правки содержимого и сборки страниц.
                permissions: 4 | 16 | 32 | 256 | 512 | 2048, useObjstms: objectStreams ? 1 : 0);
        }
        if (!usageRights)
            return path;

        using (var mu = new MuDocument(path))
        {
            mu.XrefSetKey(mu.PdfCatalog, "Perms",
                "<</UR3 <</Type/Sig/Filter/Adobe.PPKLite/SubFilter/adbe.pkcs7.detached" +
                "/ByteRange[0 10 20 30]/Contents<3082>/Reference[<</TransformMethod/UR3" +
                "/TransformParams<</Type/TransformParams/V/2.2/Form[/FillIn/Add/Delete]>>>>]>>>>");
            mu.Save(path, incremental: 1, encryption: 0);
        }
        return path;
    }

    private static byte[] BuildPlainForm()
    {
        // 1 каталог, 2 страницы, 3–4 страницы, 5 шрифт, 6.. поля, за ними — их внешний вид.
        var objects = new List<string>();
        var firstAppearance = 6 + FieldCount;
        var fieldRefs = string.Join(" ", Enumerable.Range(0, FieldCount).Select(i => $"{6 + i} 0 R"));
        objects.Add("<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [" + fieldRefs + "] " +
                    "/DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv 5 0 R >> >> >> >>");
        objects.Add("<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>");
        objects.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [" + fieldRefs + "] " +
                    "/Resources << /Font << /Helv 5 0 R >> >> >>");
        objects.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        for (var i = 0; i < FieldCount; i++)
        {
            var name = i == 0 ? FieldName : "field" + i.ToString(CultureInfo.InvariantCulture);
            var top = 733.837 - i * 22;
            var rect = FormattableString.Invariant($"[60 {top - 20:0.###} 300 {top:0.###}]");
            // Как у настоящих бланков: внешний вид уже есть, фон — числами с «хвостом».
            objects.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T ({name}) /V (value {i}) /F 4 " +
                        $"/Rect {rect} /DA (/Helv 0 Tf 0 g) /MK << /BG [0.279999 0.0800018 0 0] >> " +
                        $"/AP << /N {firstAppearance + i} 0 R >> >>");
        }
        for (var i = 0; i < FieldCount; i++)
        {
            var content = $"0.279999 0.0800018 0 0 k 0 0 240 20 re f /Tx BMC q BT 0 g /Helv 12 Tf 2 5 Td (value {i}) Tj ET Q EMC";
            objects.Add("<< /Type /XObject /Subtype /Form /BBox [0 0 240 20] /Resources << /Font << /Helv 5 0 R >> >> " +
                        $"/Length {content.Length} >>\nstream\n{content}\nendstream");
        }

        var buffer = new MemoryStream();
        void WriteRaw(string s) => buffer.Write(Encoding.ASCII.GetBytes(s));
        WriteRaw("%PDF-1.7\n");
        var offsets = new long[objects.Count + 1];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = buffer.Position;
            WriteRaw($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = buffer.Position;
        WriteRaw($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
            WriteRaw($"{offsets[i]:0000000000} 00000 n \n");
        WriteRaw($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return buffer.ToArray();
    }

    private static void AssertStartsWith(string prefixPath, string path)
    {
        var prefix = File.ReadAllBytes(prefixPath);
        var whole = File.ReadAllBytes(path);
        Assert.True(whole.Length >= prefix.Length && whole.AsSpan(0, prefix.Length).SequenceEqual(prefix),
            "исходные байты изменены — подписи и права Reader нарушены");
    }

    private static int CountObjects(byte[] revision) =>
        System.Text.RegularExpressions.Regex.Matches(Encoding.Latin1.GetString(revision), @"\d+ 0 obj\b").Count;

    private static async Task Type(IPdfDocumentHandle doc, (double X, double Y) at, string text)
    {
        await doc.FormClickAsync(0, 0, at.X, at.Y, CancellationToken.None);
        // Прежнее значение стирается целиком: курсор встаёт туда, куда щёлкнули.
        await doc.FormKeyDownAsync(0x23 /* End */, false, CancellationToken.None);
        for (var i = 0; i < 40; i++)
            await doc.FormCharAsync('\b', CancellationToken.None);
        foreach (var c in text)
            await doc.FormCharAsync(c, CancellationToken.None);
    }

    private static async Task<Dictionary<string, string>> FieldValues(IPdfDocumentHandle doc) =>
        (await doc.GetAnnotationsAsync(0, CancellationToken.None))
            .Where(a => a.Subtype == 20 && a.Author.Length > 0)
            .GroupBy(a => a.Author)
            .ToDictionary(g => g.Key, g => g.First().Value);
}
