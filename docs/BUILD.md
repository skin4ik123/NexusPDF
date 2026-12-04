# Сборка

## Требования

- Windows 10 22H2 / Windows 11, x64
- .NET SDK 10 (проверено на 10.0.400)

Если SDK ставился в профиль пользователя (`dotnet-install.ps1 -Channel 10.0`),
перед командами задайте окружение:

```powershell
$env:DOTNET_ROOT="$env:USERPROFILE\.dotnet"; $env:PATH="$env:DOTNET_ROOT;$env:PATH"
```

## Команды

```powershell
dotnet build NexusPdf.slnx -c Release        # сборка всего решения
dotnet test tests/NexusPdf.UnitTests         # доменные/инфраструктурные тесты
dotnet test tests/NexusPdf.PdfEngineTests    # интеграционные тесты движка PDF (MuPDF)
./build.ps1                                  # всё сразу + publish в artifacts/
```

Запуск из сборки: `src\NexusPdf.App.Desktop\bin\Release\net10.0-windows\win-x64\NexusPdf.exe [файлы.pdf]`.
Подкаталог `win-x64` появляется потому, что в Release проект собирается вместе
со средой выполнения; в Debug его нет.

## Publish

`build.ps1` публикует self-contained x64-сборку в `artifacts/publish/win-x64`
и считает SHA-256. Нативный MuPDF, которым пользуется и обработчик эскизов
Проводника, приезжает из пакета NuGet; сборки под win-arm64 у MuPDF.NET нет,
поэтому ARM64-версии программы пока нет (x64 работает на ARM64 через эмуляцию).

## qpdf (опционально, для будущих функций)

```powershell
./tools/fetch-qpdf.ps1 -Version <версия> -ExpectedSha256 <sha из релиза>
```

Кладёт `qpdf.exe` в `tools/qpdf` рядом с приложением; без него функции qpdf
просто недоступны (и не показываются в UI).

## Значки

Шрифт значков `src/NexusPdf.App.Desktop/Assets/Fonts/NexusPdfIcons.ttf` и класс
`src/NexusPdf.Ux/Icons.cs` собираются из `tools/icons/icons.tsv` скриптом
`python3 tools/icons/build_icons.py` (нужен fontTools; исходные файлы Fluent UI
System Icons скачиваются по закреплённому коммиту и проверяются по SHA-256).
Значок программы `app.ico` собирает `tools/icons/build_app_icon.sh` из SVG в
`Assets/AppIcon` (нужны rsvg-convert, ImageMagick и Python). Оба результата
лежат в репозитории — для обычной сборки скрипты не нужны. Подробнее —
[UI_REDESIGN_2026-12.md](UI_REDESIGN_2026-12.md).
