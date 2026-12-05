namespace Taskfold.Core.Tests;

public class InspectorTextSaveTests
{
    static HashSet<string> Keys(params string[] k) => [.. k];

    [Fact]
    public void ATeamTasksTextWaitsForTheFieldToBeLeft()
    {
        Assert.True(InspectorTextSave.DefersAutosave(true, true, Keys("title")));
        Assert.True(InspectorTextSave.DefersAutosave(true, true, Keys("title", "description")));
    }

    [Fact]
    public void DiscreteEditsPersonalTasksAndEmptyChangesSaveAtOnce()
    {
        Assert.False(InspectorTextSave.DefersAutosave(true, true, Keys("title", "priority")));
        Assert.False(InspectorTextSave.DefersAutosave(true, false, Keys("title")));
        Assert.False(InspectorTextSave.DefersAutosave(false, true, Keys("title")));
        Assert.False(InspectorTextSave.DefersAutosave(true, true, Keys()));
    }
}
