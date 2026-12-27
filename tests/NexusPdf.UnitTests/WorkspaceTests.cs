using NexusPdf.Application;
using NexusPdf.Ux;
using Xunit;

namespace NexusPdf.UnitTests;
public class WorkspaceTests
{
    [Fact]
    public void InsertAndReplaceKeepNeighbours()
    {
        var rows = PageAlignment.Align(["a","b","c","d"], ["x","a","b","edited","d"]);
        Assert.Equal([new(-1,0),new(0,1),new(1,2),new(2,3),new(3,4)], rows.AsEnumerable());
        var moved = PageAlignment.Align(["a","b","c"], ["c","a","b"]);
        Assert.Equal(new PagePair(2,0,true),Assert.Single(moved,x=>x.Moved));
    }
    [Fact]
    public void DuplicateAndMissingSheetsAreConsumedOnlyOnce()
    {
        var rng = new Random(8);
        for(int r=0;r<500;r++)
        {
            string[] Values() => Enumerable.Range(0,rng.Next(35)).Select(_ => rng.Next(5).ToString()).ToArray();
            var a=Values(); var b=Values();
            var rows=PageAlignment.Align(a,b);
            Assert.Equal(Enumerable.Range(0,a.Length),rows.Select(p=>p.Left).Where(i=>i>=0));
            Assert.Equal(Enumerable.Range(0,b.Length),rows.Select(p=>p.Right).Where(i=>i>=0).Order());
            Assert.All(rows.Where(p=>p.Moved),p=>Assert.Equal(a[p.Left],b[p.Right]));
        }
    }
    [Fact]
    public void TenThousandPagesNeedOnlyVisibleCards()
    {
        foreach(double offset in new[]{0d,100d,50000d,1e9})
        {
            var r=CardViewport.Measure(10000,920,700,180,275,offset);
            Assert.Equal(5,r.Columns);
            Assert.InRange(r.End-r.Start,1,30);
            Assert.InRange(r.Offset,0,r.Extent-700);
            if(offset>r.Extent) Assert.Equal(10000,r.End);
        }
        Assert.Equal(0,CardViewport.Measure(0,920,700,180,275,0).End);
        Assert.Equal(2,ViewportLayout.CurrentPage([10d,40,80],10));
        Assert.Equal(3,ViewportLayout.CurrentPage([10d,40,80],180));
        Assert.Equal(0,ViewportLayout.CurrentPage([],0));
        var (w,h)=ViewportLayout.PreviewSize(16000,24000);
        Assert.True((long)w*h<=1_500_000);
        Assert.Equal((900,1300),ViewportLayout.PreviewSize(900,1300));
    }
}
