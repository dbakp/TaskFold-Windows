using Xunit;

namespace Taskfold.Core.Tests;

public class EditHistoryPeekTests
{
    [Fact]
    public void PeekShowsTheNewestUndoEntryWithoutTakingIt()
    {
        var history = new EditHistory<string>();
        Assert.False(history.TryPeekUndo(out _));
        history.Record("a", "first");
        history.Record("b", "second");
        Assert.True(history.TryPeekUndo(out var top));
        Assert.Equal("second", top);
        Assert.Equal(2, history.UndoCount);
    }
}
