using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Заполнение формы: всё делает <see cref="MuPdfFormSession"/> на потоке движка.</summary>
internal sealed partial class MuPdfDocumentHandle
{
    private MuPdfFormSession? _forms;
    private bool _formsProbed;
    private bool? _exposedPasswords;

    /// <summary>Сессия формы создаётся при первой надобности; null — в документе нечего заполнять.</summary>
    private MuPdfFormSession? Forms
    {
        get
        {
            if (!_formsProbed)
            {
                _formsProbed = true;
                // Введённые значения живут в самом документе: всё, что может
                // его перестроить, должно случиться до них.
                Source.Settle();
                _forms = MuPdfFormSession.Create(this);
            }
            return _forms;
        }
    }

    public event EventHandler<string>? FormScriptMessage;

    public bool HasUnsavedFormChanges => _forms?.IsModified == true;

    public long FormChangeStamp => _forms?.ChangeStamp ?? 0;

    /// <summary>Поля-пароли, набранное в которых в файлы не записывается.</summary>
    internal IReadOnlySet<string>? TypedPasswords => _forms?.TypedPasswords;

    // Большая анкета (SF-86) переходила в режим заполнения секунды. Как только
    // документ оказался формой, она готовится в фоне (MuPdfFormPreparation),
    // и к первому щелчку по полю всё обычно уже готово.
    private Task<PreparedForm?>? _formPrep;
    private bool _formPrepStarted;

    public Task<int> GetFormTypeAsync(CancellationToken ct) =>
        Run(() =>
        {
            var type = MuPdfFormFields.FormType(Pdf);
            if (type is 1 or 3)
                PrepareForm(xfa: type == 3);
            return type;
        }, ct);

    private void PrepareForm(bool xfa)
    {
        var scripts = _engine.FormScriptFactory;
        // Один раз за жизнь документа и только до первого обращения к форме.
        if (_formPrepStarted || _formsProbed || (!xfa && scripts == null))
            return;
        _formPrepStarted = true;
        var (path, password) = (FilePath, Password);
        var (objects, pages) = (mupdf.mupdf.pdf_xref_len(Pdf), mupdf.mupdf.pdf_count_pages(Pdf));
        _formPrep = Background.Run(() => MuPdfFormPreparation.Run(path, password, objects, pages, xfa, scripts));
    }

    /// <summary>Подготовленная заранее форма (дождаться, если ещё готовится); забирается один раз.</summary>
    private PreparedForm? TakePreparedForm()
    {
        if (_formPrep is not { } prep) return null;
        _formPrep = null;
        try
        {
            return prep.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Форма не подготовлена заранее: " + ex.Message);
            return null;
        }
    }

    public Task<bool> InitFormsAsync(CancellationToken ct) =>
        Run(() =>
        {
            var prepared = TakePreparedForm();
            // Гибридная форма заполняется, только если её XFA-часть разобралась:
            // иначе изменения не дошли бы до Adobe Reader.
            if (Forms is not { } forms || !forms.EnableInput(prepared?.Xfa, out _))
            {
                prepared?.DisposeUnused();
                return false;
            }
            // Скрипты формы (формат, проверки, расчёты) — один раз на документ.
            if (_engine.FormScriptFactory is { } factory)
            {
                forms.EnableScripts(prepared?.Scripts, () => MuPdfFormScriptSource.Read(Pdf), factory,
                    message => FormScriptMessage?.Invoke(this, message));
            }
            // Режим заполнения: поля получают подсветку. Значения рисуются
            // всегда, подсветка — только пока режим включён.
            forms.SetHighlight(true);
            return true;
        }, ct);

    public Task<PdfFormFieldKind> FormClickAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run(() => _forms?.Click(CheckedPage(pageIndex), extraQuarterTurns, xPt, yPt) ?? PdfFormFieldKind.Unknown, ct);

    public Task<IReadOnlyList<PdfFormFieldArea>> GetUnsignedSignatureAreasAsync(
        int pageIndex, int extraQuarterTurns, CancellationToken ct) =>
        Run<IReadOnlyList<PdfFormFieldArea>>(() =>
            Forms?.GetUnsignedSignatureAreas(CheckedPage(pageIndex), extraQuarterTurns) ?? [], ct);

    public Task<IReadOnlyList<PdfFormFieldArea>> GetFormFieldAreasAsync(int pageIndex, int extraQuarterTurns, CancellationToken ct) =>
        Run<IReadOnlyList<PdfFormFieldArea>>(() =>
            Forms?.GetFieldAreas(CheckedPage(pageIndex), extraQuarterTurns) ?? [], ct);

    public Task<PdfComboInfo?> GetFormComboAtAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run(() => _forms?.GetComboAt(CheckedPage(pageIndex), extraQuarterTurns, xPt, yPt), ct);

    public Task SetFormComboSelectionAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, int optionIndex, CancellationToken ct) =>
        Run(() => _forms?.SetComboSelection(CheckedPage(pageIndex), extraQuarterTurns, xPt, yPt, optionIndex), ct);

    public Task FormCharAsync(char character, CancellationToken ct) => Run(() => _forms?.Char(character), ct);

    public Task FormKeyDownAsync(int virtualKeyCode, bool shift, CancellationToken ct) =>
        Run(() => _forms?.KeyDown(virtualKeyCode, shift), ct);

    public Task FormPasteAsync(string text, CancellationToken ct) => Run(() => _forms?.Paste(text), ct);

    public Task FormSelectAllAsync(CancellationToken ct) => Run(() => _forms?.SelectAll(), ct);

    public Task<string?> FormCopyAsync(bool cut, CancellationToken ct) => Run(() => _forms?.Copy(cut), ct);

    public Task FormSelectToAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run(() => _forms?.SelectTo(CheckedPage(pageIndex), extraQuarterTurns, xPt, yPt), ct);

    public Task FormSelectWordAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run(() => _forms?.SelectWord(CheckedPage(pageIndex), extraQuarterTurns, xPt, yPt), ct);

    public Task FormKillFocusAsync(CancellationToken ct) => Run(() => _forms?.KillFocus(), ct);

    public Task<int?> GetFormFocusPageAsync(CancellationToken ct) => Run(() => _forms?.FocusPage, ct);

    public Task<PdfFormFieldArea?> GetFormFocusAreaAsync(int extraQuarterTurns, CancellationToken ct) =>
        Run(() => _forms?.FocusArea(extraQuarterTurns), ct);

    public Task<IReadOnlyList<int>> TakeFormChangedPagesAsync(CancellationToken ct) =>
        Run<IReadOnlyList<int>>(() => _forms?.TakeChangedPages() ?? [], ct);

    public Task FormWillSaveAsync(CancellationToken ct) => Run(() => _forms?.RunWillSave(), ct);

    /// <summary>Выход из режима заполнения: набранное фиксируется, подсветка гаснет; значения остаются.</summary>
    public Task FormEndAsync(CancellationToken ct) => Run(() => _forms?.CommitAndIdle(), ct);

    private int CheckedPage(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= Info.PageCount)
            throw new PdfEngineException($"Страницы {pageIndex + 1} в документе нет.");
        return pageIndex;
    }

    // ----- Сохранение -----

    /// <summary>
    /// Перед записью: набранное фиксируется (с проверкой и форматом), действие
    /// «перед сохранением», общие поля гибридной формы согласуются, внешний
    /// вид изменённых полей — в документ. Всё это — до снятия копии для записи.
    /// </summary>
    private void CommitFormsForSave()
    {
        if (_forms == null) return;
        _forms.KillFocus();
        _forms.RunWillSave();
        _forms.SyncAllPeers();
        _forms.UpdateAppearances();
    }

    /// <summary>В копию, которая уйдёт в файл: исходные значения отформатированных полей и данные XFA.</summary>
    private void WriteFormStateForSave(PdfDocument copy) => _forms?.WriteSaveState(copy);

    // ----- Рисование -----

    /// <summary>
    /// Внешний вид полей, значения которых менялись, — по текущему значению:
    /// перерисовываются только изменённые поля.
    /// </summary>
    private void PrepareFormsForRender(MuPdfPage page)
    {
        // Пароль из файла, вид которого строит MuPDF, буквами не показывается и
        // при простом просмотре: звёздочки рисует сессия формы.
        if (!_formsProbed && (_exposedPasswords ??=
                MuPdfFormFields.FormType(Pdf) is 1 or 3 && MuPdfFormSession.ExposedPasswords(Pdf).Any()))
            _ = Forms;
        if (_forms != null)
            _forms.UpdateLooks(page.Pdf);
        else
            mupdf.mupdf.pdf_update_page(page.Pdf);
    }

    /// <summary>Подсветка полей в режиме заполнения и курсор ввода — только на экране.</summary>
    private void DrawFormDecorations(MuPdfPage page, FzPixmap pixmap, Affine pageToPixels, RenderContent content)
    {
        if (_forms == null || content.ForOutput || !content.FormFields)
            return;
        _forms.DrawHighlights(page, pixmap, pageToPixels);
        _forms.DrawCaret(page, pixmap, pageToPixels);
    }

    private void DisposeForms()
    {
        _forms?.Dispose();
        _forms = null;
        // Форма, подготовленная, но так и не понадобившаяся.
        _formPrep?.ContinueWith(t => t.Result?.DisposeUnused(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        _formPrep = null;
    }
}
