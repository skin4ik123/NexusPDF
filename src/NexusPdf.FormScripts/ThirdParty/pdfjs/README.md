# pdf.js — JavaScript-API форм Acrobat

`pdf.scripting.js` — библиотека скриптов форм из pdf.js (Mozilla, лицензия Apache-2.0, текст — `LICENSE`):
реализация объектов `app`, `event`, `this`/документа, полей и функций `AF*` (формат чисел и дат,
проверки, расчёты), которой пользуется Firefox. Взята без изменений из пакета `pdfjs-dist` 6.5.438
(`build/pdf.sandbox.mjs`, исходный текст песочницы, который pdf.js передаёт в QuickJS).

NexusPDF выполняет её в интерпретаторе Jint (`JintFormScriptRuntime`) — без доступа к файлам, сети и
к самой программе, с ограничением времени и памяти.

Обновление: `npm pack pdfjs-dist@<версия>`, из `package/build/pdf.sandbox.mjs` взять первый элемент
массива `const code = [...]` (это строка с исходным текстом) и записать его сюда; проверить тесты
`FormScriptRuntimeTests` и `FormScriptTests`.

SHA-256 текущего файла: c1f7f0c5fa1408d2e0f9e0f9e3934570713f1c0abe583618154be69241f34f16
