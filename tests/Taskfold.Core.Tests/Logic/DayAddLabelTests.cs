using System.Globalization;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class DayAddLabelTests
{
    static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-GB");
    static readonly DateOnly Today = new(2026, 12, 9);

    [Fact] public void ForToday() => Assert.Equal("Add task to Today, 9 December", DayAddLabel.Make(Today, Today, En));
    [Fact] public void Tomorrow() => Assert.Equal("Add task to Tomorrow, 10 December", DayAddLabel.Make(Today.AddDays(1), Today, En));
    [Fact] public void Later() => Assert.Equal("Add task to Friday 11 December", DayAddLabel.Make(Today.AddDays(2), Today, En));
    [Fact] public void KeyParses() => Assert.Equal("Add task to Friday 11 December", DayAddLabel.Make("2026-12-11", Today, En));
    [Fact] public void BadKey() => Assert.Equal("Add task", DayAddLabel.Make("Overdue", Today, En));
}


