using NexusPdf.Domain;

namespace NexusPdf.UnitTests;

public sealed class ReadingAnchorTests
{
    [Fact]
    public void Anchor_follows_insert_move_remove_and_undo()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var model = DocumentModel.ForNewSource(id, "one", 4);
        model.Sources.Add(other, "two");
        ReadingAnchorMap Map() => new(model, s => s);
        var mark = Map().At(2);
        new InsertPagesOperation(0, [new PageRef(other, 1, 0)]).Apply(model);
        Assert.Equal(3, Map().Find(mark));
        new MovePagesOperation([2], 0).Apply(model);
        Assert.Equal(1, Map().Find(mark));
        var delete = new DeletePagesOperation([0]);
        delete.Apply(model);
        Assert.Equal(0, Map().Find(mark));
        delete.Revert(model);
        Assert.Equal(1, Map().Find(mark));
    }

    [Fact]
    public void Repeated_source_pages_are_numbered_separately()
    {
        var id = Guid.NewGuid();
        var model = DocumentModel.ForNewSource(id, "one", 2);
        model.Pages.Add(model.Pages[0]);
        var map = new ReadingAnchorMap(model, s => s);
        Assert.Equal(1, map.Find(new ReadingAnchor("one", 0)));
        Assert.Equal(3, map.Find(new ReadingAnchor("one", 0, 1)));
        Assert.Equal(0, map.Find(new ReadingAnchor("unknown", 0)));
    }
}
