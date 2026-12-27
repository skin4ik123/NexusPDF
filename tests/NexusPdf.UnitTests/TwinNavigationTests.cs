using NexusPdf.Ux;

namespace NexusPdf.UnitTests;

public sealed class TwinNavigationTests
{
    [Fact]
    public void Linked_view_tracks_primary_and_can_request_one_scroll()
    {
        var view = new TwinNavigation();
        view.Refresh(11, 15);
        Assert.Equal(11, view.Page);
        Assert.Equal(15, view.Navigate(99, 15));
        Assert.Equal(1, view.Navigate(-1, 15));
        view.Refresh(9, 15);
        Assert.Equal(9, view.Page);
    }

    [Fact]
    public void Independent_view_keeps_its_target_across_moves_and_deletions()
    {
        var view = new TwinNavigation();
        view.Refresh(4, 15);
        view.SetLinked(false, 4, 15);
        Assert.Null(view.Navigate(7, 15));
        view.Refresh(12, 15);
        Assert.Equal(7, view.Page);
        view.Refresh(13, 16, retainedPage: 8);
        Assert.Equal(8, view.Page);
        view.Refresh(2, 5);
        Assert.Equal(5, view.Page);
        view.SetLinked(true, 2, 5);
        Assert.Equal(2, view.Page);
        Assert.Null(view.Navigate(1, 0));
        Assert.Equal(0, view.Page);
    }
}
