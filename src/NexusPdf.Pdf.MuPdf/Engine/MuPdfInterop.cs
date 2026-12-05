using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Аффинная матрица PDF (a b c d e f) в double: вся геометрия движка
/// считается здесь, без обращений к нативным объектам на каждую точку.
/// Точка — вектор-строка: (x, y) · M.
/// </summary>
internal readonly record struct Affine(double A, double B, double C, double D, double E, double F)
{
    public static Affine Identity { get; } = new(1, 0, 0, 1, 0, 0);

    public static Affine Scale(double sx, double sy) => new(sx, 0, 0, sy, 0, 0);

    public static Affine Translate(double tx, double ty) => new(1, 0, 0, 1, tx, ty);

    public static Affine From(FzMatrix m) => new(m.a, m.b, m.c, m.d, m.e, m.f);

    public static Affine From(fz_matrix m) => new(m.a, m.b, m.c, m.d, m.e, m.f);

    public FzMatrix ToFz() => new((float)A, (float)B, (float)C, (float)D, (float)E, (float)F);

    /// <summary>Сначала this, потом <paramref name="next"/>.</summary>
    public Affine Then(Affine next) => new(
        A * next.A + B * next.C,
        A * next.B + B * next.D,
        C * next.A + D * next.C,
        C * next.B + D * next.D,
        E * next.A + F * next.C + next.E,
        E * next.B + F * next.D + next.F);

    public Affine Invert()
    {
        var det = A * D - B * C;
        if (Math.Abs(det) < 1e-12)
            return Identity;
        return new Affine(
            D / det, -B / det, -C / det, A / det,
            (C * F - D * E) / det, (B * E - A * F) / det);
    }

    public (double X, double Y) Apply(double x, double y) => (x * A + y * C + E, x * B + y * D + F);

    /// <summary>Рамка образа прямоугольника.</summary>
    public (double X0, double Y0, double X1, double Y1) ApplyRect(double x0, double y0, double x1, double y1)
    {
        var (ax, ay) = Apply(x0, y0);
        var (bx, by) = Apply(x1, y0);
        var (cx, cy) = Apply(x0, y1);
        var (dx, dy) = Apply(x1, y1);
        return (Math.Min(Math.Min(ax, bx), Math.Min(cx, dx)), Math.Min(Math.Min(ay, by), Math.Min(cy, dy)),
                Math.Max(Math.Max(ax, bx), Math.Max(cx, dx)), Math.Max(Math.Max(ay, by), Math.Max(cy, dy)));
    }

    /// <summary>
    /// Пространство страницы MuPDF (уже повёрнутое /Rotate, ось Y вниз,
    /// начало в левом верхнем углу) → отображаемые пункты с добавочным
    /// поворотом на <paramref name="quarters"/> четвертей по часовой.
    /// </summary>
    public static Affine PageToDisplayed(int quarters, double width, double height) =>
        (((quarters % 4) + 4) % 4) switch
        {
            1 => new Affine(0, 1, -1, 0, height, 0),
            2 => new Affine(-1, 0, 0, -1, width, height),
            3 => new Affine(0, -1, 1, 0, 0, width),
            _ => Identity,
        };
}

/// <summary>Мелкие мосты к низкоуровневому биндингу MuPDF.</summary>
internal static class MuPdfInterop
{
    private static readonly ConstructorInfo BytePointer =
        typeof(SWIGTYPE_p_unsigned_char).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, null, [typeof(IntPtr), typeof(bool)], null)
        ?? throw new PdfEngineException("Биндинг MuPDF изменился: нет конструктора указателя на байты.");

    /// <summary>Нативный указатель на байты (для данных, которые MuPDF читает, но не владеет).</summary>
    public static SWIGTYPE_p_unsigned_char Pointer(IntPtr address) =>
        (SWIGTYPE_p_unsigned_char)BytePointer.Invoke([address, false]);

    private static readonly ConstructorInfo VoidPointerCtor =
        typeof(SWIGTYPE_p_void).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, null, [typeof(IntPtr), typeof(bool)], null)
        ?? throw new PdfEngineException("Биндинг MuPDF изменился: нет конструктора нетипизированного указателя.");

    private static readonly FieldInfo PathWalkerPointer =
        typeof(fz_path_walker).GetField("swigCPtr", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new PdfEngineException("Биндинг MuPDF изменился: нет указателя структуры обхода пути.");

    /// <summary>
    /// Аргумент для fz_walk_path с обходчиком-наследником FzPathWalker2: его
    /// нативные переходники находят объект по адресу самой структуры обхода
    /// (указатель на объект лежит сразу за таблицей функций). С null процесс падает.
    /// </summary>
    public static SWIGTYPE_p_void WalkerArgument(FzPathWalker2 walker)
    {
        var handle = (HandleRef)PathWalkerPointer.GetValue(walker.m_internal)!;
        return (SWIGTYPE_p_void)VoidPointerCtor.Invoke([handle.Handle, false]);
    }

    public static byte[] Bytes(FzBuffer buffer) => MuPDF.NET.Utils.BinFromBuffer(buffer) ?? [];

    public static FzBuffer Buffer(byte[] data) => MuPDF.NET.Utils.BufferFromBytes(data);

    public static bool IsNull(PdfObj? obj) => obj == null || obj.m_internal == null || mupdf.mupdf.pdf_is_null(obj) != 0;

    public static PdfObj Name(string name) => new(name);

    // ----- Обработчик рисования -----

    private static readonly MethodInfo RunProcessorImport =
        Type.GetType("mupdf.mupdfPINVOKE, " + typeof(PdfObj).Assembly.FullName)
            ?.GetMethod("pdf_new_run_processor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new PdfEngineException("Биндинг MuPDF изменился: нет функции создания обработчика рисования.");

    private static readonly Lazy<IntPtr> RunProcessorExport = new(() =>
    {
        var import = RunProcessorImport.GetCustomAttribute<DllImportAttribute>()
                     ?? throw new PdfEngineException("Биндинг MuPDF изменился: функция создания обработчика не из библиотеки.");
        var library = NativeLibrary.Load(import.Value, typeof(PdfObj).Assembly, null);
        return NativeLibrary.GetExport(library, import.EntryPoint ?? RunProcessorImport.Name);
    });

    private static readonly ConstructorInfo ProcessorCtor =
        typeof(PdfProcessor).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, null, [typeof(IntPtr), typeof(bool)], null)
        ?? throw new PdfEngineException("Биндинг MuPDF изменился: нет конструктора обработчика рисования.");

    private static readonly Type PendingException =
        RunProcessorImport.DeclaringType!.GetNestedType("SWIGPendingException", BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new PdfEngineException("Биндинг MuPDF изменился: нет передачи ошибок из MuPDF.");

    private static readonly ConcurrentDictionary<Type, FieldInfo> NativePointers = new();

    // Строки назначения — свои, на всё время работы программы (не освобождаются).
    private static readonly ConcurrentDictionary<string, IntPtr> Usages = new(StringComparer.Ordinal);

    /// <summary>
    /// pdf_new_run_processor — с назначением («View», «Print»), которое
    /// переживает вызов. MuPDF строку назначения не копирует: запоминает
    /// указатель и читает по нему всё время рисования. Обёртка же отдаёт ему
    /// временную копию строки .NET, освобождаемую сразу после вызова, — и
    /// назначение у обработчика оказывалось мусором: правила слоя для экрана
    /// и для печати (/Usage, ViewState и PrintState) у аннотаций не действовали.
    /// </summary>
    public static unsafe PdfProcessor NewRunProcessor(PdfDocument doc, FzDevice device, FzMatrix ctm, int structParent,
        string usage, PdfGstate gstate, FzDefaultColorspaces colorspaces, FzCookie cookie, PdfGstate fill, PdfGstate stroke)
    {
        var create = (delegate* unmanaged<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)
            RunProcessorExport.Value;
        var pointer = create(NativePointer(doc), NativePointer(device), NativePointer(ctm), structParent,
            Usages.GetOrAdd(usage, static name => Marshal.StringToCoTaskMemUTF8(name)),
            NativePointer(gstate), NativePointer(colorspaces), NativePointer(cookie), NativePointer(fill), NativePointer(stroke));
        GC.KeepAlive(doc);
        GC.KeepAlive(device);
        GC.KeepAlive(ctm);
        GC.KeepAlive(gstate);
        GC.KeepAlive(colorspaces);
        GC.KeepAlive(cookie);
        GC.KeepAlive(fill);
        GC.KeepAlive(stroke);
        if (PendingException.GetProperty("Pending")?.GetValue(null) is true &&
            PendingException.GetMethod("Retrieve")?.Invoke(null, null) is Exception error)
            throw error;
        return (PdfProcessor)ProcessorCtor.Invoke([pointer, true]);
    }

    /// <summary>
    /// Адрес нативного объекта за обёрткой биндинга — как объекта типа
    /// <typeparamref name="T"/>, которого ждёт функция. У обёртки-наследника
    /// (своё устройство рисования) свой указатель — на объект наследника, и
    /// функции, ждущей базовый тип, он не годится.
    /// </summary>
    private static IntPtr NativePointer<T>(T wrapper) where T : class
    {
        var field = NativePointers.GetOrAdd(typeof(T), static type =>
            type.GetField("swigCPtr", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            ?? throw new PdfEngineException($"Биндинг MuPDF изменился: у {type.Name} нет указателя на объект."));
        return ((HandleRef)field.GetValue(wrapper)!).Handle;
    }

    /// <summary>
    /// Имя PDF из его записи («/A#E9»). Так получается имя с любыми байтами:
    /// из строки .NET выходит только имя-текст в UTF-8.
    /// </summary>
    /// <param name="owner">Любой объект того же документа.</param>
    public static PdfObj ParsedName(PdfObj owner, string token)
    {
        using var buffer = Buffer(Encoding.ASCII.GetBytes(token + " "));
        using var stream = mupdf.mupdf.fz_open_buffer(buffer);
        using var lex = new PdfLexbuf(SmallLexbuf);
        return mupdf.mupdf.pdf_parse_stm_obj(mupdf.mupdf.pdf_get_bound_document(owner), stream, lex);
    }

    // PDF_LEXBUF_SMALL: размер буфера обычного разборщика MuPDF.
    private const int SmallLexbuf = 256;

    /// <summary>
    /// Байты строки PDF как есть; пусто — это не строка. Строка PDF — байты, а
    /// не текст: pdf_to_str_buf отдаёт её строкой .NET, обрезанной на первом
    /// нуле и с байтами старше 0x7F, разобранными как UTF-8. Поэтому строка
    /// печатается ASCII-записью и разбирается обратно.
    /// </summary>
    public static byte[] StringBytes(PdfObj obj)
    {
        if (mupdf.mupdf.pdf_is_string(obj) == 0)
            return [];
        var buffer = mupdf.mupdf.fz_new_buffer(Math.Max(16, mupdf.mupdf.pdf_to_str_len(obj) * 2 + 2));
        using (var output = new FzOutput(buffer))
        {
            mupdf.mupdf.pdf_print_obj(output, obj, 1, 1);
            output.fz_close_output();
        }
        return PdfObjectText.Parse(Encoding.Latin1.GetString(Bytes(buffer))) is PdfScalar scalar &&
               PdfObjectText.StringBytes(scalar) is { } bytes
            ? bytes
            : [];
    }

    public static PdfObj Get(PdfObj dict, string key) => mupdf.mupdf.pdf_dict_gets(dict, key);

    public static string NameOf(PdfObj dict, string key)
    {
        var value = Get(dict, key);
        return mupdf.mupdf.pdf_is_name(value) != 0 ? mupdf.mupdf.pdf_to_name(value) : "";
    }

    /// <summary>Текстовая строка PDF (PDFDocEncoding или UTF-16BE) как текст; пусто, если ключа нет.</summary>
    public static string TextOf(PdfObj dict, string key)
    {
        var value = Get(dict, key);
        if (mupdf.mupdf.pdf_is_string(value) != 0)
            return mupdf.mupdf.pdf_to_text_string(value) ?? "";
        // Значение поля может быть потоком (длинный текст) или именем (флажок).
        if (mupdf.mupdf.pdf_is_name(value) != 0)
            return mupdf.mupdf.pdf_to_name(value);
        if (mupdf.mupdf.pdf_is_stream(value) != 0)
            return Encoding.UTF8.GetString(Bytes(mupdf.mupdf.pdf_load_stream(value)));
        return "";
    }

    /// <summary>Прямоугольник из массива PDF; null, если это не массив из четырёх чисел.</summary>
    public static (double X0, double Y0, double X1, double Y1)? RectOf(PdfObj dict, string key)
    {
        var array = Get(dict, key);
        if (mupdf.mupdf.pdf_is_array(array) == 0 || mupdf.mupdf.pdf_array_len(array) < 4)
            return null;
        var r = mupdf.mupdf.pdf_to_rect(array);
        return (Math.Min(r.x0, r.x1), Math.Min(r.y0, r.y1), Math.Max(r.x0, r.x1), Math.Max(r.y0, r.y1));
    }
}

/// <summary>
/// Открытый файл PDF: отображение файла в память и документ MuPDF поверх него.
///
/// Файл читается через отображение, а не по пути: страницы файла ОС подгружает
/// лениво, большой PDF не копируется в память процесса, а открытие с
/// FileShare.Delete позволяет сохранять документ «в себя» (замена файла
/// переименованием), пока он открыт.
/// </summary>
internal sealed unsafe class MuPdfSource : IDisposable
{
    private readonly MemoryMappedFile? _map;
    private readonly MemoryMappedViewAccessor? _view;
    private readonly bool _pointerAcquired;
    // Буфер держит указатель на отображение: живёт столько же, сколько документ.
    private readonly FzBuffer _buffer;
    // Второй документ над тем же буфером (см. Reopen): буфер и байты — родителя.
    private readonly MuPdfSource? _parent;

    public FzDocument Document { get; }
    public PdfDocument Pdf { get; }
    public long Length { get; }

    /// <summary>Чем открыт: 0 — ничем (не открыт), 1 — пароль не нужен, 2 — пароль пользователя, 4 — владельца.</summary>
    public int Authentication { get; }

    private MuPdfSource(MemoryMappedFile? map, MemoryMappedViewAccessor? view, bool pointerAcquired,
        FzBuffer buffer, FzDocument document, PdfDocument pdf, long length, int authentication,
        MuPdfSource? parent = null)
    {
        _parent = parent;
        _map = map;
        _view = view;
        _pointerAcquired = pointerAcquired;
        _buffer = buffer;
        Document = document;
        Pdf = pdf;
        Length = length;
        Authentication = authentication;
    }

    /// <exception cref="PdfPasswordRequiredException">нужен пароль или пароль неверен</exception>
    /// <exception cref="PdfCorruptedException">файл не открывается как PDF</exception>
    public static MuPdfSource Open(string path, string? password)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        MemoryMappedFile? map = null;
        MemoryMappedViewAccessor? view = null;
        var acquired = false;
        try
        {
            var length = stream.Length;
            if (length == 0)
                throw new PdfCorruptedException("Файл пуст.");
            if (length > uint.MaxValue)
                throw new PdfEngineException("Файлы крупнее 4 ГБ не поддерживаются.");

            map = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read,
                HandleInheritability.None, leaveOpen: false);
            view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* start = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
            acquired = true;

            var buffer = mupdf.mupdf.fz_new_buffer_from_shared_data(MuPdfInterop.Pointer((IntPtr)start), (uint)length);
            var (document, pdf, auth) = OpenBuffer(buffer, password);
            return new MuPdfSource(map, view, acquired, buffer, document, pdf, length, auth);
        }
        catch
        {
            if (acquired)
                view!.SafeMemoryMappedViewHandle.ReleasePointer();
            view?.Dispose();
            map?.Dispose();
            if (map == null)
                stream.Dispose();
            throw;
        }
    }

    /// <summary>Документ из байтов в памяти (одностраничные копии, временные сборки).</summary>
    public static MuPdfSource FromBytes(byte[] data, string? password) =>
        FromBuffer(MuPdfInterop.Buffer(data), password);

    /// <summary>Документ из буфера MuPDF; буфер переходит к источнику, когда документ открылся.</summary>
    public static MuPdfSource FromBuffer(FzBuffer buffer, string? password)
    {
        var (document, pdf, auth) = OpenBuffer(buffer, password);
        return new MuPdfSource(null, null, false, buffer, document, pdf, (long)buffer.m_internal.len, auth);
    }

    private static (FzDocument, PdfDocument, int) OpenBuffer(FzBuffer buffer, string? password)
    {
        FzDocument document;
        try
        {
            document = mupdf.mupdf.fz_open_document_with_buffer("application/pdf", buffer);
        }
        catch (Exception ex)
        {
            throw new PdfCorruptedException($"Файл не распознан как корректный PDF ({ex.Message}).");
        }

        var pdf = mupdf.mupdf.pdf_document_from_fz_document(document);
        if (pdf.m_internal == null)
            throw new PdfCorruptedException("Файл не распознан как PDF.");

        var auth = 1;
        if (mupdf.mupdf.fz_needs_password(document) != 0)
        {
            auth = string.IsNullOrEmpty(password) ? 0 : mupdf.mupdf.fz_authenticate_password(document, password);
            if (auth == 0)
                throw new PdfPasswordRequiredException();
        }
        else if (!string.IsNullOrEmpty(password))
        {
            // Пароль владельца к файлу без пароля открытия: снимает ограничения.
            auth = Math.Max(1, mupdf.mupdf.fz_authenticate_password(document, password));
        }

        try
        {
            if (mupdf.mupdf.fz_count_pages(document) <= 0)
            {
                // Страниц может не быть видно из-за испорченной таблицы ссылок:
                // MuPDF перестроит её, дойдя до объекта не на своём месте.
                ReadEveryObject(pdf);
                if (mupdf.mupdf.fz_count_pages(document) <= 0)
                    throw new PdfCorruptedException("В документе нет ни одной страницы.");
            }
        }
        catch (PdfCorruptedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new PdfCorruptedException($"Страницы документа не читаются ({ex.Message}).");
        }
        return (document, pdf, auth);
    }

    /// <summary>
    /// Ещё один документ над теми же байтами — в том виде, в каком файл был
    /// открыт. Нужен, чтобы записать изменения, не трогая открытый документ
    /// (см. <see cref="MuPdfWriter"/>). Живёт не дольше этого источника.
    /// </summary>
    public MuPdfSource Reopen(string? password)
    {
        var (document, pdf, auth) = OpenBuffer(_buffer, password);
        return new MuPdfSource(null, null, false, _buffer, document, pdf, Length, auth, this);
    }

    // Все объекты файла читаются без перестройки таблицы ссылок (общее для
    // документов над одними байтами: исход чтения зависит только от байтов).
    private volatile bool _sound;

    /// <summary>
    /// Читает все объекты файла, пока в документе нет правок.
    ///
    /// MuPDF читает объекты по мере надобности. Наткнувшись на объект,
    /// записанный в таблице ссылок с неверным адресом, он перестраивает
    /// таблицу по содержимому файла — и теряет всё, что в документе успели
    /// изменить: введённые значения полей, заметки, повороты страниц молча
    /// пропадали из сохранённого файла. После этого вызова неожиданностей нет:
    /// либо все объекты читаются как есть, либо документ уже перестроен.
    /// Вызывается перед первой правкой документа, открытого из файла.
    /// </summary>
    public void Settle()
    {
        var root = _parent ?? this;
        if (root._sound || mupdf.mupdf.pdf_was_repaired(Pdf) != 0)
            return;
        ReadEveryObject(Pdf);
        root._sound = mupdf.mupdf.pdf_was_repaired(Pdf) == 0;
    }

    /// <summary>
    /// Читает объекты документа подряд, пока таблица ссылок не перестроена:
    /// нечитаемый объект для MuPDF не ошибка, а повод перестроить её.
    /// </summary>
    private static void ReadEveryObject(PdfDocument pdf)
    {
        var length = mupdf.mupdf.pdf_xref_len(pdf);
        for (var num = 1; num < length && mupdf.mupdf.pdf_was_repaired(pdf) == 0; num++)
            mupdf.mupdf.pdf_obj_num_is_stream(pdf, num);
    }

    /// <summary>Исходные байты файла — основа для дописывания ревизии.</summary>
    public void CopyTo(Stream output)
    {
        if (_parent != null)
        {
            _parent.CopyTo(output);
            return;
        }
        if (_view != null)
        {
            var buffer = new byte[1 << 20];
            for (long offset = 0; offset < Length; offset += buffer.Length)
            {
                var count = (int)Math.Min(buffer.Length, Length - offset);
                _view.ReadArray(offset, buffer, 0, count);
                output.Write(buffer, 0, count);
            }
            return;
        }
        output.Write(MuPdfInterop.Bytes(_buffer));
    }

    public void Dispose()
    {
        Pdf.Dispose();
        Document.Dispose();
        if (_parent != null)
            return; // буфер принадлежит родителю
        _buffer.Dispose();
        if (_pointerAcquired)
            _view!.SafeMemoryMappedViewHandle.ReleasePointer();
        _view?.Dispose();
        _map?.Dispose();
    }
}
