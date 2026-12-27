using System.Runtime.CompilerServices;
using NexusPdf.App.Desktop.ViewModels;

namespace NexusPdf.App.Desktop.Views;

/// <summary>Owned by the document, even if the view is recycled while a font check is running.</summary>
internal sealed class PendingInlineEdits
{
    private static readonly ConditionalWeakTable<DocumentViewModel, PendingInlineEdits> States = new();
    private InlineTextEditor? _editor;
    private Task _pending = Task.CompletedTask;

    internal static PendingInlineEdits Register(DocumentViewModel doc, InlineTextEditor editor)
    {
        var state = States.GetValue(doc, static _ => new PendingInlineEdits());
        state._editor = editor;
        return state;
    }

    internal void Finish(InlineTextEditor editor, Func<Task> apply)
    {
        if (ReferenceEquals(_editor, editor)) _editor = null;
        _pending = ApplyAfterAsync(_pending, apply);
    }

    private static async Task ApplyAfterAsync(Task previous, Func<Task> apply)
    {
        await previous;
        await apply();
    }

    internal static bool HasPending(DocumentViewModel doc) =>
        States.TryGetValue(doc, out var state) && (state._editor != null || !state._pending.IsCompletedSuccessfully);

    internal static async Task FlushAsync(DocumentViewModel doc)
    {
        if (!States.TryGetValue(doc, out var state)) return;
        state._editor?.CommitFromOutside();
        await state._pending;
    }
}
