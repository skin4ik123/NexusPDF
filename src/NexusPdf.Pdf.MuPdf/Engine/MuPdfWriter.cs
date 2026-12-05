using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Как записывать документ.</summary>
internal enum MuPdfSaveMode
{
    /// <summary>Полная перезапись (неиспользуемые объекты выбрасываются).</summary>
    Full,

    /// <summary>
    /// Дописать к исходным байтам только изменённые объекты — подписи остаются
    /// целы. Своё у MuPDF: ни переписанных заново неизменённых объектов, ни
    /// неполной таблицы ссылок, которые у PDFium приходилось чинить вдогонку.
    /// </summary>
    Incremental,

    /// <summary>Полная перезапись без шифрования (для перешифровки другим паролем).</summary>
    Decrypted,
}

/// <summary>
/// Запись документов на диск.
///
/// Открытый документ сам НИКОГДА не записывается. MuPDF после записи считает,
/// что файл документа теперь — записанный: дописанная ревизия становится
/// «сохранённой», а следующая дописывается уже к ней, со ссылкой /Prev внутрь
/// файла, которого у программы нет (сохранения идут во временные файлы, а
/// открытый файл не меняется). Второе сохранение того же документа дало бы
/// битый PDF. Поэтому изменения открытого документа переносятся в свежую
/// копию над теми же байтами, и записывается копия: открытый документ остаётся
/// «открытым файлом плюс все правки сессии», сколько бы раз его ни сохраняли.
/// </summary>
internal static class MuPdfWriter
{
    /// <summary>Записать изменения открытого документа, не меняя его самого.</summary>
    /// <param name="prepare">Что дописать в копию перед записью (данные формы, которых нет в объектах документа).</param>
    public static void SaveLive(MuPdfSource live, string? password, string targetPath, MuPdfSaveMode mode,
        Action<PdfDocument>? prepare = null)
    {
        if (mupdf.mupdf.pdf_was_repaired(live.Pdf) != 0)
        {
            SaveRepaired(live, password, targetPath, mode, prepare);
            return;
        }

        using var copy = live.Reopen(password);
        // Копия перестраивается (если файл того требует) до переноса правок, а не после.
        copy.Settle();
        ReplicateChanges(live.Pdf, copy.Pdf);
        prepare?.Invoke(copy.Pdf);
        Save(copy.Pdf, targetPath, mode, live);
    }

    /// <summary>
    /// Файл чинился при открытии: дописывать не к чему, а копия над теми же
    /// байтами перестроилась бы иначе, и номера объектов разошлись бы. Сам
    /// документ записывается как есть (без чистки мусора, чтобы MuPDF не
    /// перестраивал его в памяти) в память, а данные формы ложатся уже на
    /// копию, открытую оттуда: пароль, набранный в поле, в файл не идёт, но и
    /// из открытого документа не пропадает. Не во временный файл — в нём
    /// пароль оказался бы на диске.
    /// </summary>
    private static void SaveRepaired(MuPdfSource live, string? password, string targetPath, MuPdfSaveMode mode,
        Action<PdfDocument>? prepare)
    {
        if (prepare == null)
        {
            Write(live.Pdf, targetPath, mode == MuPdfSaveMode.Decrypted ? "decrypt" : "");
            return;
        }

        using var copy = WrittenCopy(live.Pdf, password);
        prepare(copy.Pdf);
        Save(copy.Pdf, targetPath, mode == MuPdfSaveMode.Decrypted ? MuPdfSaveMode.Decrypted : MuPdfSaveMode.Full, null);
    }

    /// <summary>Документ, записанный в память как есть (шифрование остаётся), и открытый оттуда заново.</summary>
    private static MuPdfSource WrittenCopy(PdfDocument doc, string? password)
    {
        var buffer = mupdf.mupdf.fz_new_buffer(1 << 20);
        try
        {
            MuPdfLookFonts.Embed(doc);
            using (var output = new FzOutput(buffer))
            {
                using var options = new PdfWriteOptions();
                mupdf.mupdf.pdf_write_document(doc, output, options);
                mupdf.mupdf.fz_close_output(output);
            }
            return MuPdfSource.FromBuffer(buffer, password);
        }
        catch (Exception ex)
        {
            buffer.Dispose();
            if (ex is PdfEngineException or OperationCanceledException)
                throw;
            throw new PdfEngineException($"Не удалось записать PDF ({ex.Message}).", ex);
        }
    }

    /// <summary>
    /// Записать документ, который после записи не нужен (рабочая копия, новый
    /// документ сборки): MuPDF волен менять его в памяти как угодно.
    /// </summary>
    public static void Save(PdfDocument doc, string targetPath, MuPdfSaveMode mode, MuPdfSource? original)
    {
        if (mode == MuPdfSaveMode.Incremental &&
            (original == null || mupdf.mupdf.pdf_can_be_saved_incrementally(doc) == 0))
        {
            // Файл при открытии чинился: дописывать не к чему, такой файл
            // можно только переписать.
            mode = MuPdfSaveMode.Full;
        }

        if (mode == MuPdfSaveMode.Incremental)
        {
            using (var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
                original!.CopyTo(output);
            // Ничего не менялось — файл и есть исходные байты, без пустой ревизии.
            if (mupdf.mupdf.pdf_has_unsaved_changes(doc) != 0)
                Write(doc, targetPath, "incremental");
            else
                Flush(targetPath);
            return;
        }

        // Подпись прав Reader (/Perms /UR3) после перезаписи заведомо нарушена:
        // с ней Reader сообщает, что документ изменён, и отключает форму.
        // Без неё форма открывается как обычная.
        RemoveUsageRights(doc);
        // Объекты документа из файла к этому времени все прочитаны (MuPdfSource.Settle):
        // просмотр ниже и сама запись читают их без риска перестройки. Если же она
        // всё-таки случилась, правки в файл не попали — такой файл не выдаётся за готовый.
        var repaired = mupdf.mupdf.pdf_was_repaired(doc) != 0;
        IsolateHexFilters(doc);
        Write(doc, targetPath, mode == MuPdfSaveMode.Decrypted ? "garbage,compress,decrypt" : "garbage,compress");
        if (!repaired && mupdf.mupdf.pdf_was_repaired(doc) != 0)
        {
            File.Delete(targetPath);
            throw new PdfEngineException(
                "Файл повреждён: при записи пришлось восстанавливать его структуру, и правки не сохранились бы.");
        }
    }

    /// <summary>
    /// Потокам с фильтрами [/ASCIIHexDecode …] — собственные массивы /Filter и
    /// /DecodeParms одной длины. При сжатии MuPDF снимает шестнадцатеричный
    /// фильтр, удаляя первый элемент прямо из массивов документа: на пустом
    /// /DecodeParms запись обрывается («index out of bounds»), а массив, общий
    /// для нескольких потоков (косвенная ссылка), после первого потока
    /// описывает остальные неверно — они попадают в файл нечитаемыми.
    /// </summary>
    private static void IsolateHexFilters(PdfDocument doc)
    {
        var length = mupdf.mupdf.pdf_xref_len(doc);
        for (var num = 1; num < length; num++)
        {
            if (mupdf.mupdf.pdf_obj_num_is_stream(doc, num) == 0)
                continue;
            var dict = mupdf.mupdf.pdf_load_object(doc, num);
            var filters = mupdf.mupdf.pdf_dict_gets(dict, "Filter");
            var count = mupdf.mupdf.pdf_is_array(filters) != 0 ? mupdf.mupdf.pdf_array_len(filters) : 0;
            if (count == 0 || mupdf.mupdf.pdf_to_name(mupdf.mupdf.pdf_array_get(filters, 0)) != "ASCIIHexDecode")
                continue;

            var ownFilters = Literal(doc, mupdf.mupdf.pdf_resolve_indirect(filters), false, 0);

            var parms = mupdf.mupdf.pdf_dict_gets(dict, "DecodeParms");
            if (mupdf.mupdf.pdf_is_array(parms) != 0)
            {
                // Параметров нет — пустой словарь: для фильтра это одно и то же.
                var ownParms = mupdf.mupdf.pdf_new_array(doc, count);
                for (var i = 0; i < count; i++)
                {
                    var entry = mupdf.mupdf.pdf_array_get(parms, i);
                    mupdf.mupdf.pdf_array_push(ownParms, mupdf.mupdf.pdf_is_dict(entry) != 0
                        ? Literal(doc, entry, false, 0)
                        : mupdf.mupdf.pdf_new_dict(doc, 0));
                }
                mupdf.mupdf.pdf_dict_puts(dict, "DecodeParms", ownParms);
            }
            mupdf.mupdf.pdf_dict_puts(dict, "Filter", ownFilters);
        }
    }

    private static void Write(PdfDocument doc, string targetPath, string options)
    {
        try
        {
            // Набранное кириллицей и по-гречески читается не только этой программой.
            MuPdfLookFonts.Embed(doc);
            using var writeOptions = new PdfWriteOptions();
            if (options.Length > 0)
                mupdf.mupdf.pdf_parse_write_options(writeOptions, options);
            mupdf.mupdf.pdf_save_document(doc, targetPath, writeOptions);
        }
        catch (Exception ex) when (ex is not PdfEngineException and not OperationCanceledException)
        {
            throw new PdfEngineException($"Не удалось записать PDF ({ex.Message}).", ex);
        }
        Flush(targetPath);
    }

    /// <summary>
    /// MuPDF закрывает файл без сброса на диск; сохранение обязано пережить
    /// выключение питания сразу после «Готово».
    /// </summary>
    private static void Flush(string targetPath)
    {
        using var written = new FileStream(targetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        written.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Все объекты, изменённые, созданные или удалённые в <paramref name="source"/>
    /// с момента открытия, — в <paramref name="target"/>, открытый из тех же
    /// байтов. Номера объектов у обоих одинаковы, поэтому ссылки переносятся
    /// как есть.
    /// </summary>
    internal static void ReplicateChanges(PdfDocument source, PdfDocument target)
    {
        if (mupdf.mupdf.pdf_count_unsaved_versions(source) == 0)
            return;
        var length = mupdf.mupdf.pdf_xref_len(source);
        for (var num = 1; num < length; num++)
        {
            if (mupdf.mupdf.pdf_xref_is_incremental(source, num) == 0)
                continue;
            while (mupdf.mupdf.pdf_xref_len(target) <= num)
                mupdf.mupdf.pdf_create_object(target);
            if (mupdf.mupdf.pdf_object_exists(source, num) == 0)
            {
                mupdf.mupdf.pdf_delete_object(target, num);
                continue;
            }
            var obj = mupdf.mupdf.pdf_load_object(source, num);
            var isStream = mupdf.mupdf.pdf_obj_num_is_stream(source, num) != 0;
            mupdf.mupdf.pdf_update_object(target, num, Literal(target, obj, isStream, 0));
            if (isStream)
            {
                // Данные — как есть, со своими фильтрами; шифрует MuPDF при записи.
                using var raw = mupdf.mupdf.pdf_load_raw_stream_number(source, num);
                using var reference = mupdf.mupdf.pdf_new_indirect(target, num, 0);
                mupdf.mupdf.pdf_update_stream(target, reference, raw, 1);
            }
        }

        // Ключи концевика, которые правка документа может заменить.
        foreach (var key in new[] { "Root", "Info" })
        {
            var value = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(source), key);
            var current = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(target), key);
            if (mupdf.mupdf.pdf_is_indirect(value) != 0 &&
                mupdf.mupdf.pdf_to_num(value) != mupdf.mupdf.pdf_to_num(current))
            {
                mupdf.mupdf.pdf_dict_puts(mupdf.mupdf.pdf_trailer(target), key,
                    mupdf.mupdf.pdf_new_indirect(target, mupdf.mupdf.pdf_to_num(value), mupdf.mupdf.pdf_to_gen(value)));
            }
        }
    }

    /// <summary>Копия значения с теми же номерами косвенных ссылок.</summary>
    private static PdfObj Literal(PdfDocument target, PdfObj value, bool isStreamDict, int depth)
    {
        if (depth > 512)
            throw new PdfEngineException("Слишком глубокая вложенность объектов документа.");
        if (mupdf.mupdf.pdf_is_indirect(value) != 0)
            return mupdf.mupdf.pdf_new_indirect(target, mupdf.mupdf.pdf_to_num(value), mupdf.mupdf.pdf_to_gen(value));
        if (mupdf.mupdf.pdf_is_dict(value) != 0)
        {
            var count = mupdf.mupdf.pdf_dict_len(value);
            var dict = mupdf.mupdf.pdf_new_dict(target, count);
            for (var i = 0; i < count; i++)
            {
                // Ключ — тем же объектом-именем: имя в PDF — байты, а не текст,
                // и через строку имя не в UTF-8 («Да» в Windows-1251) не проходит.
                var key = mupdf.mupdf.pdf_dict_get_key(value, i);
                if (isStreamDict && mupdf.mupdf.pdf_to_name(key) == "Length")
                    continue; // длину пишет MuPDF по данным
                mupdf.mupdf.pdf_dict_put(dict, key, Literal(target, mupdf.mupdf.pdf_dict_get_val(value, i), false, depth + 1));
            }
            return dict;
        }
        if (mupdf.mupdf.pdf_is_array(value) != 0)
        {
            var count = mupdf.mupdf.pdf_array_len(value);
            var array = mupdf.mupdf.pdf_new_array(target, count);
            for (var i = 0; i < count; i++)
                mupdf.mupdf.pdf_array_push(array, Literal(target, mupdf.mupdf.pdf_array_get(value, i), false, depth + 1));
            return array;
        }
        return mupdf.mupdf.pdf_graft_object(target, value);
    }

    /// <summary>Убирает подпись прав Reader (UR3, и старую UR) из каталога.</summary>
    internal static void RemoveUsageRights(PdfDocument doc)
    {
        var root = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(doc), "Root");
        var perms = mupdf.mupdf.pdf_dict_gets(root, "Perms");
        if (mupdf.mupdf.pdf_is_dict(perms) == 0)
            return;
        var hasRights = !MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(perms, "UR3")) ||
                        !MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(perms, "UR"));
        if (!hasRights)
            return;
        mupdf.mupdf.pdf_dict_dels(perms, "UR3");
        mupdf.mupdf.pdf_dict_dels(perms, "UR");
        if (mupdf.mupdf.pdf_dict_len(perms) == 0)
            mupdf.mupdf.pdf_dict_dels(root, "Perms");
    }
}
