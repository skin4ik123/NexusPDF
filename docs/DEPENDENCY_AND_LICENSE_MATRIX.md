# Зависимости и лицензии

> **Внимание: MuPDF — движок всей работы с PDF, и он под AGPL-3.0.**
> MuPDF (Artifex) отрисовывает страницы, читает и правит текст, заполняет
> формы, сохраняет и сжимает документы. Программу поэтому нельзя
> распространять как закрытый продукт: любому получателю копии нужно давать
> и полный исходный код всего приложения на условиях AGPL-3.0. Альтернатива —
> коммерческая лицензия Artifex; убрать MuPDF из поставки нельзя — без него
> программа не открывает PDF.
> Решение принято сознательно: прежний движок (PDFium) требовал обходных
> путей для записи форм и ревизий, терял цвета и градиенты при правке и не
> умел слои сканов, CCITT G4, урезание шрифтов и дедупликацию объектов.
> Эскизы PDF в Проводнике рисует тот же MuPDF; PDFium в поставке больше нет.

Все ОСТАЛЬНЫЕ компоненты совместимы с закрытым коммерческим продуктом.
Обязательство по ним одно: включить тексты лицензий/уведомления в поставку —
файл [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) устанавливается вместе с
программой.

| Зависимость | Версия | Назначение | Лицензия | Закрытый комм. продукт | Уведомления | Источник | Проверка поставки |
| --- | --- | --- | --- | --- | --- | --- | --- |
| .NET 10 (runtime/SDK) | 10.0.400 | платформа | MIT | да | да | dotnet.microsoft.com | подпись Microsoft |
| Microsoft Visual C++ runtime (msvcp140, vcruntime140, vcruntime140_1) | из Visual Studio сборки | нужна нативным MuPDF и Tesseract; кладётся рядом с программой | Visual Studio Distributable Code | да | — | Visual Studio `VC\Redist\MSVC` | подпись Microsoft |
| CommunityToolkit.Mvvm | 8.4.2 | MVVM-генераторы | MIT | да | да | nuget.org | SHA-512 NuGet |
| Microsoft.Extensions.DependencyInjection | 10.0.16 | DI | MIT | да | да | nuget.org | SHA-512 NuGet |
| System.Security.Cryptography.Pkcs / ProtectedData | 10.0.16 | подписи PDF и защита локальных данных | MIT | да | да | nuget.org | SHA-512 NuGet |
| gong-wpf-dragdrop | 4.0.0 | drag-and-drop сетки страниц | BSD-3-Clause | да | да | nuget.org | SHA-512 NuGet |
| Serilog + Sinks.File | 4.4.2 / 7.0.0 | журналирование | Apache-2.0 | да | да | nuget.org | SHA-512 NuGet |
| xunit / xunit.runner.visualstudio (только dev) | 2.9.3 / 4.0.2 | тесты и адаптер | Apache-2.0 | не поставляется | — | nuget.org | SHA-512 NuGet |
| Microsoft.NET.Test.Sdk / System.Drawing.Common (в тестовых проектах) | 18.12.1 / 10.0.16 | запуск тестов и проверка изображений | MIT | — | — | nuget.org | SHA-512 NuGet |
| WiX Toolset (только сборка) | 5.0.2 | MSI-установщик | MS-RL | инструмент сборки, в поставку не входит | — | nuget.org (dotnet tool) | SHA-512 NuGet |

Примечание: WiX **v7** намеренно не используется — требует принятия платного
OSMF EULA; закреплена версия 5.0.2.

| Jint | 4.18.2 | скрипты форм: интерпретатор JavaScript без JIT | BSD-2-Clause | да | да | nuget.org | SHA-512 NuGet |
| Acornima | транзитивно (Jint) | разбор JavaScript | BSD-3-Clause | да | да | nuget.org | SHA-512 NuGet |
| pdf.js `pdf.scripting.js` | 6.5.438 | JavaScript-API форм Acrobat | Apache-2.0 | да | да | npm `pdfjs-dist` (вложен в исходники) | SHA-256 в `src/NexusPdf.FormScripts/ThirdParty/pdfjs/README.md` |
| qpdf | 12.4.0 | структура, оптимизация, AES-шифрование | Apache-2.0 | да | да | официальные бинарники GitHub qpdf/qpdf | SHA-256 пин в `tools/qpdf.lock.json` |
| MuPDF.NET | 4.2.0 | движок PDF: отрисовка, текст, правка, формы, сохранение, сжатие | **AGPL-3.0** (или коммерческая Artifex) | **нет** — см. предупреждение выше | да | nuget.org (Artifex) | SHA-512 NuGet |
| MuPDF.NativeAssets.Windows.X64 | 1.28.6 | нативная библиотека MuPDF (~48 МБ) | **AGPL-3.0** (или коммерческая Artifex) | **нет** | да | nuget.org (Artifex) | SHA-512 NuGet |
| MuPDF.Fonts | транзитивно (MuPDF.NET) | встроенные шрифты MuPDF (Noto, Fira и др.) | SIL OFL-1.1 | да | да | nuget.org (Artifex) | SHA-512 NuGet |
| Markdig, Newtonsoft.Json, SharpZipLib | транзитивно (MuPDF.NET) | служебные библиотеки биндинга | BSD-2-Clause / MIT / MIT | да | да | nuget.org | SHA-512 NuGet |
| Fluent UI System Icons | коммит a3de632 | значки программы: из них собран шрифт «NexusPDF Icons» (`Assets/Fonts/NexusPdfIcons.ttf`) | MIT | да | да | GitHub microsoft/fluentui-system-icons | SHA-256 пин в `tools/icons/fluent.lock.json` |

## Запланированные (ещё не поставляются)

| Зависимость | Назначение | Лицензия | Примечание |
| --- | --- | --- | --- |
| RapidOcrNet + ONNX Runtime | локальный OCR по умолчанию (PaddleOCR PP-OCRv6) | Apache-2.0 / MIT | 16 языковых пакетов, версии и SHA-256 закреплены в `tools/ocrmodels.lock.json` |
| Модели и словари PaddleOCR PP-OCRv5/v6 | наборы символов и распознаватели | Apache-2.0 | загружаются `tools/fetch-ocrmodels.ps1`, поставляются в `tools/ocrmodels` |
| SkiaSharp, Clipper2 | растр и геометрия внутри RapidOcrNet | MIT / BSL-1.0 | транзитивные зависимости |
| Tesseract + tessdata (rus, eng, ukr, kat) | запасной локальный OCR | Apache-2.0 | этап 7; языковые пакеты из tesseract-ocr/tessdata_fast |

## Осознанно отклонённые

- **Другие AGPL-движки (iText без комм. лицензии, PDFsharp-форки с AGPL)** —
  не нужны: MuPDF (тоже AGPL-3.0, см. предупреждение выше) покрывает их задачи.
- **FluentAssertions ≥ 8** — сменила лицензию на платную для коммерческого
  использования; используем голый xunit.

## Обновление зависимостей

Для проверки прямых зависимостей используйте `dotnet list NexusPdf.slnx package --outdated`.
Проверка известных уязвимостей включает и транзитивные зависимости
(`dotnet list NexusPdf.slnx package --vulnerable --include-transitive`).
Нативный MuPDF обновляется вместе с MuPDF.NET. У пакета MuPDF.NativeAssets
своя нумерация версий. После обновления проверьте рендеринг, печать, формы
и обработчик эскизов Проводника. Загрузчик qpdf сверяет SHA-256 с `tools/qpdf.lock.json`.
