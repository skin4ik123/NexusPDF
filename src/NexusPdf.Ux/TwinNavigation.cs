namespace NexusPdf.Ux;

/// <summary>One-based navigation for a second view. Zero means there are no pages.</summary>
public sealed class TwinNavigation
{
    public int Page { get; private set; }
    public bool Linked { get; private set; } = true;

    public void SetLinked(bool linked, int primaryPage, int count)
    {
        Linked = linked;
        Refresh(primaryPage, count);
    }

    public void Refresh(int primaryPage, int count, int? retainedPage = null)
    {
        Page = Clamp(Linked ? primaryPage : retainedPage ?? Page, count);
    }

    // Only explicit navigation from the secondary window may scroll the primary view.
    public int? Navigate(int requestedPage, int count)
    {
        Page = Clamp(requestedPage, count);
        return Linked && Page > 0 ? Page : null;
    }

    private static int Clamp(int number, int count) => count <= 0 ? 0 : Math.Clamp(number, 1, count);
}
