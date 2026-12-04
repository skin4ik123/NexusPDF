using mupdf;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Устройство-проверка: есть ли на странице прозрачность — полупрозрачная
/// заливка, обводка, текст или картинка, группа с прозрачностью, наложением
/// или выбиванием, мягкая маска. Ничего не рисует.
///
/// Нужна файлу раскладки: PDF-устройство MuPDF рисует группу выбивания
/// («заливка и обводка» с прозрачностью) с прозрачностью предыдущего объекта
/// и делает её бледнее, чем в документе. Лист с прозрачностью сохраняется
/// картинкой, как раньше, — и совпадает с предпросмотром.
/// </summary>
internal sealed class MuPdfTransparencyProbe : FzDevice2
{
    public MuPdfTransparencyProbe()
    {
        use_virtual_fill_path();
        use_virtual_stroke_path();
        use_virtual_fill_text();
        use_virtual_stroke_text();
        use_virtual_fill_shade();
        use_virtual_fill_image();
        use_virtual_fill_image_mask();
        use_virtual_begin_mask();
        use_virtual_begin_group();
    }

    /// <summary>Что нашлось, или null.</summary>
    public string? Found { get; private set; }

    private void Check(float alpha, string what)
    {
        if (alpha < 1f)
            Found ??= what;
    }

    public override void fill_path(fz_context ctx, SWIGTYPE_p_fz_path path, int evenOdd, fz_matrix ctm,
        fz_colorspace cs, SWIGTYPE_p_float color, float alpha, fz_color_params cp) => Check(alpha, "полупрозрачная заливка");

    public override void stroke_path(fz_context ctx, SWIGTYPE_p_fz_path path, fz_stroke_state stroke, fz_matrix ctm,
        fz_colorspace cs, SWIGTYPE_p_float color, float alpha, fz_color_params cp) => Check(alpha, "полупрозрачная линия");

    public override void fill_text(fz_context ctx, fz_text text, fz_matrix ctm, fz_colorspace cs, SWIGTYPE_p_float color,
        float alpha, fz_color_params cp) => Check(alpha, "полупрозрачный текст");

    public override void stroke_text(fz_context ctx, fz_text text, fz_stroke_state stroke, fz_matrix ctm, fz_colorspace cs,
        SWIGTYPE_p_float color, float alpha, fz_color_params cp) => Check(alpha, "полупрозрачный текст");

    public override void fill_shade(fz_context ctx, fz_shade shade, fz_matrix ctm, float alpha, fz_color_params cp) =>
        Check(alpha, "полупрозрачный градиент");

    public override void fill_image(fz_context ctx, fz_image image, fz_matrix ctm, float alpha, fz_color_params cp) =>
        Check(alpha, "полупрозрачная картинка");

    public override void fill_image_mask(fz_context ctx, fz_image image, fz_matrix ctm, fz_colorspace cs,
        SWIGTYPE_p_float color, float alpha, fz_color_params cp) => Check(alpha, "полупрозрачная картинка");

    public override void begin_mask(fz_context ctx, fz_rect area, int luminosity, fz_colorspace cs, SWIGTYPE_p_float bc,
        fz_color_params cp) => Found ??= "мягкая маска";

    public override void begin_group(fz_context ctx, fz_rect area, fz_colorspace cs, int isolated, int knockout,
        int blendmode, float alpha)
    {
        // Изолированная группа страницы без прозрачности безвредна — она есть
        // у многих документов Office.
        if (knockout != 0 || blendmode != 0)
            Found ??= "группа прозрачности";
        Check(alpha, "полупрозрачная группа");
    }
}
