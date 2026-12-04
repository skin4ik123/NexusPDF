using System.Collections.Concurrent;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Один выделенный поток для всех документов движка MuPDF.
///
/// Объекты MuPDF (документ, страница, аннотация) не потокобезопасны: два
/// потока, тронувшие один документ одновременно, портят его кэши. Все вызовы
/// движка документа выстраиваются в очередь этого потока, наружу — только
/// <see cref="Task"/>. Сжатие и запись ревизий работают со своими копиями
/// документов и в эту очередь не встают.
/// </summary>
internal sealed class MuPdfThread : IDisposable
{
    private static readonly Lazy<MuPdfThread> SharedInstance =
        new(() => new MuPdfThread(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static MuPdfThread Shared => SharedInstance.Value;

    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    private MuPdfThread()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "MuPdfEngine",
            // Разбор глубоко вложенных объектов и шрифтов рекурсивен:
            // стандартного мегабайта на кривых файлах не хватало бы.
        };
        _thread.Start();
    }

    public bool IsCurrentThread => Thread.CurrentThread == _thread;

    private void Run()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
            action();
    }

    public Task<T> InvokeAsync<T>(Func<T> func, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.IsCancellationRequested)
        {
            tcs.TrySetCanceled(ct);
            return tcs.Task;
        }

        // Вызов изнутри потока движка (вложенная операция) выполняется сразу:
        // постановка в собственную очередь заперла бы поток навсегда.
        if (IsCurrentThread)
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            return tcs.Task;
        }

        try
        {
            _queue.Add(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }
                try
                {
                    tcs.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
        }
        catch (InvalidOperationException)
        {
            tcs.TrySetException(new ObjectDisposedException(nameof(MuPdfThread)));
        }
        return tcs.Task;
    }

    public Task InvokeAsync(Action action, CancellationToken ct) =>
        InvokeAsync(() =>
        {
            action();
            return true;
        }, ct);

    public void Dispose() => _queue.CompleteAdding();
}
