using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Подготовка формы к заполнению заранее, пока человек смотрит документ.
///
/// Большая анкета (SF-86: 136 страниц, тысячи полей) переходила в режим
/// заполнения секунды: чтение скриптов формы, песочница pdf.js, разбор
/// XFA-части гибридной формы. Ничто из этого не нужно делать на потоке
/// движка: файл открывается своей копией на фоновом потоке, из неё
/// читаются скрипты и пакеты XFA, затем песочница и разбор XFA идут
/// параллельно. На поток движка остаётся сверка значений и подключение.
/// </summary>
internal static class MuPdfFormPreparation
{
    /// <summary>
    /// null — копия файла не совпала с документом движка (файл заменили на
    /// диске) или не открылась: всё готовится обычным путём.
    /// </summary>
    public static PreparedForm? Run(string path, string? password, int objectCount, int pageCount, bool xfa,
        IFormScriptRuntimeFactory? scripts)
    {
        FormScriptDocument? data = null;
        List<MuPdfXfaHybrid.Packet>? packets = null;
        try
        {
            using var source = MuPdfSource.Open(path, password);
            if (mupdf.mupdf.pdf_xref_len(source.Pdf) != objectCount || mupdf.mupdf.pdf_count_pages(source.Pdf) != pageCount)
                return null;
            if (xfa)
            {
                try { packets = MuPdfXfaHybrid.ReadPackets(source.Pdf); }
                catch (FormatException) { packets = null; }   // ошибку покажет обычный путь
            }
            if (scripts != null)
                data = MuPdfFormScriptSource.Read(source.Pdf);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Форма не подготовлена заранее: " + ex.Message);
            return null;
        }

        var parsing = packets == null ? null : Background.Run(() => MuPdfXfaHybrid.Parse(packets));
        var prepared = PrepareScripts(data, scripts);
        MuPdfXfaHybrid.Parsed? parsed = null;
        try
        {
            parsed = parsing?.GetAwaiter().GetResult();
        }
        catch (FormatException)
        {
            // Испорченная XFA-часть: обычный путь разберёт её снова и скажет почему.
        }
        return new PreparedForm(parsed, prepared);
    }

    private static PreparedFormScripts? PrepareScripts(FormScriptDocument? data, IFormScriptRuntimeFactory? factory)
    {
        if (factory == null) return null;
        if (data is not { HasScripts: true }) return new PreparedFormScripts(null, null);
        try
        {
            return new PreparedFormScripts(data, factory.Create(data));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Песочница скриптов формы не создана: " + ex.Message);
            return new PreparedFormScripts(data, null);
        }
    }
}

/// <summary>
/// Форма, подготовленная заранее. <see cref="Xfa"/> null — разобрать XFA
/// обычным путём; <see cref="Scripts"/> null — скрипты обычным путём.
/// </summary>
internal sealed record PreparedForm(MuPdfXfaHybrid.Parsed? Xfa, PreparedFormScripts? Scripts)
{
    /// <summary>Песочница так и не понадобилась.</summary>
    public void DisposeUnused() => Scripts?.Runtime?.Dispose();
}

/// <summary>
/// Скрипты формы: прочитанная структура (null — скриптов нет) и песочница со
/// значениями полей из файла (null — скрипты выключены или песочница не
/// создалась).
/// </summary>
internal sealed record PreparedFormScripts(FormScriptDocument? Data, IFormScriptRuntime? Runtime);
