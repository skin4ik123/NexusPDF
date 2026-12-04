namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Долгая фоновая работа движка (проверка всего документа, подготовка
/// большой формы) — на своём потоке, а не в общем пуле: секунды работы
/// в пуле задерживали бы продолжения остальных задач программы.
/// </summary>
internal static class Background
{
    public static Task<T> Run<T>(Func<T> work, CancellationToken ct = default) =>
        Task.Factory.StartNew(work, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
