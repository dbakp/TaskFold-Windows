using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class PlaceReminderTests
{
    const string Account = "11111111-1111-4111-8111-111111111111";
    const string TaskId = "90000000-0000-4000-8000-000000000003";

    static PrivatePlace Gym(PlaceBook? book = null) => PrivatePlace.Make(Account, "Gym", 55.6761, 12.5683, 250)!;

    static JsonObject Task(string? generation = "22222222-2222-4222-8222-222222222222", bool completed = false)
    {
        var task = new JsonObject { ["id"] = TaskId, ["title"] = "Pick up the parcel", ["completed"] = completed, ["reminder_specs"] = new JsonArray() };
        if (generation is not null) task["task_generation"] = generation;
        return task;
    }

    // ---- Places ----

    [Fact]
    public void A_place_keeps_micro_degrees_and_round_trips()
    {
        var place = Gym();
        Assert.Equal(55_676_100, place.LatitudeE6);
        Assert.Equal(12_568_300, place.LongitudeE6);
        Assert.Equal(55.6761, place.Latitude, 6);
        Assert.Equal(place, PrivatePlace.FromRaw(place.ToRaw()));
        Assert.True(PlaceIdentity.IsUuid(place.Id) && PlaceIdentity.IsUuid(place.Revision));
    }

    [Theory]
    [InlineData("", 10, 10, 250)]
    [InlineData("  ", 10, 10, 250)]
    [InlineData("Gym", 90.1, 10, 250)]
    [InlineData("Gym", 10, -180.5, 250)]
    [InlineData("Gym", double.NaN, 10, 250)]
    [InlineData("Gym", 10, 10, 99)]
    [InlineData("Gym", 10, 10, 5001)]
    public void A_place_outside_its_limits_is_refused(string name, double lat, double lon, int radius)
        => Assert.Null(PrivatePlace.Make(Account, name, lat, lon, radius));

    [Fact]
    public void A_name_longer_than_120_characters_or_with_control_characters_is_refused()
    {
        Assert.Null(PrivatePlace.Make(Account, new string('a', 121), 1, 1, 200));
        Assert.NotNull(PrivatePlace.Make(Account, new string('a', 120), 1, 1, 200));
        Assert.Null(PrivatePlace.Make(Account, "Gym\u0007", 1, 1, 200));
        Assert.Null(PrivatePlace.Make("", "Gym", 1, 1, 200));
    }

    [Fact]
    public void A_stored_place_with_a_bad_value_is_not_read()
    {
        var raw = Gym().ToRaw();
        raw["radius_m"] = 50;
        Assert.Null(PrivatePlace.FromRaw(raw));
        raw = Gym().ToRaw(); raw["id"] = "not-a-uuid";
        Assert.Null(PrivatePlace.FromRaw(raw));
        raw = Gym().ToRaw(); raw["version"] = 2;
        Assert.Null(PrivatePlace.FromRaw(raw));
        Assert.Null(PrivatePlace.FromRaw(null));
    }

    [Fact]
    public void A_rename_keeps_the_revision_and_a_move_or_resize_changes_it()
    {
        var place = Gym();
        Assert.Equal(place.Revision, place.Editing("Fitness", 55.6761, 12.5683, 250)!.Revision);
        Assert.NotEqual(place.Revision, place.Editing("Gym", 55.7, 12.5683, 250)!.Revision);
        Assert.NotEqual(place.Revision, place.Editing("Gym", 55.6761, 12.5683, 300)!.Revision);
        Assert.Equal(place.Id, place.Editing("Gym", 55.7, 12.5, 300)!.Id);
        Assert.Null(place.Editing("Gym", 95, 12.5, 300));
    }

    [Theory]
    [InlineData("Gym", "55.6761", "12.5683", "250", true)]
    [InlineData("Gym", "55,6761", "12,5683", "250 m", true)]
    [InlineData("Gym", "-33.8688", "151.2093", "5000", true)]
    [InlineData("", "55", "12", "250", false)]
    [InlineData("Gym", "abc", "12", "250", false)]
    [InlineData("Gym", "91", "12", "250", false)]
    [InlineData("Gym", "55", "181", "250", false)]
    [InlineData("Gym", "55", "12", "99", false)]
    [InlineData("Gym", "55", "12", "1.5", false)]
    [InlineData("Gym", "NaN", "12", "250", false)]
    public void Typed_values_are_checked_with_a_sentence_for_each_problem(string name, string lat, string lon, string radius, bool ok)
    {
        var (fields, error) = PlaceFields.Parse(name, lat, lon, radius);
        Assert.Equal(ok, fields is not null);
        Assert.Equal(ok, error is null);
    }

    [Fact]
    public void Names_match_without_case_accents_extra_spaces_or_a_leading_the_or_my()
    {
        Assert.Equal(PlaceNameRules.Key("The Gym"), PlaceNameRules.Key("  my   gym "));
        Assert.Equal(PlaceNameRules.Key("Café"), PlaceNameRules.Key("cafe"));
        Assert.Equal("the", PlaceNameRules.Key("The"));
        Assert.NotEqual(PlaceNameRules.Key("Gym"), PlaceNameRules.Key("Gym 2"));
    }

    // ---- The book ----

    [Fact]
    public void The_book_round_trips_keeps_its_device_and_refuses_duplicates()
    {
        var book = new PlaceBook();
        Assert.Null(book.Add(Gym()));
        Assert.NotNull(book.Add(PrivatePlace.Make(Account, "the gym", 1, 1, 200)!));
        var copy = PlaceBook.FromRaw(book.ToRaw());
        Assert.Equal(book.Device, copy.Device);
        Assert.Equal(book.Places, copy.Places);
        Assert.Equal("Gym", copy.Match(Account, "my gym")!.Name);
        Assert.Null(copy.Match("another-account", "gym"));
        Assert.True(copy.Remove(Account, copy.Places[0].Id));
        Assert.Empty(copy.Places);
    }

    [Fact]
    public void The_book_holds_at_most_fifty_places_and_ignores_damaged_ones()
    {
        var book = new PlaceBook();
        for (var i = 0; i < PlaceBook.Maximum; i++) Assert.Null(book.Add(PrivatePlace.Make(Account, "Place " + i, 1, 1, 200)!));
        Assert.NotNull(book.Add(PrivatePlace.Make(Account, "One more", 1, 1, 200)!));
        var raw = book.ToRaw();
        ((JsonArray)raw["places"]!).Add(new JsonObject { ["version"] = 1 });
        raw["device"] = "bad";
        var read = PlaceBook.FromRaw(raw);
        Assert.Equal(PlaceBook.Maximum, read.Places.Count);
        Assert.True(PlaceIdentity.IsUuid(read.Device));
        Assert.Empty(PlaceBook.FromRaw(null).Places);
    }

    [Fact]
    public void Replacing_a_place_checks_the_name_against_the_others()
    {
        var book = new PlaceBook();
        var gym = Gym(); var office = PrivatePlace.Make(Account, "Office", 1, 1, 200)!;
        book.Add(gym); book.Add(office);
        Assert.NotNull(book.Replace(office with { Name = "My gym" }));
        Assert.Null(book.Replace(office with { Name = "Work" }));
        Assert.NotNull(book.Replace(PrivatePlace.Make(Account, "Ghost", 1, 1, 200)!));
    }

    // ---- Rows ----

    [Fact]
    public void A_place_reminder_row_has_the_shared_form_and_reads_back()
    {
        var book = new PlaceBook(); var place = Gym();
        var once = PlaceReminders.Make(book.Device, Task(), place, PlaceTransition.Arrive, false)!;
        Assert.Equal("location", once["kind"]!.GetValue<string>());
        Assert.Equal(6, once["version"]!.GetValue<long>());
        Assert.Equal(1, once["location_reference"]!["version"]!.GetValue<long>());
        Assert.Equal("arrive", once["location_reference"]!["transition"]!.GetValue<string>());
        Assert.Equal(place.Revision, once["location_reference"]!["place_revision"]!.GetValue<string>());
        Assert.Equal("[\"local\"]", once["channels"]!.ToJsonString());
        var info = PlaceReminders.Parse(once)!;
        Assert.False(info.Repeats); Assert.False(info.IsRequest); Assert.True(info.Enabled);

        var every = PlaceReminders.Make(book.Device, Task(), place, PlaceTransition.Leave, true)!;
        Assert.Equal(7, every["version"]!.GetValue<long>());
        Assert.Equal(2, every["location_reference"]!["version"]!.GetValue<long>());
        Assert.True(PlaceReminders.Parse(every)!.Repeats);
        Assert.Equal(PlaceTransition.Leave, PlaceReminders.Parse(every)!.Transition);
    }

    [Fact]
    public void A_task_without_a_generation_uses_the_legacy_stand_in_and_a_bad_one_is_refused()
    {
        var place = Gym(); var device = new PlaceBook().Device;
        Assert.Equal(PlaceIdentity.LegacyGeneration, PlaceReminders.Make(device, Task(null), place, PlaceTransition.Arrive, false)!["location_reference"]!["task_generation"]!.GetValue<string>());
        Assert.Null(PlaceReminders.Make(device, Task("nonsense"), place, PlaceTransition.Arrive, false));
        Assert.Null(PlaceReminders.Make("nonsense", Task(), place, PlaceTransition.Arrive, false));
    }

    [Fact]
    public void A_row_whose_version_and_repeat_flag_disagree_is_not_valid()
    {
        var row = PlaceReminders.Make(new PlaceBook().Device, Task(), Gym(), PlaceTransition.Arrive, false)!;
        row["version"] = 7;
        Assert.Null(PlaceReminders.Parse(row));
        row = PlaceReminders.Make(new PlaceBook().Device, Task(), Gym(), PlaceTransition.Arrive, false)!;
        row["channels"] = new JsonArray("local", "push");
        Assert.Null(PlaceReminders.Parse(row));
        Assert.Null(PlaceReminders.Parse(new JsonObject { ["kind"] = "relative" }));
    }

    [Fact]
    public void A_place_request_names_a_place_to_be_saved_later()
    {
        var request = PlaceReminders.Request("  Home ", PlaceTransition.Leave, true)!;
        var info = PlaceReminders.Parse(request)!;
        Assert.True(info.IsRequest); Assert.Equal("Home", info.Name); Assert.True(info.Repeats);
        Assert.Null(PlaceReminders.Request(" ", PlaceTransition.Arrive, false));
        Assert.Equal(("Leave Home", "Every visit · waiting for this place to be saved on this device"), PlaceReminders.Text(request, new PlaceBook(), Account));
    }

    [Fact]
    public void A_request_becomes_a_reminder_when_the_place_is_saved_on_this_device()
    {
        var book = new PlaceBook(); book.Add(Gym());
        var task = Task();
        var request = PlaceReminders.Request("my gym", PlaceTransition.Arrive, false)!;
        ((JsonArray)task["reminder_specs"]!).Add(request.DeepClone());
        var resolved = PlaceReminders.Resolving(task, book, Account)!;
        var row = (JsonObject)ReminderSpec.Rows(resolved)[0]!;
        Assert.Equal("location", row["kind"]!.GetValue<string>());
        Assert.Equal(request["id"]!.GetValue<string>(), row["id"]!.GetValue<string>());
        Assert.Equal("my gym", row["requested_name"]!.GetValue<string>());
        Assert.Single(PlaceReminders.Armed([resolved], book, Account));
        Assert.Null(PlaceReminders.Resolving(resolved, book, Account));
        Assert.Null(PlaceReminders.Resolving(task, new PlaceBook(), Account));
    }

    [Fact]
    public void Text_and_status_follow_the_book()
    {
        var book = new PlaceBook(); var place = Gym(); book.Add(place);
        var row = PlaceReminders.Make(book.Device, Task(), place, PlaceTransition.Arrive, false)!;
        Assert.Equal(("Arrive at Gym", "Once"), PlaceReminders.Text(row, book, Account));
        Assert.Equal("On · once", PlaceReminders.Status(row, book, Account));
        book.Replace(place.Editing("Gym", 56, 12.5683, 250)!);
        Assert.StartsWith("The place moved", PlaceReminders.Status(row, book, Account));
        book.Remove(Account, place.Id);
        Assert.StartsWith("This place was removed", PlaceReminders.Status(row, book, Account));
        Assert.Equal("Set on another device", PlaceReminders.Status(row, new PlaceBook(), Account));
        row["enabled"] = false;
        Assert.Equal("Off", PlaceReminders.Status(row, book, Account));
    }

    [Fact]
    public void Apply_appends_replaces_and_refuses_a_duplicate_or_a_changed_row()
    {
        var book = new PlaceBook(); var place = Gym();
        var task = Task();
        var first = PlaceReminders.Make(book.Device, task, place, PlaceTransition.Arrive, false)!;
        Assert.Null(PlaceReminders.Apply(first, task, null));
        var rows = ReminderSpec.Rows(task);
        Assert.Equal(2, rows.Count); // the planned-time row is kept
        Assert.NotNull(PlaceReminders.Apply(PlaceReminders.Make(book.Device, task, place, PlaceTransition.Arrive, false)!, task, null));
        var edited = PlaceReminders.Make(book.Device, task, place, PlaceTransition.Leave, true, first["id"]!.GetValue<string>())!;
        Assert.Null(PlaceReminders.Apply(edited, task, 1));
        Assert.Equal(PlaceTransition.Leave, PlaceReminders.Parse(ReminderSpec.Rows(task)[1])!.Transition);
        Assert.NotNull(PlaceReminders.Apply(edited, task, 0)); // row 0 is the planned-time reminder, not a place
        Assert.NotNull(PlaceReminders.Apply(edited, task, 9));
    }

    [Fact]
    public void Apply_stops_at_the_reminder_limit()
    {
        var book = new PlaceBook(); var task = Task();
        for (var i = 0; i < ReminderSpec.Maximum; i++)
            ((JsonArray)task["reminder_specs"]!).Add(PlaceReminders.Request("Place " + i, PlaceTransition.Arrive, false)!);
        Assert.NotNull(PlaceReminders.Apply(PlaceReminders.Make(book.Device, task, Gym(), PlaceTransition.Arrive, false)!, task, null));
    }

    [Fact]
    public void Usage_counts_reminders_per_place()
    {
        var book = new PlaceBook(); var place = Gym();
        var a = Task(); var b = Task();
        PlaceReminders.Apply(PlaceReminders.Make(book.Device, a, place, PlaceTransition.Arrive, false)!, a, null);
        PlaceReminders.Apply(PlaceReminders.Make(book.Device, b, place, PlaceTransition.Leave, false)!, b, null);
        Assert.Equal(2, PlaceReminders.Usage([a, b])[place.Id]);
    }

    // ---- Which reminders can fire here ----

    [Fact]
    public void Only_enabled_reminders_of_open_tasks_made_on_this_device_at_the_current_place_are_armed()
    {
        var book = new PlaceBook(); var place = Gym(); book.Add(place);
        var task = Task();
        PlaceReminders.Apply(PlaceReminders.Make(book.Device, task, place, PlaceTransition.Arrive, false)!, task, null);
        Assert.Single(PlaceReminders.Armed([task], book, Account));

        Assert.Empty(PlaceReminders.Armed([Task(completed: true)], book, Account));
        Assert.Empty(PlaceReminders.Armed([task], new PlaceBook(), Account)); // another device
        Assert.Empty(PlaceReminders.Armed([task], book, "another-account"));

        var otherGeneration = task.Clone(); otherGeneration["task_generation"] = "33333333-3333-4333-8333-333333333333";
        Assert.Empty(PlaceReminders.Armed([otherGeneration], book, Account)); // a restored or copied task does not inherit it

        var moved = new PlaceBook(); // same device is needed, so rebuild from the stored form
        var stored = book.ToRaw(); ((JsonArray)stored["places"]!)[0]!["revision"] = "44444444-4444-4444-8444-444444444444";
        Assert.Empty(PlaceReminders.Armed([task], PlaceBook.FromRaw(stored), Account));

        var off = task.Clone(); ((JsonObject)((JsonArray)off["reminder_specs"]!)[1]!)["enabled"] = false;
        Assert.Empty(PlaceReminders.Armed([off], book, Account));
    }

    // ---- Trigger ----

    static ArmedPlace Armed(PlaceTransition transition, bool repeats = false, int radius = 250, string key = "k")
        => new(TaskId, "Pick up the parcel", "r", key, PrivatePlace.Make(Account, "Gym", 55.0, 12.0, radius)!, transition, repeats);

    // 0.001 degrees of latitude is about 111 m.
    static PlaceFix At(double metresNorth, double accuracy = 20) => new(55.0 + metresNorth / 111_195.0, 12.0, accuracy);

    [Fact]
    public void Distance_is_haversine()
    {
        Assert.Equal(0, PlaceTrigger.Distance(55, 12, 55, 12), 3);
        Assert.InRange(PlaceTrigger.Distance(55, 12, 56, 12), 111_000, 111_400);
        Assert.Equal(PlaceTrigger.Distance(55, 12, 56, 13), PlaceTrigger.Distance(56, 13, 55, 12), 6);
        Assert.InRange(PlaceTrigger.Distance(0, 0, 0, 180), 20_000_000, 20_030_000);
    }

    [Fact]
    public void Arriving_fires_when_a_reading_moves_from_outside_to_inside()
    {
        var trigger = new PlaceTrigger(); var armed = new[] { Armed(PlaceTransition.Arrive) };
        Assert.Empty(trigger.Observe(At(2000), armed));
        Assert.Empty(trigger.Observe(At(600), armed));
        Assert.Single(trigger.Observe(At(100), armed));
        Assert.Empty(trigger.Observe(At(50), armed));
    }

    [Fact]
    public void The_first_reading_inside_only_sets_the_starting_state()
    {
        var trigger = new PlaceTrigger(); var armed = new[] { Armed(PlaceTransition.Arrive) };
        Assert.Empty(trigger.Observe(At(10), armed));
        Assert.Empty(trigger.Observe(At(20), armed));
    }

    [Fact]
    public void Leaving_fires_when_a_reading_moves_from_inside_to_outside()
    {
        var trigger = new PlaceTrigger(); var armed = new[] { Armed(PlaceTransition.Leave) };
        Assert.Empty(trigger.Observe(At(10), armed));
        Assert.Empty(trigger.Observe(At(260), armed)); // inside the band around the edge: no change yet
        Assert.Single(trigger.Observe(At(400), armed));
    }

    [Fact]
    public void A_drifting_reading_near_the_edge_does_not_fire_twice()
    {
        var trigger = new PlaceTrigger(); var armed = new[] { Armed(PlaceTransition.Arrive, repeats: true) };
        trigger.Observe(At(1000), armed);
        Assert.Single(trigger.Observe(At(240), armed));
        Assert.Empty(trigger.Observe(At(260), armed)); // in the band: stays inside
        Assert.Empty(trigger.Observe(At(245), armed));
    }

    [Fact]
    public void A_once_reminder_fires_once_and_an_every_visit_reminder_fires_each_time()
    {
        var once = new PlaceTrigger(); var every = new PlaceTrigger();
        var a = new[] { Armed(PlaceTransition.Arrive) }; var b = new[] { Armed(PlaceTransition.Arrive, repeats: true) };
        var onceCount = 0; var everyCount = 0;
        foreach (var d in new double[] { 1000, 50, 1000, 50, 1000, 50 }) { onceCount += once.Observe(At(d), a).Count; everyCount += every.Observe(At(d), b).Count; }
        Assert.Equal(1, onceCount);
        Assert.Equal(3, everyCount);
    }

    [Fact]
    public void The_fired_list_survives_a_restart()
    {
        var first = new PlaceTrigger(); var armed = new[] { Armed(PlaceTransition.Arrive) };
        first.Observe(At(1000), armed); first.Observe(At(10), armed);
        var second = new PlaceTrigger(first.Fired);
        second.Observe(At(1000), armed);
        Assert.Empty(second.Observe(At(10), armed));
    }

    [Fact]
    public void Vague_or_invalid_readings_are_ignored()
    {
        var trigger = new PlaceTrigger(); var armed = new[] { Armed(PlaceTransition.Arrive) };
        trigger.Observe(At(1000), armed);
        Assert.Empty(trigger.Observe(At(10, accuracy: 900), armed));
        Assert.Empty(trigger.Observe(new PlaceFix(double.NaN, 12, 10), armed));
        Assert.Empty(trigger.Observe(At(10, accuracy: -1), armed));
        Assert.Single(trigger.Observe(At(10), armed));
    }

    [Fact]
    public void A_reminder_that_stops_being_armed_forgets_its_state()
    {
        var trigger = new PlaceTrigger();
        var armed = new[] { Armed(PlaceTransition.Arrive, key: "a") };
        trigger.Observe(At(10), armed);
        trigger.Observe(At(1000), Array.Empty<ArmedPlace>());
        Assert.Empty(trigger.Observe(At(10), armed)); // starts again from nothing
    }

    [Fact]
    public void Two_reminders_on_one_place_fire_independently()
    {
        var trigger = new PlaceTrigger();
        var armed = new[] { Armed(PlaceTransition.Arrive, key: "a"), Armed(PlaceTransition.Leave, key: "b") };
        trigger.Observe(At(1000), armed);
        Assert.Equal(["a"], trigger.Observe(At(10), armed).Select(e => e.Reminder.Key));
        Assert.Equal(["b"], trigger.Observe(At(1000), armed).Select(e => e.Reminder.Key));
    }
}
