namespace NexusPdf.Pdf.Abstractions;

/// <summary>Размер страницы в пунктах PDF (1/72 дюйма) с учётом /Rotate.</summary>
public sealed record PdfPageDescriptor(double WidthPoints, double HeightPoints);

public sealed record PdfDocumentInfo(int PageCount, IReadOnlyList<PdfPageDescriptor> Pages);

/// <summary>Готовый растр страницы в формате BGRA32, построчно сверху вниз.</summary>
public sealed record RenderedPageImage(int PixelWidth, int PixelHeight, int Stride, byte[] Bgra);

/// <summary>Прямоугольник текста в координатах страницы PDF (начало координат — левый нижний угол, Top &gt; Bottom).</summary>
public sealed record PdfTextRect(double Left, double Top, double Right, double Bottom);

/// <summary>
/// Накладываемый на страницу новый контент. Координаты — в пунктах PDF от
/// ЛЕВОГО ВЕРХНЕГО угла страницы в её ОТОБРАЖАЕМОЙ ориентации НА МОМЕНТ
/// РАЗМЕЩЕНИЯ (<see cref="PlacedRotation"/> — добавочный поворот страницы в
/// этот момент). Если страницу повернули после размещения, движок при
/// сохранении пересчитывает координаты в итоговую рамку.
/// </summary>
public abstract record PageOverlay
{
    /// <summary>Добавочный поворот страницы (в четвертях) на момент размещения оверлея.</summary>
    public int PlacedRotation { get; init; }
}

/// <summary>
/// Новый текстовый блок. Позиция — верхний левый угол первой строки; поворот —
/// против часовой, в отображаемых координатах. Гарнитура и начертание
/// необязательны: пустая гарнитура означает шрифт по умолчанию, поэтому
/// прежние вызовы продолжают работать как раньше.
/// </summary>
public sealed record TextOverlay(
    string Text,
    double XPt,
    double YPt,
    double FontSizePt,
    uint ColorArgb,
    double RotationDegrees,
    string FontFamily = "",
    bool Bold = false,
    bool Italic = false) : PageOverlay;

/// <summary>Новое изображение (BGRA32, построчно сверху вниз), вписанное в прямоугольник отображаемой страницы.</summary>
public sealed record ImageOverlay(
    byte[] Bgra,
    int PixelWidth,
    int PixelHeight,
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt,
    byte[]? EncodedJpeg = null) : PageOverlay;

/// <summary>Черновик заметки-комментария (значок с текстом). Точка — в отображаемых координатах на момент размещения.</summary>
public sealed record NoteAnnotationDraft(
    double XPt,
    double YPt,
    string Contents,
    string Author) : PageOverlay;

/// <summary>Черновик фигурной аннотации: рамка/овал/маркер-выделение (прямоугольник с полупрозрачной заливкой).</summary>
public sealed record ShapeAnnotationDraft(
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt,
    uint StrokeArgb,
    uint FillArgb,
    double BorderWidthPt,
    bool IsEllipse,
    string Contents,
    string Author) : PageOverlay;

/// <summary>Точка рукописного штриха в отображаемых пунктах (от левого верхнего угла на момент рисования).</summary>
public readonly record struct InkPoint(double XPt, double YPt);

/// <summary>
/// Черновик рисунка от руки: карандаш, линия или стрелка. Хранится
/// Ink-аннотацией PDF, поэтому нарисованное можно удалить и оно не портит
/// содержимое страницы. Наконечник стрелки — отдельные штрихи в том же
/// объекте: так стрелка выглядит одинаково в любом просмотрщике.
/// </summary>
public sealed record InkAnnotationDraft(
    IReadOnlyList<IReadOnlyList<InkPoint>> Strokes,
    uint StrokeArgb,
    double WidthPt,
    string Contents,
    string Author) : PageOverlay;

/// <summary>
/// Найденный на странице текстовый объект: его содержимое и всё, что нужно
/// показать пользователю перед правкой. Text — текст для правки: буквы объекта
/// и пробелы там, где слова разделены сдвигом (у TeX пробелов-букв нет вовсе).
/// IsEmbeddedFont важен: у встроенного
/// подмножества шрифта может просто не быть нужных букв. FontSizePt — кегль,
/// каким строка видна на странице (с матрицами текста и страницы), а не число
/// из оператора шрифта: у многих программ там стоит 1, а размер задан матрицей.
/// Bold и Italic — начертание шрифта строки: с него начинают кнопки редактора.
/// Invisible — строка не рисуется (скрытый слой распознавания поверх скана):
/// буквы на странице в этом месте — часть изображения, и правка строки их не
/// изменит. Такой объект возвращается, только если видимого текста в точке нет.
/// </summary>
/// <param name="ObjectPath">
/// Адрес объекта на странице: [3] — четвёртый объект страницы, [3, 1] — второй
/// объект внутри него. Путь, а не номер, потому что текст часто лежит внутри
/// Form XObject — вложенного потока рисования, и плоским номером такой объект
/// не адресуется.
/// </param>
/// <remarks>
/// CanEdit важнее, чем кажется. Текст внутри Form XObject НАЙТИ можно, а
/// править на месте — нельзя: поток формы общий для всех страниц, где она
/// стоит, и правка задела бы их все. Честнее сказать «эту строку править
/// нельзя», чем дать её поправить и испортить другие страницы.
/// </remarks>
public sealed record PdfTextObject(
    IReadOnlyList<int> ObjectPath,
    string Text,
    double FontSizePt,
    uint ColorArgb,
    string FontName,
    bool IsEmbeddedFont,
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt,
    bool PageHasGradients = false,
    bool Bold = false,
    bool Italic = false,
    bool Invisible = false)
{
    /// <summary>
    /// Можно ли сохранить правку этой строки на месте. Ложь для текста внутри
    /// Form XObject: найти его получается, а записать изменение обратно в
    /// файл — нет. Ложь и на странице с объектами-градиентами: перезапись
    /// содержимого страницы их бы потеряла — такая строка правится стиранием.
    /// </summary>
    public bool CanEdit => ObjectPath.Count == 1 && !PageHasGradients;
}

/// <summary>
/// Замена содержимого СУЩЕСТВУЮЩЕГО текстового объекта. Шрифт, размер, цвет
/// и матрица объекта остаются его собственными, поэтому правленый текст
/// выглядит как исходный, а не как наклейка поверх.
/// </summary>
/// <param name="Text">
/// Новый текст — относительно текста для правки (<see cref="PdfTextObject.Text"/>,
/// <see cref="TextBlocks.PageTextObject.EditText"/>): с пробелами там, где в
/// объекте слова разделены сдвигом, а не буквой-пробелом. Всё, что в нём
/// совпало с исходным, остаётся записанным как было — с кернингом и разрядкой.
/// </param>
/// <param name="FontFamily">
/// Новая гарнитура. Пустая строка — оставить шрифт объекта как есть: тогда
/// правленая строка выглядит ровно как исходная, и это самый безопасный путь.
/// Заданная гарнитура означает, что объект будет ЗАМЕНЁН новым на том же месте:
/// у другого шрифта другие коды букв, на месте объект его не получит.
/// </param>
/// <param name="Bold">
/// Жирность; null — как у шрифта объекта. Заданная и отличная от него (при
/// пустой гарнитуре) — строка пишется установленным шрифтом той же гарнитуры.
/// </param>
/// <param name="Italic">Курсив; null — как у шрифта объекта (см. Bold).</param>
/// <param name="FontSizePt">Новый кегль — каким строка видна на странице; 0 — оставить прежний.</param>
/// <param name="ColorArgb">Новый цвет; 0 — оставить прежний (прозрачный цвет никто не выбирает).</param>
public sealed record TextObjectReplacement(
    IReadOnlyList<int> ObjectPath,
    string Text,
    string FontFamily = "",
    bool? Bold = null,
    bool? Italic = null,
    double FontSizePt = 0,
    uint ColorArgb = 0) : PageOverlay
{
    /// <summary>Меняется ли оформление, а не только буквы.</summary>
    public bool ChangesStyle =>
        !string.IsNullOrWhiteSpace(FontFamily) || Bold != null || Italic != null || FontSizePt > 0 || ColorArgb != 0;
}

/// <summary>Найденное на странице растровое изображение: индекс объекта, его растр и рамка в отображаемых пунктах.</summary>
/// <summary>
/// Сводка по изображениям начала документа: на её основе выбирается режим
/// сжатия. Считается по метаданным и матрицам, БЕЗ декодирования пикселей —
/// иначе «посмотреть, что за файл» стоило бы столько же, сколько само сжатие.
/// </summary>
/// <param name="SampledPages">Сколько страниц просмотрено.</param>
/// <param name="Images">Изображений на них.</param>
/// <param name="TextLength">Символов текста на них же.</param>
/// <param name="AverageImageDpi">Среднее фактическое разрешение изображений.</param>
/// <param name="ScanPages">
/// Страниц, где картинка закрывает почти весь лист. Скан узнаётся по ней, а не
/// по отсутствию текста: у скана после OCR текста полно (невидимого).
/// </param>
public sealed record PdfImageSummary(
    int SampledPages, int Images, int TextLength, double AverageImageDpi, int ScanPages = 0);

public sealed record PdfImageObject(
    int ObjectIndex,
    byte[] Bgra,
    int PixelWidth,
    int PixelHeight,
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt);

/// <summary>
/// Замена ОДНОГО изображения страницы (правка выбранной картинки во внешнем
/// редакторе). Растр подменяется у существующего объекта, поэтому его матрица
/// сохраняется целиком: положение, масштаб, поворот, обрезка, прозрачность,
/// порядок отрисовки и связь с остальным содержимым страницы не меняются.
/// </summary>
public sealed record ImageObjectReplacement(
    int ObjectIndex,
    byte[] Bgra,
    int PixelWidth,
    int PixelHeight) : PageOverlay;

/// <summary>
/// Замена ВИЗУАЛЬНОГО СОДЕРЖИМОГО страницы растром (результат правки во
/// внешнем редакторе). Удаляются только объекты содержимого страницы;
/// аннотации, ссылки и поля форм живут в /Annots и сохраняются.
/// Размер страницы, её рамки и поворот не меняются.
/// </summary>
public sealed record PageRasterReplacement(
    byte[] Bgra,
    int PixelWidth,
    int PixelHeight) : PageOverlay;

/// <summary>
/// Черновик ВЫМАРЫВАНИЯ: прямоугольник (в отображаемых пунктах), содержимое
/// под которым при сохранении УНИЧТОЖАЕТСЯ. Страница с вымарками
/// растеризуется целиком с закрашенными областями — скрытые данные физически
/// отсутствуют в результате (это не «чёрный прямоугольник поверх текста»).
/// </summary>
public sealed record RedactionDraft(
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt) : PageOverlay;

/// <summary>
/// СТИРАНИЕ области: содержимое под прямоугольником исчезает, а само место
/// закрашивается цветом бумаги. Как и вымарывание, применяется растеризацией
/// страницы — только цветом фона, а не чёрным.
///
/// Нужно там, где текст лежит внутри Form XObject: изменить такой текст на
/// месте нельзя (поток формы общий для страниц, где она стоит), а
/// закрасить его сверху и написать поверх новый — значит оставить в файле
/// старые буквы, которые найдёт поиск и вытащит копирование. Растеризация
/// убирает их из документа по-настоящему.
/// </summary>
/// <param name="FillArgb">Цвет бумаги, взятый с самой страницы рядом со строкой.</param>
public sealed record RegionEraseDraft(
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt,
    uint FillArgb) : PageOverlay;

/// <summary>Вид разметки выделенного текста.</summary>
public enum TextMarkupKind
{
    /// <summary>Маркер: полупрозрачная заливка поверх строк.</summary>
    Highlight,

    /// <summary>Подчёркивание под базовой линией.</summary>
    Underline,

    /// <summary>Зачёркивание по середине строк.</summary>
    StrikeOut,
}

/// <summary>Одна строка выделенного текста: рамка в отображаемых пунктах.</summary>
public sealed record TextMarkupRect(double XPt, double YPt, double WidthPt, double HeightPt);

/// <summary>
/// Разметка ВЫДЕЛЕННОГО текста: маркер, подчёркивание, зачёркивание.
///
/// Хранится настоящей текстовой аннотацией PDF (Highlight/Underline/StrikeOut)
/// с quadpoints по строкам выделения, а не прямоугольником «на глаз»: такую
/// разметку любая программа показывает как разметку текста, её видно в списке
/// комментариев и она снимается без следа. Рамки идут по строкам, поэтому
/// выделение из нескольких строк не превращается в один большой блок.
/// </summary>
public sealed record TextMarkupDraft(
    TextMarkupKind Kind,
    IReadOnlyList<TextMarkupRect> Rects,
    uint ColorArgb,
    string Contents,
    string Author) : PageOverlay;

/// <summary>Распознанное OCR слово: рамка в отображаемых пунктах (от левого верхнего угла на момент распознавания).</summary>
public sealed record OcrWordBox(
    string Text,
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt);

/// <summary>
/// Заплатка под строкой: тот же кусок скана, но без букв, вместе со своим
/// местом на странице в отображаемых пунктах.
///
/// Своё место, а не рамка строки: рамка от распознавания заметно выше самих
/// букв, и заплатка по ней затирала соседние строки. Здесь прямоугольник
/// обрезан по фактической полосе чернил.
/// </summary>
public sealed record OcrLinePatch(
    byte[] Bgra,
    int PixelWidth,
    int PixelHeight,
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt);

/// <summary>
/// Строка распознанного текста: рамка в отображаемых пунктах, цвета для
/// замены, подобранная под оригинал гарнитура и заплатка фона.
/// </summary>
/// <param name="FontFamily">
/// Гарнитура, подобранная по начертанию оригинала (пусто — шрифт по умолчанию).
/// </param>
/// <param name="Patch">
/// Кусочек скана без букв, которым закрывается оригинал. null — построить не
/// удалось, закрашивается <see cref="BackgroundArgb"/>.
/// </param>
public sealed record OcrTextLine(
    string Text,
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt,
    uint BackgroundArgb = 0xFFFFFFFF,
    uint InkArgb = 0xFF000000,
    string FontFamily = "",
    bool Bold = false,
    OcrLinePatch? Patch = null)
{
    /// <summary>
    /// Запас вокруг рамки строки. Рамка распознавания охватывает видимые
    /// глифы, а выносные элементы («р», «б», запятая) вылезают за неё —
    /// без запаса от них остаются хвосты поверх нового текста. Общий для
    /// заплатки и для того, кто её строит: разъедься эти два числа, заплатка
    /// встала бы не по месту.
    /// </summary>
    public double PadPt => HeightPt * 0.18;
}

/// <summary>
/// РЕДАКТИРУЕМЫЙ текст вместо скана: место каждой строки затягивается
/// заплаткой фона, а поверх ставится НАСТОЯЩИЙ видимый текст. В отличие от
/// невидимого слоя такой текст можно править как обычный. Цвет чернил,
/// гарнитура и насыщенность берутся с самого скана, поэтому строка встаёт
/// похожей на прежнюю; точное воспроизведение оригинального шрифта по
/// растру невозможно.
/// </summary>
public sealed record OcrEditableTextOverlay(IReadOnlyList<OcrTextLine> Lines) : PageOverlay;

/// <summary>
/// Невидимый текстовый слой поверх скана (результат OCR): каждое слово
/// запекается невидимым текстовым объектом, растянутым по своей рамке —
/// поиск/копирование работают, изображение страницы не меняется.
/// </summary>
public sealed record OcrTextLayerOverlay(IReadOnlyList<OcrWordBox> Words) : PageOverlay;

/// <summary>
/// Ссылка PDF в точке: либо внешний адрес (Uri), либо переход на страницу
/// документа (TargetPageIndex >= 0). Оба поля пустыми не бывают.
/// </summary>
public sealed record PdfLinkInfo(string? Uri, int TargetPageIndex);

/// <summary>
/// Активное и потенциально небезопасное содержимое документа. Программа его
/// НЕ выполняет и не открывает, но обязана честно показать пользователю.
/// </summary>
public sealed record PdfActiveContent(
    int JavaScriptCount,
    IReadOnlyList<string> JavaScriptNames,
    int AttachmentCount,
    IReadOnlyList<string> AttachmentNames,
    int LaunchActionCount)
{
    public bool HasAny => JavaScriptCount > 0 || AttachmentCount > 0 || LaunchActionCount > 0;
}

/// <summary>
/// Закладка оглавления PDF: заголовок, целевая страница (-1 — цель не
/// разрешается) и вложенные закладки. Дерево читается целиком при открытии.
/// </summary>
public sealed record PdfBookmark(
    string Title,
    int TargetPageIndex,
    IReadOnlyList<PdfBookmark> Children);

/// <summary>
/// Слой документа (необязательная группа содержимого, OCG): ссылка на объект
/// PDF («12 0 R»), имя и видимость.
/// </summary>
public sealed record PdfLayer(string Reference, string Name, bool IsVisible);

/// <summary>
/// Вложенный в документ файл. Программа умеет только показать его и сохранить
/// на диск по явной команде пользователя — открывать вложения она не будет
/// никогда: это классический способ доставки вредоносного содержимого.
/// Description — описание из /Desc, которое автор документа дал файлу
/// («Расчёт к разделу 3»); пустая строка, если его нет.
/// </summary>
public sealed record PdfAttachment(
    int Index,
    string Name,
    long SizeBytes,
    string Description = "");

/// <summary>Ссылка страницы вместе с её рамкой в координатах страницы PDF (для подсветки и наведения).</summary>
public sealed record PdfPageLink(PdfTextRect RectPt, string? Uri, int TargetPageIndex);

/// <summary>
/// Слово страницы вместе с рамкой и начертанием — сырьё для экспорта в Word и
/// Excel. Рамка в координатах PDF (начало — левый нижний угол, Top &gt; Bottom).
/// В PDF нет ни слов, ни строк, ни таблиц: есть только символы с координатами,
/// поэтому всё остальное приходится восстанавливать по расположению.
/// </summary>
/// <param name="FontSizePt">Кегль в пунктах (уже с учётом матрицы текста).</param>
/// <param name="FontWeight">Вес шрифта: 400 — обычный, 700 — полужирный.</param>
/// <param name="ColorArgb">Цвет заливки текста.</param>
/// <param name="RotationQuarters">
/// Поворот текста в четвертях против часовой стрелки: 0 — обычный, 1 — снизу
/// вверх, 3 — сверху вниз. Без него повёрнутую подпись невозможно прочитать в
/// правильном порядке: слова идут не туда, куда растут координаты.
/// </param>
/// <param name="FontName">
/// Имя шрифта без служебного префикса подмножества и без суффикса начертания —
/// «Times New Roman», а не «ABCDEF+TimesNewRoman,Bold». Пусто, если неизвестно.
/// </param>
public sealed record PdfTextWord(
    string Text,
    PdfTextRect RectPt,
    double FontSizePt,
    int FontWeight,
    uint ColorArgb,
    int RotationQuarters = 0,
    string FontName = "")
{
    /// <summary>Повёрнут ли текст (не горизонтальная строка слева направо).</summary>
    public bool IsRotated => RotationQuarters != 0;

    /// <summary>
    /// Полужирное ли начертание.
    ///
    /// Вес засчитывается только в допустимом диапазоне 100–900: у документов со
    /// встроенными подмножествами шрифтов движок отдавал мусор — на живой
    /// форме встречались 2580, 3388, 3524. Прежнее правило «600 и больше»
    /// объявляло полужирным ВЕСЬ документ (62 пробега из 82), и экспорт в Word
    /// выглядел набранным жирным целиком. Неизвестный вес честнее считать
    /// обычным: лишний жир виден сразу, потерянный — почти нет.
    /// </summary>
    public bool IsBold => FontWeight is >= 600 and <= 900;
    public double Width => RectPt.Right - RectPt.Left;
    public double Height => RectPt.Top - RectPt.Bottom;
    /// <summary>Середина по вертикали — по ней слова собираются в строки.</summary>
    public double CenterY => (RectPt.Top + RectPt.Bottom) / 2.0;
}

/// <summary>
/// Растровое изображение страницы вместе с местом, где оно нарисовано —
/// в координатах PDF. Нужно экспорту: документ без картинок это не документ,
/// а его пересказ.
/// </summary>
public sealed record PdfPageImage(
    byte[] Bgra,
    int PixelWidth,
    int PixelHeight,
    PdfTextRect RectPt);

/// <summary>
/// Заполненное поле формы: имя, значение и рамка на странице.
///
/// Имя берётся из самого виджета; у полей, разложенных на группу (переключатели),
/// оно хранится в родительском объекте и здесь окажется пустым — на перенос
/// значения это не влияет.
/// </summary>
public sealed record PdfFormFieldValue(string Name, string Value, PdfTextRect RectPt);

/// <summary>
/// Нарисованная на странице линия — горизонтальная или вертикальная граница
/// таблицы. В PDF таблицу рисуют либо тонкими штрихами, либо тонкими
/// заливками, поэтому берутся оба случая.
/// </summary>
/// <param name="IsHorizontal">true — горизонтальная, false — вертикальная.</param>
/// <param name="Position">Y для горизонтальной, X для вертикальной (в пунктах PDF).</param>
/// <param name="Start">Начало линии по второй оси.</param>
/// <param name="End">Конец линии по второй оси.</param>
/// <param name="ThicknessPt">Толщина: очень толстые линии — уже не границы, а заливка.</param>
public sealed record PdfRulingLine(
    bool IsHorizontal,
    double Position,
    double Start,
    double End,
    double ThicknessPt)
{
    public double Length => End - Start;
}

/// <summary>Выпадающий список/список формы в точке клика: опции, выбор и рамка поля в отображаемых пунктах.</summary>
public sealed record PdfComboInfo(
    IReadOnlyList<string> Options,
    int SelectedIndex,
    double XPt,
    double YPt,
    double WidthPt,
    double HeightPt,
    bool IsListBox,
    bool IsEditable = false);

/// <summary>
/// Существующая аннотация документа (для панели комментариев; только чтение).
/// Value — /V для виджетов форм. RectPt — рамка на странице, по ней экспорт
/// понимает, к какому месту текста относится примечание.
/// </summary>
/// <summary>Вид поля формы (коды FPDF_FORMFIELD_*).</summary>
public enum PdfFormFieldKind
{
    Unknown = 0,
    PushButton = 1,
    CheckBox = 2,
    RadioButton = 3,
    ComboBox = 4,
    ListBox = 5,
    Text = 6,
    Signature = 7,
}

/// <summary>Поле формы на странице: рамка в отображаемых пунктах и вид — чтобы щелчок по полю сразу начинал ввод.</summary>
public sealed record PdfFormFieldArea(
    double XPt, double YPt, double WidthPt, double HeightPt, PdfFormFieldKind Kind, bool IsReadOnly)
{
    public bool Contains(double x, double y) =>
        x >= XPt && x <= XPt + WidthPt && y >= YPt && y <= YPt + HeightPt;
}

public sealed record PdfAnnotationInfo(
    int AnnotIndex,
    int Subtype,
    string Contents,
    string Author,
    string Value = "",
    PdfTextRect? RectPt = null,
    string Subject = "");

/// <summary>Метаданные документа: версия PDF, шифрование и строки словаря /Info (пустые, если не заданы).</summary>
public sealed record PdfDocumentMetadata(
    string PdfVersion,
    bool IsEncrypted,
    string Title,
    string Author,
    string Subject,
    string Creator,
    string Producer,
    string CreationDate,
    string ModDate);

/// <summary>Страница будущего PDF из изображения: растр BGRA32 и итоговый размер страницы в пунктах.</summary>
public sealed record ImagePageSpec(
    byte[] Bgra,
    int PixelWidth,
    int PixelHeight,
    double WidthPoints,
    double HeightPoints,
    byte[]? EncodedJpeg = null);

/// <summary>Одна страница будущего документа: источник, номер страницы в источнике, добавочный поворот (в четвертях оборота по часовой), накладываемый контент и аннотации источника, помеченные к удалению.</summary>
public sealed record ComposedPage(
    IPdfDocumentHandle Source,
    int SourcePageIndex,
    int ExtraQuarterTurns,
    IReadOnlyList<PageOverlay>? Overlays = null,
    IReadOnlyList<int>? RemovedAnnotations = null);

public sealed record PdfValidationResult(bool IsValid, int PageCount, IReadOnlyList<string> Problems);
