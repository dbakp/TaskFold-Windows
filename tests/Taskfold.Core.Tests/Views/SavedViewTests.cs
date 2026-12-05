using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Saved views, favorites, view preferences and organisation order.</summary>
public class SavedViewTests
{
    [Fact]
    public void PreferenceKeysRoundTrip()
    {
        foreach (var scope in new[] { TaskScope.Today, TaskScope.Inbox, TaskScope.Upcoming, TaskScope.All, TaskScope.Completed, TaskScope.Project("p1"), TaskScope.Label("l1"), TaskScope.Saved("v1") })
            Assert.Equal(scope, TaskScope.FromPreferenceKey(scope.PreferenceKey));
        Assert.Equal("view:v1", TaskScope.Saved("v1").PreferenceKey);
        Assert.Equal("scope:project:p", TaskScope.Project("p").ScopeOrderKey);
        Assert.Null(TaskScope.FromPreferenceKey("project:"));
        Assert.Null(TaskScope.FromPreferenceKey("planner"));
        Assert.Equal("group:p:none", TaskScope.GroupOrderKey("p", null));
        Assert.Equal("group:p:s", TaskScope.GroupOrderKey("p", "s"));
    }

    [Fact]
    public void NewViewDefaultsAndOrderAfterExisting()
    {
        var v = SavedView.Create("u", [R.O(("id", "a"), ("order_index", 4)), R.O(("id", "b"), ("order_index", 1))], "id1");
        Assert.Equal(5, v.OrderIndex);
        var row = v.ToRow();
        Assert.Equal("list", row.Str("layout")); Assert.Equal("none", row.Str("grouping")); Assert.Equal("manual", row.Str("sort_by"));
        Assert.False(row.Bool("include_completed"));
        Assert.Equal(FilterRule.Pred("today", "").Document().ToJsonString(), row["query_ast"]!.ToJsonString());
        Assert.Equal(0, SavedView.Create("u", []).OrderIndex);
    }

    [Fact]
    public void ChangedFieldsOnlyListWhatDiffers()
    {
        var row = new SavedView { Id = "v", UserId = "u", Name = "Work", QueryAst = FilterRule.Pred("today", "").Document() }.ToRow();
        var model = SavedView.FromRow(row);
        Assert.Empty(model.ChangedFields(row));
        model.Name = "Home"; model.SortBy = "title"; model.IncludeCompleted = true;
        var changed = model.ChangedFields(row);
        Assert.Equal(["name", "sort_by", "include_completed"], changed.Select(p => p.Key).OrderBy(k => k == "name" ? 0 : k == "sort_by" ? 1 : 2));
        var m = model.Save([row])!;
        Assert.Equal(Mutation.Patch, m.Method);
        Assert.Equal(3, m.Fields.Count);
        Assert.Equal(Mutation.Post, new SavedView { Id = "new", Name = "x" }.Save([row])!.Method);
        Assert.Null(SavedView.FromRow(row).Save([row]));
    }

    [Fact]
    public void ToRowPreservesUnknownColumns()
    {
        var row = R.O(("id", "v"), ("name", "A"), ("created_at", "2026-01-01T00:00:00Z"));
        var model = SavedView.FromRow(row); model.Name = "B";
        var back = model.ToRow(row);
        Assert.Equal("2026-01-01T00:00:00Z", back.Str("created_at"));
        Assert.Equal("B", back.Str("name"));
    }

    [Fact]
    public void NameValidation()
    {
        Assert.False(new SavedView { Name = "   " }.CanSave);
        Assert.True(new SavedView { Name = " Work " }.CanSave);
        Assert.Equal("Work", new SavedView { Name = " Work " }.TrimmedName);
        Assert.NotNull(new SavedView { Name = new string('a', 121) }.NameFailure);
        Assert.Null(new SavedView { Name = new string('a', 120) }.NameFailure);
        Assert.Null(new SavedView { Name = string.Concat(Enumerable.Repeat("\U0001F600", 120)) }.NameFailure);
    }

    [Fact]
    public void DeletingAViewDeletesItsFavorite()
    {
        var ms = SavedView.Delete("v1", [R.O(("id", "view:v1"))]);
        Assert.Equal(["saved_views", "favorites"], ms.Select(m => m.Table));
        Assert.Equal("view:v1", ms[1].RecordId);
        Assert.Single(SavedView.Delete("v2", [R.O(("id", "view:v1"))]));
    }

    [Fact]
    public void FavoriteToggleAddsAtEndOrRemoves()
    {
        var favorites = new List<JsonObject> { R.O(("id", "today"), ("order_index", 0)), R.O(("id", "project:p"), ("order_index", 3)) };
        var add = Favorites.Toggle(TaskScope.Saved("v"), "me", favorites);
        Assert.Equal(Mutation.Post, add.Method); Assert.Equal("view:v", add.RecordId);
        Assert.Equal(4, add.Fields.Int("order_index")); Assert.Equal("me", add.Fields.Str("user_id"));
        var remove = Favorites.Toggle(TaskScope.Project("p"), "me", favorites);
        Assert.Equal(Mutation.Delete, remove.Method);
        Assert.Equal(0, Favorites.Toggle(TaskScope.Inbox, "me", []).Fields.Int("order_index"));
        Assert.True(Favorites.IsFavorite(TaskScope.Today, favorites));
        Assert.Equal([TaskScope.Today, TaskScope.Project("p")], Favorites.Scopes(favorites.Append(R.O(("id", "junk"), ("order_index", 9)))));
    }

    [Fact]
    public void OrderChangesWriteOnlyMovedIndices()
    {
        var rows = new[] { R.O(("id", "a"), ("order_index", 0)), R.O(("id", "b"), ("order_index", 1)), R.O(("id", "c"), ("order_index", 2)) };
        var changes = OrganizationOrder.Changes("favorites", rows, ["a", "c", "b"]);
        Assert.Equal(["c", "b"], changes.Select(c => c.RecordId));
        Assert.Equal(1, changes[0].Fields.Int("order_index"));
        Assert.Empty(OrganizationOrder.Changes("favorites", rows, ["a", "b", "c"]));
        Assert.Throws<InvalidOperationException>(() => OrganizationOrder.Changes("favorites", rows, ["a", "b"]));
        Assert.Throws<InvalidOperationException>(() => OrganizationOrder.Changes("tasks", rows, ["a", "b", "c"]));
        var order = OrganizationOrder.Command("saved_views", rows, ["c", "a", "b"]).Single();
        Assert.Equal(Mutation.Order, order.Method); Assert.Equal("c", order.RecordId);
        Assert.Throws<InvalidOperationException>(() => OrganizationOrder.Command("sections", rows, ["c", "a", "b"]));
    }

    [Fact]
    public void ApplyKeepsUnlistedRowsAfterAndSkipsDeleted()
    {
        var rows = new[] { R.O(("id", "a"), ("order_index", 0)), R.O(("id", "b"), ("order_index", 1)), R.O(("id", "c"), ("order_index", 2)) };
        var result = OrganizationOrder.Apply(rows, ["c", "gone"]);
        Assert.Equal(["c", "a", "b"], result.OrderBy(r => r.Int("order_index")).Select(r => r.Id()));
    }

    [Fact]
    public void SavedScopeFieldsLiveOnTheViewRowOthersOnPreferences()
    {
        var views = new List<JsonObject> { R.O(("id", "v"), ("sort_by", "title"), ("layout", "board")) };
        var prefs = new List<JsonObject> { R.O(("id", "view:v"), ("priority_filter", 2), ("sort_by", "date")) };
        var saved = TaskScope.Saved("v");
        Assert.Equal("title", ViewPreferences.Value(saved, "sort_by", "manual", views, prefs)!.GetValue<string>());
        Assert.Equal(2, ViewPreferences.Value(saved, "priority_filter", 0, views, prefs)!.GetValue<int>());
        var set = ViewPreferences.Set(saved, "sort_by", "date", "u", views, prefs)!;
        Assert.Equal("saved_views", set.Table); Assert.Equal(Mutation.Patch, set.Method); Assert.Equal("title", set.Baseline!.Str("sort_by"));
        var pref = ViewPreferences.Set(saved, "priority_filter", 3, "u", views, prefs)!;
        Assert.Equal("view_preferences", pref.Table); Assert.Equal(Mutation.Patch, pref.Method);
        var first = ViewPreferences.Set(TaskScope.Today, "overdue_collapsed", true, "u", views, prefs)!;
        Assert.Equal(Mutation.Post, first.Method); Assert.Equal("today", first.Fields.Str("id")); Assert.Equal("u", first.Fields.Str("user_id"));
        Assert.Null(ViewPreferences.Set(TaskScope.Project("p"), "layout", "list", "u", views, [R.O(("id", "project:p"), ("layout", "list"))]));
        Assert.Null(ViewPreferences.Set(TaskScope.Saved("missing"), "layout", "board", "u", views, prefs));
    }

    [Fact]
    public void ReadAppliesMacDefaultsAndResolvesLayout()
    {
        var s = ViewPreferences.Read(TaskScope.Today, [], []);
        Assert.Equal(new ViewPreferences.Settings("list", "list", "none", "manual", false, 0, false), s);
        var stored = ViewPreferences.Read(TaskScope.Today, [], [R.O(("id", "today"), ("layout", "calendar"), ("priority_filter", 2), ("overdue_collapsed", true), ("include_completed", true))]);
        Assert.Equal("calendar", stored.StoredLayout); Assert.Equal("list", stored.Layout);
        Assert.Equal(2, stored.PriorityFilter); Assert.True(stored.OverdueCollapsed); Assert.True(stored.IncludeCompleted);
    }
}
