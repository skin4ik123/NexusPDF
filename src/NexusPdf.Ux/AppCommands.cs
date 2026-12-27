namespace NexusPdf.Ux;

/// <summary>
/// Каталог команд программы. Единственное место, где записано, как команда
/// называется, каким значком обозначается, когда доступна и почему нет.
///
/// Панели, контекстные меню, палитра и горячие клавиши берут сведения ОТСЮДА.
/// Описывать команду где-то ещё нельзя: расхождение между кнопкой и пунктом
/// меню начинается ровно с такого второго описания.
///
/// В каталоге только РАБОТАЮЩИЕ команды. Красивый пункт меню, за которым нет
/// действия, — обман: команда попадает сюда вместе со своей реализацией, а не
/// заранее. Проверяется это на запуске: у каждой записи обязан быть обработчик.
/// </summary>
public static class AppCommands
{
    public static CommandRegistry Build() => new(All());

    public static IEnumerable<CommandDescriptor> All()
    {
        yield return new CommandDescriptor
        {
            Id = CommandIds.CheckCopy, TitleKey = "V4CheckCopy", Glyph = Icons.DocumentProperties,
            Category = CommandCategory.File, Group = MenuGroup.Properties, Danger = CommandDanger.Safe,
            OpensDialog = true, Keywords = ["контроль", "проверить перед отправкой", "preflight", "перевірити копію"]
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.SideBySide, TitleKey = "V4CompareView", Glyph = Icons.FitPage,
            Category = CommandCategory.View, Group = MenuGroup.Quick, Danger = CommandDanger.Safe,
            Unavailable = NeedsDocument, Keywords = ["два окна", "разделить вид", "split view", "дві сторінки"]
        };
        // ---------- Файл ----------
        yield return new CommandDescriptor
        {
            Id = CommandIds.Open, TitleKey = "Open", DescriptionKey = "OpenTooltip", Glyph = Icons.Open,
            Category = CommandCategory.File, Group = MenuGroup.Primary,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+O", OpensDialog = true,
            Keywords = new[] { "открыть", "файл", "open", "загрузить" },
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.Save, TitleKey = "Save", DescriptionKey = "SaveTooltip", Glyph = Icons.Save,
            Category = CommandCategory.File, Group = MenuGroup.Primary, Shortcut = "Ctrl+S",
            Keywords = new[] { "сохранить", "save", "записать" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.SaveAs, TitleKey = "SaveAs", DescriptionKey = "SaveAsTooltip", Glyph = Icons.SaveAs,
            Category = CommandCategory.File, Group = MenuGroup.Primary,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+Shift+S", OpensDialog = true,
            Keywords = new[] { "сохранить как", "копия", "save as" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.CloseTab, TitleKey = "CloseTab", Glyph = Icons.Close,
            Category = CommandCategory.File, Group = MenuGroup.Dangerous,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+W",
            Keywords = new[] { "закрыть", "вкладка", "close" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.DocumentProperties, TitleKey = "PropsMenu", Glyph = Icons.DocumentProperties,
            Category = CommandCategory.File, Group = MenuGroup.Properties,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "свойства", "сведения", "метаданные", "properties", "автор" },
            Unavailable = NeedsDocument,
        };

        // ---------- Правка ----------
        yield return new CommandDescriptor
        {
            Id = CommandIds.Undo, TitleKey = "Undo", DescriptionKey = "UndoTooltip", Glyph = Icons.Undo,
            Category = CommandCategory.Edit, Group = MenuGroup.Quick, Shortcut = "Ctrl+Z",
            Keywords = new[] { "отменить", "назад", "undo" },
            Unavailable = c => !c.CanUndo ? "UxNothingToUndo" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.Redo, TitleKey = "Redo", DescriptionKey = "RedoTooltip", Glyph = Icons.Redo,
            Category = CommandCategory.Edit, Group = MenuGroup.Quick, Shortcut = "Ctrl+Y",
            Keywords = new[] { "повторить", "вперёд", "redo" },
            Unavailable = c => !c.CanRedo ? "UxNothingToRedo" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.Copy, TitleKey = "UxCopy", Glyph = Icons.Copy,
            Category = CommandCategory.Edit, Group = MenuGroup.Clipboard,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+C",
            Keywords = new[] { "копировать", "copy", "копировать текст", "copy text", "копіювати текст", "буфер обмена" },
            Unavailable = c => !c.HasTextSelection ? "UxNoTextSelection" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.SelectAllOnPage, TitleKey = "SelectAll", Glyph = Icons.SelectAll,
            Category = CommandCategory.Edit, Group = MenuGroup.Quick,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+A",
            Keywords = new[] { "выделить всё", "select all", "весь текст страницы" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.Duplicate, TitleKey = "DuplicatePages", Glyph = Icons.DuplicatePages,
            Category = CommandCategory.Pages, Group = MenuGroup.Editing, SupportsMultiSelection = true,
            Keywords = new[] { "дублировать", "копия страницы", "duplicate", "размножить" },
            Unavailable = NeedsEditableDocument,
        };

        // ---------- Выбранный объект ----------
        yield return new CommandDescriptor
        {
            Id = CommandIds.Delete, TitleKey = "UxDeleteObject", Glyph = Icons.Delete,
            Category = CommandCategory.Edit, Group = MenuGroup.Dangerous, Shortcut = "Delete",
            Keywords = new[] { "удалить объект", "стереть", "delete" },
            Unavailable = c => !c.HasObjectSelection ? "UxNoObjectSelection" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.DuplicateObject, TitleKey = "UxDuplicateObject", Glyph = Icons.DuplicateObject,
            Category = CommandCategory.Edit, Group = MenuGroup.Editing,
            Keywords = new[] { "дублировать объект", "копия объекта" },
            Unavailable = c => !c.HasObjectSelection ? "UxNoObjectSelection" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.BringForward, TitleKey = "UxBringForward", Glyph = Icons.BringForward,
            Category = CommandCategory.Content, Group = MenuGroup.Arrange,
            Keywords = new[] { "вперёд", "поверх", "на передний план" },
            Unavailable = c => !c.HasObjectSelection ? "UxNoObjectSelection" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.SendBackward, TitleKey = "UxSendBackward", Glyph = Icons.SendBackward,
            Category = CommandCategory.Content, Group = MenuGroup.Arrange,
            Keywords = new[] { "назад", "под низ", "на задний план" },
            Unavailable = c => !c.HasObjectSelection ? "UxNoObjectSelection" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.ObjectProperties, TitleKey = "UxObjectProperties", Glyph = Icons.ObjectProperties,
            Category = CommandCategory.Edit, Group = MenuGroup.Properties,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "свойства объекта", "размер объекта", "положение" },
            Unavailable = c => !c.HasObjectSelection ? "UxNoObjectSelection" : null,
        };

        // ---------- Просмотр ----------
        yield return Safe(CommandIds.ZoomIn, "ZoomIn", Icons.ZoomIn, CommandCategory.View,
            "Ctrl++", new[] { "крупнее", "увеличить", "zoom in", "приблизить", "масштаб" });
        yield return Safe(CommandIds.ZoomOut, "ZoomOut", Icons.ZoomOut, CommandCategory.View,
            "Ctrl+-", new[] { "мельче", "уменьшить", "zoom out", "отдалить", "масштаб" });
        yield return Safe(CommandIds.RotateViewRight, "RotateViewRight", Icons.RotateRight, CommandCategory.View,
            "", new[] { "поворот", "повернуть вид", "по часовой", "rotate view", "clockwise", "повернути" });
        yield return Safe(CommandIds.RotateViewLeft, "RotateViewLeft", Icons.RotateLeft, CommandCategory.View,
            "", new[] { "поворот", "повернуть вид", "против часовой", "rotate view", "counterclockwise", "повернути" });
        yield return Safe(CommandIds.ZoomActual, "ZoomActual", Icons.ZoomActual, CommandCategory.View,
            "Ctrl+1", new[] { "фактический размер", "100", "actual size" });
        yield return Safe(CommandIds.FitWidth, "ZoomFitWidth", Icons.FitWidth, CommandCategory.View,
            "", new[] { "по ширине", "fit width", "вписать по ширине" });
        yield return Safe(CommandIds.FitPage, "ZoomFitPage", Icons.FitPage, CommandCategory.View,
            "Ctrl+0", new[] { "страница целиком", "fit page", "вписать страницу" });
        yield return Safe(CommandIds.Find, "Find", Icons.Search, CommandCategory.View,
            "Ctrl+F", new[] { "поиск", "найти", "search", "find" });
        yield return new CommandDescriptor
        {
            Id = CommandIds.SearchWorkspace, TitleKey = "GlobalFindTitle", DescriptionKey = "GlobalFindHint",
            Glyph = Icons.FolderOpen, Category = CommandCategory.View, Group = MenuGroup.Quick,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+Shift+F", OpensDialog = true,
            Keywords = ["поиск по вкладкам", "поиск по папке", "найти в файлах", "search tabs", "find in folder", "пошук у папці"],
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.FindSelection, TitleKey = "UxFindSelection", Glyph = Icons.FindSelection,
            Category = CommandCategory.View, Group = MenuGroup.Quick, Danger = CommandDanger.Safe,
            Keywords = new[] { "найти это", "искать выделенное", "найти такой же текст" },
            Unavailable = c => !c.HasTextSelection ? "UxNoTextSelection" : null,
        };
        yield return Safe(CommandIds.ToggleOrganize, "OrganizeTooltip", Icons.Organize, CommandCategory.View,
            "", new[] { "систематизация", "порядок страниц", "миниатюры", "organize" });
        yield return Safe(CommandIds.ToggleOutline, "PanelTabOutline", Icons.Outline, CommandCategory.View,
            "", new[] { "оглавление", "закладки", "outline", "содержание" });
        yield return Safe(CommandIds.ToggleCommentsPanel, "CommentsPanel", Icons.CommentsPanel, CommandCategory.Comments,
            "", new[] { "панель комментариев", "список замечаний", "comments" });

        // ---------- Страницы ----------
        yield return Page(CommandIds.RotateRight, "RotateRight", Icons.RotateRight,
            new[] { "повернуть вправо", "перевернуть", "rotate right", "поворот" }) with { Shortcut = "Ctrl+Shift++" };
        yield return Page(CommandIds.RotateLeft, "RotateLeft", Icons.RotateLeft,
            new[] { "повернуть влево", "перевернуть", "rotate left", "поворот" }) with { Shortcut = "Ctrl+Shift+-" };
        // Whole-document turns use full circular arrows. Keep them distinct
        // from the quarter-turn arrows for individual pages in the tools list.
        yield return new CommandDescriptor
        {
            Id = CommandIds.RotateAllRight, TitleKey = "RotateAllRight", Glyph = Icons.Refresh,
            Category = CommandCategory.Pages, Group = MenuGroup.Primary, Unavailable = NeedsEditableDocument,
            Keywords = ["повернуть весь документ", "все страницы вправо", "rotate all pages clockwise", "усі сторінки праворуч"],
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.RotateAllLeft, TitleKey = "RotateAllLeft", Glyph = Icons.ResetLayout,
            Category = CommandCategory.Pages, Group = MenuGroup.Primary, Unavailable = NeedsEditableDocument,
            Keywords = ["повернуть весь документ", "все страницы влево", "rotate all pages counterclockwise", "усі сторінки ліворуч"],
        };
        yield return Page(CommandIds.Rotate180, "Rotate180", Icons.Rotate180,
            new[] { "перевернуть", "180", "вверх ногами", "rotate 180" });
        yield return new CommandDescriptor
        {
            Id = CommandIds.DeletePages, TitleKey = "DeletePages", Glyph = Icons.DeletePages,
            Category = CommandCategory.Pages, Group = MenuGroup.Dangerous,
            SupportsMultiSelection = true,
            Keywords = new[] { "удалить страницу", "удалить страницы", "delete page", "видалити сторінку", "видалити сторінки", "убрать страницы", "delete pages" },
            Unavailable = c => NeedsEditableDocument(c)
                ?? (c.PageCount > 0 && c.PageCount <= Math.Max(c.SelectedCount, 1)
                    ? "UxCannotDeleteAllPages" : null),
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.SendPagesToDocument, TitleKey = "SendPagesTo", Glyph = Icons.SendPages,
            Category = CommandCategory.Pages, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true, SupportsMultiSelection = true,
            Keywords = new[] { "в другой документ", "в другую вкладку", "перенести страницы",
                               "переместить в документ", "send pages" },
            Unavailable = NeedsSecondDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.ExtractPages, TitleKey = "ExtractPages", Glyph = Icons.ExtractPages,
            Category = CommandCategory.Pages, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true, SupportsMultiSelection = true,
            Keywords = new[] { "извлечь", "вытащить", "сохранить страницы", "extract pages" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.PageProperties, TitleKey = "UxPageProperties", Glyph = Icons.PageProperties,
            Category = CommandCategory.Pages, Group = MenuGroup.Properties,
            Danger = CommandDanger.Safe, OpensDialog = true, SupportsMultiSelection = true,
            Keywords = new[] { "свойства страницы", "размер страницы", "page size" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.PrintSelectedPages, TitleKey = "UxPrintSelected", Glyph = Icons.Print,
            Category = CommandCategory.Print, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true, SupportsMultiSelection = true,
            Keywords = new[] { "печать выбранных", "распечатать страницы" },
            Unavailable = NeedsPrintableDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.PrintCurrentPage, TitleKey = "UxPrintCurrent", Glyph = Icons.Print,
            Category = CommandCategory.Print, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "печать страницы", "распечатать эту страницу" },
            Unavailable = NeedsPrintableDocument,
        };

        // ---------- Содержимое ----------
        yield return Content(CommandIds.AddText, "AddTextMenu", Icons.AddText, true,
            new[] { "добавить текст", "надпись", "текстовый блок", "add text", "text box" });
        yield return Content(CommandIds.InsertImage, "InsertImageMenu", Icons.InsertImage, true,
            new[] { "вставить изображение", "картинка", "фото", "insert image" });
        yield return new CommandDescriptor
        {
            Id = CommandIds.AdjustImage, TitleKey = "IxAdjust", DescriptionKey = "IxAdjustHint",
            Glyph = Icons.Layers, Category = CommandCategory.Content, Group = MenuGroup.Primary, OpensDialog = true,
            Keywords = ["убрать фон", "удалить фон", "remove background", "прибрати фон", "прозрачность",
                "прозорість", "opacity", "layer", "за текстом", "под текст", "фон подписи"],
            Unavailable = NeedsImage,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.RepeatImage, TitleKey = "IxRepeat", DescriptionKey = "IxRepeatHelp",
            Glyph = Icons.DuplicatePages, Category = CommandCategory.Content, Group = MenuGroup.Primary, OpensDialog = true,
            Keywords = ["повторить подпись", "повторити підпис", "repeat signature", "repeat image", "на всех страницах"],
            Unavailable = c => NeedsImage(c) ?? (c.PageCount < 2 ? "IxRepeatMore" : null),
        };
        yield return Content(CommandIds.InsertSignatureImage, "InsertSignatureMenu", Icons.InsertSignature, true,
            new[] { "подпись", "signature", "sign", "підпис", "убрать фон", "удалить фон", "remove background", "прибрати фон", "прозрачность", "прозорість", "подпись картинкой", "факсимиле", "вставить подпись" });
        yield return new CommandDescriptor
        {
            Id = CommandIds.EditText, TitleKey = "UxEditText", DescriptionKey = "TextEditTool", Glyph = Icons.EditText, Category = CommandCategory.Content, Group = MenuGroup.Primary,
            Keywords = new[] { "редактировать текст", "изменить текст", "правка текста", "edit text" },
            Unavailable = NeedsEditableDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.EditImageInPaint, TitleKey = "PaintEditImageMenu", Glyph = Icons.PaintImage,
            Category = CommandCategory.Content, Group = MenuGroup.Special, OpensDialog = true,
            Touch = TouchSuitability.NeedsPrecision,
            Keywords = new[] { "paint", "пейнт", "редактировать изображение", "картинка" },
            Unavailable = c => NeedsEditableDocument(c) ?? (!c.HasImageEditor ? "UxNoImageEditor" : null),
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.EditRegionInPaint, TitleKey = "PaintEditRegionMenu", Glyph = Icons.PaintRegion,
            Category = CommandCategory.Content, Group = MenuGroup.Special, OpensDialog = true,
            Touch = TouchSuitability.NeedsPrecision,
            Keywords = new[] { "paint", "пейнт", "редактировать область", "кусок страницы" },
            Unavailable = c => NeedsEditableDocument(c) ?? (!c.HasImageEditor ? "UxNoImageEditor" : null),
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.EditPageInPaint, TitleKey = "PaintEditMenu", Glyph = Icons.PaintPage,
            Category = CommandCategory.Content, Group = MenuGroup.Special, OpensDialog = true,
            Touch = TouchSuitability.NeedsPrecision,
            Keywords = new[] { "paint", "пейнт", "редактировать страницу", "внешний редактор" },
            Unavailable = c => NeedsEditableDocument(c) ?? (!c.HasImageEditor ? "UxNoImageEditor" : null),
        };
        yield return Content(CommandIds.HeaderFooter, "HeaderFooterMenu", Icons.HeaderFooter, true,
            new[] { "колонтитулы", "номера страниц", "header", "footer" });
        yield return Content(CommandIds.Watermark, "WatermarkMenu", Icons.Watermark, true,
            new[] { "водяной знак", "watermark", "черновик", "копия" });

        // ---------- Комментарии ----------
        yield return Comment(CommandIds.AddNote, "UxNote", "NoteTool", Icons.Note,
            new[] { "заметка", "комментарий", "note", "примечание" });
        yield return new CommandDescriptor
        {
            Id = CommandIds.Highlight, TitleKey = "UxHighlight", DescriptionKey = "HighlightTool", Glyph = Icons.Highlight, Category = CommandCategory.Comments, Group = MenuGroup.Quick,
            Keywords = new[] { "маркер", "выделение", "highlight", "подсветить" },
            Unavailable = NeedsEditableDocument,
        };
        yield return Markup(CommandIds.Underline, "UxUnderline", Icons.Underline,
            new[] { "подчеркнуть", "underline" });
        yield return Markup(CommandIds.Strikeout, "UxStrikeout", Icons.Strikeout,
            new[] { "зачеркнуть", "strikeout", "перечеркнуть" });
        yield return Comment(CommandIds.AddRect, "RectTool", "", Icons.Rectangle,
            new[] { "рамка", "прямоугольник", "rectangle" });
        yield return Comment(CommandIds.AddEllipse, "EllipseTool", "", Icons.Ellipse,
            new[] { "овал", "круг", "ellipse" });
        yield return Comment(CommandIds.DrawPencil, "UxPencil", "DrawPencilTool", Icons.Pencil,
            new[] { "карандаш", "рисовать", "pencil", "от руки" });
        yield return Comment(CommandIds.DrawLine, "UxLine", "DrawLineTool", Icons.Line,
            new[] { "линия", "line", "прямая" });
        yield return Comment(CommandIds.DrawArrow, "UxArrow", "DrawArrowTool", Icons.Arrow,
            new[] { "стрелка", "arrow", "указатель" });
        yield return new CommandDescriptor
        {
            Id = CommandIds.RestoreStroke, TitleKey = "DrawRestoreFree", Glyph = Icons.RestoreStroke,
            DescriptionKey = "DrawRestoreFreeHint",
            Category = CommandCategory.Comments, Group = MenuGroup.Quick,
            Keywords = new[] { "вернуть штрих", "как было", "от руки", "не выпрямлять" },
            Unavailable = NeedsDocument,
        };

        // ---------- Измерение ----------
        yield return Measure(CommandIds.MeasureDistance, "MeasureDistance", "MeasureDistanceTool", Icons.MeasureDistance,
            new[] { "измерить", "расстояние", "длина", "линейка", "размер", "measure", "distance", "ruler" });
        yield return Measure(CommandIds.MeasurePerimeter, "MeasurePerimeter", "MeasurePerimeterTool", Icons.MeasurePerimeter,
            new[] { "периметр", "ломаная", "длина контура", "perimeter", "polyline" });
        yield return Measure(CommandIds.MeasureArea, "MeasureArea", "MeasureAreaTool", Icons.MeasureArea,
            new[] { "площадь", "контур", "area", "квадратные метры" });
        yield return new CommandDescriptor
        {
            Id = CommandIds.MeasureCalibrate, TitleKey = "MeasureCalibrate", DescriptionKey = "MeasureCalibrateTool",
            Glyph = Icons.MeasureCalibrate, Category = CommandCategory.Measure, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "масштаб", "калибровка", "калибровать", "1:200", "scale", "calibrate" },
            Unavailable = NeedsDocument,
        };

        // ---------- Формы ----------
        yield return new CommandDescriptor
        {
            Id = CommandIds.ToggleFormMode, TitleKey = "FormMode", DescriptionKey = "FormHint", Glyph = Icons.FormFill, Category = CommandCategory.Forms, Group = MenuGroup.Primary,
            Danger = CommandDanger.Safe,
            Keywords = new[] { "формы", "заполнить", "анкета", "forms" },
            Unavailable = c => NeedsDocument(c) ?? (c.SupportsForms ? null : "V4NoForm"),
        };

        // ---------- Защита ----------
        yield return new CommandDescriptor
        {
            Id = CommandIds.Redact, TitleKey = "RedactShort", DescriptionKey = "RedactTool", Glyph = Icons.Redact, Category = CommandCategory.Security, Group = MenuGroup.Dangerous,
            Danger = CommandDanger.Irreversible,
            Keywords = new[] { "вымарать", "удалить секретное", "redaction", "зачернить" },
            Unavailable = NeedsEditableDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.ProtectWithPassword, TitleKey = "ProtectPdf", Glyph = Icons.Protect,
            Category = CommandCategory.Security, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "пароль", "защитить", "шифрование", "protect", "password" },
            Unavailable = c => NeedsDocument(c) ?? (!c.HasQpdf ? "UxNoQpdf" : null),
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.SignWithCertificate, TitleKey = "SignMenu", Glyph = Icons.Sign,
            Category = CommandCategory.Security, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "подписать", "цифровая подпись", "сертификат", "digital signature", "sign digitally", "цифровий підпис" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.VerifySignature, TitleKey = "UxVerifySignature", Glyph = Icons.Signatures,
            Category = CommandCategory.Security, Group = MenuGroup.Primary,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "проверить подпись", "verify signature", "подписи документа" },
            Unavailable = c => !c.IsSigned ? "UxNoSignature" : null,
        };

        // ---------- Ссылки и закладки ----------
        yield return new CommandDescriptor
        {
            Id = CommandIds.OpenLink, TitleKey = "UxOpenLink", Glyph = Icons.Link,
            Category = CommandCategory.View, Group = MenuGroup.Primary, Danger = CommandDanger.Safe,
            Keywords = new[] { "открыть ссылку", "перейти по ссылке" },
            Unavailable = c => c.Kind != SelectionKind.Link ? "UxWrongSelection" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.CopyLinkAddress, TitleKey = "UxCopyLinkAddress", Glyph = Icons.Copy,
            Category = CommandCategory.Edit, Group = MenuGroup.Clipboard, Danger = CommandDanger.Safe,
            Keywords = new[] { "копировать адрес", "скопировать ссылку" },
            Unavailable = c => c.Kind != SelectionKind.Link ? "UxWrongSelection" : null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.GoToBookmark, TitleKey = "UxGoToBookmark", Glyph = Icons.Bookmark,
            Category = CommandCategory.View, Group = MenuGroup.Primary, Danger = CommandDanger.Safe,
            Keywords = new[] { "перейти к закладке", "оглавление" },
            Unavailable = c => c.Kind != SelectionKind.Bookmark ? "UxWrongSelection" : null,
        };

        // ---------- Распознавание и печать ----------
        yield return new CommandDescriptor
        {
            Id = CommandIds.Ocr, TitleKey = "OcrMenu", Glyph = Icons.Ocr,
            Category = CommandCategory.Recognition, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "распознать", "ocr", "скан", "текст со скана", "оцр" },
            Unavailable = c => NeedsDocument(c) ?? (!c.HasOcr ? "UxNoOcr" : null),
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.Print, TitleKey = "Print", DescriptionKey = "PrintTooltip", Glyph = Icons.Print,
            Category = CommandCategory.Print, Group = MenuGroup.Primary,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+P", OpensDialog = true,
            Keywords = new[] { "печать", "распечатать", "print", "роздрукувати", "друк", "копии", "копії", "копій", "copies", "число копий", "кількість копій", "number of copies", "принтер" },
            Unavailable = NeedsPrintableDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.PrintQueue, TitleKey = "PrintQueueTitle", Glyph = Icons.PrintQueue,
            Category = CommandCategory.Print, Group = MenuGroup.Primary,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "очередь печати", "отменить печать", "что печатается", "print queue" },
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.BatchPrint, TitleKey = "BpTitle", Glyph = Icons.BatchPrint,
            DescriptionKey = "BatchPrintDesc",
            Category = CommandCategory.Print, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "пакетная печать", "много файлов", "batch print" },
        };

        // ---------- Преобразование ----------
        yield return Tool(CommandIds.ImproveScans, "IxImprove", Icons.PaintImage,
            new[] { "контраст", "качество", "резкость", "улучшить скан", "улучшить качество", "покращити", "покращити якість", "improve quality", "sharpen", "contrast" });
        yield return Tool(CommandIds.CaptureRegion, "IxCapture", Icons.ExportImages,
            new[] { "фрагмент", "скриншот", "выделение", "область", "распознать", "snapshot", "распознать область", "розпізнати область", "ocr area", "png",
                    "печать области", "напечатать фрагмент", "print area", "print selection", "друк області", "друк фрагмента" });
        yield return Tool(CommandIds.ReadingMarks, "IxMarks", Icons.Bookmark,
            new[] { "закладки", "закладки читання", "мои закладки", "личные", "запомнить", "bookmarks", "reading" });
        yield return Tool(CommandIds.OptimizeDocument, "OptimizeDocMenu", Icons.Optimize,
            new[] { "оптимизировать", "сжать", "стиснути", "зменшити розмір", "reduce file size", "уменьшить размер", "compress", "линеаризовать",
                    "быстрый просмотр в сети", "оптимизировать картинки",
                    "скан", "кривой скан", "выровнять наклон", "кривая страница",
                    "убрать шум", "почистить скан", "выровнять фон", "засвет", "серый фон",
                    "качество страниц", "deskew", "despeckle", "optimize" });
        yield return Tool(CommandIds.ExportImages, "ExportImagesMenu", Icons.ExportImages,
            new[] { "экспорт страниц", "в картинки", "png", "jpeg" });
        yield return Tool(CommandIds.ExportWord, "ExportWordMenu", Icons.ExportWord,
            new[] { "в word", "docx", "ворд", "word", "в текстовый редактор",
                    "редактируемый документ", "конвертировать в word" });
        yield return Tool(CommandIds.ExportExcel, "ExportExcelMenu", Icons.ExportExcel,
            new[] { "в excel", "таблицы", "xlsx", "эксель", "excel", "таблица в эксель",
                    "распознать таблицы", "выгрузить таблицы" });
        yield return Tool(CommandIds.ExtractText, "ExtractTextMenu", Icons.ExtractText,
            new[] { "текст в файл", "извлечь текст", "txt" });
        yield return new CommandDescriptor
        {
            Id = CommandIds.CreateFromImages, TitleKey = "FromImagesMenu", Glyph = Icons.FromImages,
            DescriptionKey = "FromImagesDesc",
            Category = CommandCategory.Convert, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "pdf из картинок", "собрать из фото", "сканы в pdf" },
        };
        // Объединение и сравнение берут файлы с диска: открытый документ им не
        // нужен, поэтому они доступны и со стартового экрана.
        yield return Tool(CommandIds.MergePdfs, "MergeMenu", Icons.Merge,
            new[] { "объединить", "склеить", "merge", "несколько файлов" }) with
        {
            DescriptionKey = "MergeDesc", Unavailable = null,
        };
        yield return Tool(CommandIds.CompareDocuments, "CompareMenu", Icons.Compare,
            new[] { "сравнить", "различия", "compare", "две версии" }) with
        {
            DescriptionKey = "CompareDesc", Unavailable = null,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.Workspace, TitleKey = "WsTitle", Glyph = Icons.FolderOpen,
            DescriptionKey = "WsDescription", Category = CommandCategory.Convert, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "архив", "поиск по папке", "профили", "версии", "размер", "search", "versions", "target size" },
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.BatchProcess, TitleKey = "BatchMenu", Glyph = Icons.Batch,
            DescriptionKey = "BatchDesc",
            Category = CommandCategory.Convert, Group = MenuGroup.Special,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "пакетная обработка", "много файлов", "batch" },
        };

        // ---------- Документ целиком ----------
        yield return Tool(CommandIds.ShowLayers, "LayersMenu", Icons.Layers,
            new[] { "слои", "ocg", "layers", "видимость слоёв" });
        yield return Tool(CommandIds.ShowAttachments, "AttachmentsMenu", Icons.Attachments,
            new[] { "вложения", "приложенные файлы", "attachments" });

        // ---------- Окно ----------
        yield return new CommandDescriptor
        {
            Id = CommandIds.NewWindow, TitleKey = "NewWindow", Glyph = Icons.NewWindow,
            Category = CommandCategory.Window, Group = MenuGroup.Quick, Danger = CommandDanger.Safe,
            Keywords = new[] { "новое окно", "new window" },
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.NextTab, TitleKey = "UxNextTab", Glyph = Icons.ChevronRight,
            Category = CommandCategory.Window, Group = MenuGroup.Quick,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+Tab",
            Keywords = new[] { "следующая вкладка", "next tab" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.PreviousTab, TitleKey = "UxPreviousTab", Glyph = Icons.ChevronLeft,
            Category = CommandCategory.Window, Group = MenuGroup.Quick,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+Shift+Tab",
            Keywords = new[] { "предыдущая вкладка", "previous tab" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.DetachTab, TitleKey = "DetachTab", Glyph = Icons.DetachTab,
            Category = CommandCategory.Window, Group = MenuGroup.Special, Danger = CommandDanger.Safe,
            Keywords = new[] { "открепить", "в отдельное окно", "detach" },
            Unavailable = NeedsDocument,
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.CommandPalette, TitleKey = "UxCommandPalette", Glyph = Icons.AllCommands,
            DescriptionKey = "PaletteDesc",
            Category = CommandCategory.Window, Group = MenuGroup.Quick,
            Danger = CommandDanger.Safe, Shortcut = "Ctrl+K", OpensDialog = true,
            Keywords = new[] { "все команды", "палитра", "найти команду", "command palette" },
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.About, TitleKey = "About", Glyph = Icons.About,
            Category = CommandCategory.Help, Group = MenuGroup.Properties,
            Danger = CommandDanger.Safe, OpensDialog = true,
            Keywords = new[] { "о программе", "версия", "about", "лицензии" },
        };
        yield return new CommandDescriptor
        {
            Id = CommandIds.Support, TitleKey = "SupportProject", Glyph = Icons.Support,
            Category = CommandCategory.Help, Group = MenuGroup.Properties,
            Danger = CommandDanger.Safe,
            Keywords = new[] { "поддержать", "донат", "кофе", "support", "donate", "coffee" },
        };
    }

    // ----- Общие правила доступности -----

    private static string? NeedsDocument(SelectionContext c) =>
        !c.HasDocument ? "UxNoDocument" : null;

    /// <summary>Отправлять страницы некуда, пока открыт один документ.</summary>
    private static string? NeedsSecondDocument(SelectionContext c) =>
        !c.HasDocument ? "UxNoDocument" : c.OpenDocumentCount < 2 ? "UxNeedsSecondDocument" : null;

    private static string? NeedsEditableDocument(SelectionContext c) =>
        !c.HasDocument ? "UxNoDocument" : !c.AllowsEditing ? "UxEditForbidden" : null;

    private static string? NeedsImage(SelectionContext c) =>
        NeedsEditableDocument(c) ?? (c.HasSelectedImage || c.Kind == SelectionKind.Image ? null : "IxPickImage");

    private static string? NeedsPrintableDocument(SelectionContext c) =>
        !c.HasDocument ? "UxNoDocument" : !c.AllowsPrinting ? "UxPrintForbidden" : null;

    // ----- Заготовки, чтобы каталог читался, а не тонул в повторах -----

    private static CommandDescriptor Safe(
        string id, string titleKey, string glyph, CommandCategory category,
        string shortcut, string[] keywords) => new()
    {
        Id = id, TitleKey = titleKey, Glyph = glyph, Category = category,
        Group = MenuGroup.Quick, Danger = CommandDanger.Safe,
        Shortcut = shortcut, Keywords = keywords, Unavailable = NeedsDocument,
    };

    private static CommandDescriptor Page(string id, string titleKey, string glyph, string[] keywords) => new()
    {
        Id = id, TitleKey = titleKey, Glyph = glyph,
        Category = CommandCategory.Pages, Group = MenuGroup.Primary,
        SupportsMultiSelection = true, Keywords = keywords, Unavailable = NeedsEditableDocument,
    };

    private static CommandDescriptor Content(
        string id, string titleKey, string glyph, bool dialog, string[] keywords) => new()
    {
        Id = id, TitleKey = titleKey, Glyph = glyph,
        Category = CommandCategory.Content, Group = MenuGroup.Editing,
        OpensDialog = dialog, Keywords = keywords, Unavailable = NeedsEditableDocument,
    };

    private static CommandDescriptor Comment(
        string id, string titleKey, string descriptionKey, string glyph, string[] keywords) => new()
    {
        Id = id, TitleKey = titleKey, DescriptionKey = descriptionKey, Glyph = glyph,
        Category = CommandCategory.Comments, Group = MenuGroup.Editing, Keywords = keywords,
        Unavailable = NeedsEditableDocument,
    };

    /// <summary>Измерение не меняет документ, пока не поставлена отметка, поэтому доступно и в защищённом файле — для чтения.</summary>
    private static CommandDescriptor Measure(
        string id, string titleKey, string descriptionKey, string glyph, string[] keywords) => new()
    {
        Id = id, TitleKey = titleKey, DescriptionKey = descriptionKey, Glyph = glyph,
        Category = CommandCategory.Measure, Group = MenuGroup.Editing,
        Danger = CommandDanger.Safe, Keywords = keywords, Unavailable = NeedsDocument,
    };

    /// <summary>Разметка текста: работает только по выделению, поэтому без него бессмысленна.</summary>
    private static CommandDescriptor Markup(string id, string titleKey, string glyph, string[] keywords) => new()
    {
        Id = id, TitleKey = titleKey, Glyph = glyph,
        Category = CommandCategory.Comments, Group = MenuGroup.Quick, Keywords = keywords,
        Unavailable = c => NeedsEditableDocument(c) ?? (!c.HasTextSelection ? "UxNoTextSelection" : null),
    };

    private static CommandDescriptor Tool(string id, string titleKey, string glyph, string[] keywords) => new()
    {
        Id = id, TitleKey = titleKey, Glyph = glyph,
        Category = CommandCategory.Convert, Group = MenuGroup.Special,
        Danger = CommandDanger.Safe, OpensDialog = true, Keywords = keywords,
        Unavailable = NeedsDocument,
    };
}
