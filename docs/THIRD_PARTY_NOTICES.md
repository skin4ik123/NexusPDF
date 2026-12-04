# Уведомления о стороннем ПО

NexusPDF использует следующие компоненты. Полные тексты лицензий — по ссылкам
SPDX; при сборке установщика этот файл включается в поставку.

- **.NET Runtime / WPF** — © Microsoft, MIT.
- **CommunityToolkit.Mvvm** — © Microsoft, MIT.
- **Microsoft.Extensions.DependencyInjection** — © Microsoft, MIT.
- **gong-wpf-dragdrop** — © Jan Karger, Steven Kirk и участники, BSD-3-Clause.
- **Serilog**, **Serilog.Sinks.File** — © Serilog Contributors, Apache-2.0.
- **qpdf** — © Jay Berkenbilt и участники, Apache-2.0.
- **Jint** — интерпретатор JavaScript для .NET, © Sebastien Ros и участники, BSD-2-Clause.
- **Acornima** (разбор JavaScript, зависимость Jint) — © Adam Simon и участники, BSD-3-Clause.
- **pdf.js** — JavaScript-API форм Acrobat (`pdf.scripting.js` из `pdfjs-dist` 6.5.438),
  © Mozilla Foundation, Apache-2.0; текст лицензии поставляется в `licenses/pdfjs-LICENSE.txt`.
- **MuPDF** и **MuPDF.NET** — © Artifex Software, Inc., **AGPL-3.0**. Основной
  движок PDF: отрисовка, текст, правка, формы, сохранение, сжатие, печать и
  эскизы PDF в Проводнике Windows. AGPL требует предоставлять получателю копии программы
  и её полный исходный код на тех же условиях; альтернатива — коммерческая
  лицензия Artifex. Подробности — в
  [DEPENDENCY_AND_LICENSE_MATRIX.md](DEPENDENCY_AND_LICENSE_MATRIX.md).
- **MuPDF.Fonts** — шрифты, встроенные в MuPDF.NET (FiraGO, Noto Sans и др.),
  © Carrois Corporate GbR, HERE Europe B.V., The Mozilla Foundation и другие авторы, SIL OFL-1.1.
- **Markdig** — © Alexandre Mutel, BSD-2-Clause (зависимость MuPDF.NET).
- **Newtonsoft.Json** — © James Newton-King, MIT (зависимость MuPDF.NET).
- **SharpZipLib** — © ICSharpCode, MIT (зависимость MuPDF.NET).
- **Fluent UI System Icons** — © Microsoft Corporation, MIT. Из них собран
  шрифт значков программы «NexusPDF Icons».
- **Tesseract OCR** (нативные библиотеки) — © Google и участники, Apache-2.0.
- **Tesseract .NET wrapper** — © Charles Weld и участники, Apache-2.0.
- **Leptonica** — © Dan Bloomberg и участники, BSD-2-Clause.
- **Среда выполнения Microsoft Visual C++** (msvcp140.dll, vcruntime140.dll,
  vcruntime140_1.dll; нужна MuPDF и Tesseract) — © Microsoft, распространяется
  рядом с программой по условиям лицензии Visual Studio (Distributable Code).
- **tessdata_fast** (языковые модели rus/eng) — © Google и участники, Apache-2.0.
- **RapidOcrNet** — © RapidAI и участники, Apache-2.0.
- **ONNX Runtime** (`Microsoft.ML.OnnxRuntime`) — © Microsoft, MIT.
- **PaddleOCR** — модели распознавания PP-OCRv5/PP-OCRv6 и словари символов,
  © PaddlePaddle Authors и участники, Apache-2.0. Файлы моделей и их
  контрольные суммы перечислены в `tools/ocrmodels.lock.json`.
- **SkiaSharp** — © Microsoft и Google, MIT (нативная **Skia** — BSD-3-Clause).
- **Clipper2** — © Angus Johnson, BSL-1.0.
