using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Заполнение формы: всё делает <see cref="MuPdfFormSession"/> на потоке движка.</summary>
internal sealed partial class MuPdfDocumentHandle
{
    private MuPdfFormSession? _forms;
    private bool _formsProbed;

    /// <summary>Сессия формы создаётся при первой надобности; null — в документе нечего заполнять.</summary>
    private MuPdfFormSession? Forms
    {
        get
        {
            if (!_formsProbed)
            {
                _formsProbed = true;
                _forms = MuPdfFormSession.Create(this);
            }
            return _forms;
        }
    }

    public event EventHandler<string>? FormScriptMessage;

    public bool HasUnsavedFormChanges => _forms?.IsModified == true;

    public long FormChangeStamp => _forms?.ChangeStamp ?? 0;

    public Task<int> GetFormTypeAsync(CancellationToken ct) => Run(() => MuPdfFormFields.FormType(Pdf), ct);

    public Task<bool> InitFormsAsync(CancellationToken ct) =>
        Run(() =>
        {
            // Гибридная форма заполняется, только если её XFA-часть разобралась:
            // иначе изменения не дошли бы до Adobe Reader.
            if (Forms is not { } forms || !forms.EnableInput(out _))
                return false;
            // Скрипты формы (формат, проверки, расчёты) — один раз на документ.
            if (_engine.FormScriptFactory is { } factory)
            {
                forms.EnableScripts(() => new MuPdfFormScriptSource().Read(FilePath, Password), factory,
                    message => FormScriptMessage?.Invoke(this, message));
            }
            // Режим заполнения: поля получают подсветку. Значения рисуются
            // всегда, подсветка — только пока режим включён.
            forms.SetHighlight(true);
            return true;
        }, ct);

    public Task<PdfFormFieldKind> FormClickAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run(() => _forms?.Click(CheckedPage(pageIndex), extraQuarterTurns, xPt, yPt) ?? PdfFormFieldKind.Unknown, ct);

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

    public Task FormKillFocusAsync(CancellationToken ct) => Run(() => _forms?.KillFocus(), ct);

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
    /// MuPDF перерисовывает только изменённые поля.
    /// </summary>
    private static void PrepareFormsForRender(MuPdfPage page) => mupdf.mupdf.pdf_update_page(page.Pdf);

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
    }
}
