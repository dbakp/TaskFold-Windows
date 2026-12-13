using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Data;

/// <summary>File ▸ Import from Todoist. Token, preview (counts and warnings), confirm, receipt. Runs through <see cref="TodoistImportFlow"/>.</summary>
public sealed class ImportView : UserControl
{
    readonly TodoistImportFlow _flow = new();
    readonly Func<TodoistImportFlow.Request, Task<JsonObject>> _call;
    readonly Action _imported;
    readonly string _workspace;
    readonly bool _signedIn;
    readonly TextBox _token = new() { PasswordChar = '•', PlaceholderText = "Todoist API token", MinWidth = 260 };
    readonly StackPanel _body = new() { Spacing = 10 };
    string? _local;

    public ImportView(Func<TodoistImportFlow.Request, Task<JsonObject>> call, string workspace, bool signedIn, Action imported)
    {
        _call = call; _workspace = workspace; _signedIn = signedIn; _imported = imported;
        _token.TextChanged += (_, _) =>
        {
            // Refresh moves the field out of and back into the page, which drops focus: put it back so typing a long token is not cut off.
            var focused = _token.IsKeyboardFocusWithin;
            _flow.UpdateToken(_token.Text ?? ""); _local = null; Refresh();
            if (focused) Avalonia.Threading.Dispatcher.UIThread.Post(() => { _token.Focus(); _token.CaretIndex = (_token.Text ?? "").Length; }, Avalonia.Threading.DispatcherPriority.Input);
        };
        Content = Ui.Page(_body);
        Refresh();
    }

    /// <summary>Preview screens only: shows a finished preview without calling the service.</summary>
    public void Prime(JsonObject previewRow)
    {
        _token.Text = "preview-token-0123456789";
        _flow.UpdateToken(_token.Text);
        var request = _flow.Begin(true, _workspace);
        _flow.Accept(previewRow, request, _workspace);
        Refresh();
    }

    async Task Run(bool previewOnly)
    {
        TodoistImportFlow.Request request;
        try { request = _flow.Begin(previewOnly, _workspace); }
        catch (FeatureFailure failure) { _local = failure.Message; Refresh(); return; }
        Refresh();
        try
        {
            var row = await _call(request);
            if (_flow.Accept(row, request, _workspace)) _imported();
        }
        catch (Exception error) { _flow.Fail(error, request, _workspace); }
        Refresh();
    }

    void Refresh()
    {
        (_token.Parent as Panel)?.Children.Remove(_token);
        _body.Children.Clear();
        _body.Children.Add(Ui.Text("Import from Todoist", "screenTitle"));
        _body.Children.Add(Ui.Note("Bring your projects, sections, labels, tasks, subtasks and comments over. Nothing changes in Todoist, and tasks you already imported are skipped."));

        if (!_signedIn)
        {
            _body.Children.Add(Ui.Card(Ui.Row("Sign in first", "The import runs on your Taskfold account, so it needs you to be signed in. Use Settings ▸ Account.")));
            return;
        }

        var preview = Ui.Action(_flow.Busy && _flow.Active?.PreviewOnly == true ? "Previewing…" : "Preview", () => _ = Run(true), "primary", _flow.CanPreview);
        _body.Children.Add(Ui.Card(
            Ui.Row("API token", "In Todoist: Settings, Integrations, Developer. Taskfold uses it for this import and does not keep it.", _token),
            Ui.Row("Check what will come over", "Nothing is imported until you confirm.", preview)));

        var failure = _local ?? _flow.Message;
        if (failure is not null)
        {
            var text = Ui.Text(failure, "note"); text.Res(TextBlock.ForegroundProperty, "Danger");
            _body.Children.Add(text);
        }

        if (_flow.Preview is { } p) _body.Children.Add(PreviewCard(p));
        if (_flow.Result is { } r) _body.Children.Add(Receipt(r));
    }

    static long Num(JsonNode? node) => long.TryParse(node?.ToJsonString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

    static string Plural(long n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    Control PreviewCard(JsonObject p)
    {
        var counts = p.Obj("counts") ?? new JsonObject();
        var rows = TodoistImportFlow.CountKeys.Select(k => Ui.CountRow(char.ToUpperInvariant(k[0]) + k[1..], Num(counts[k]).ToString())).Cast<Control?>().ToList();
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(Ui.Heading("What will be imported"));
        stack.Children.Add(Ui.Card(rows.ToArray()));
        var warnings = _flow.Warnings;
        if (warnings.Count > 0)
        {
            stack.Children.Add(Ui.Heading($"{Plural(warnings.Count, "thing")} to look at"));
            stack.Children.Add(Ui.Card(warnings.Take(12).Select(w => (Control?)Ui.Row(w)).ToArray()));
            if (warnings.Count > 12) stack.Children.Add(Ui.Note($"and {warnings.Count - 12} more."));
        }
        if (!_flow.HeadingImportAvailable) stack.Children.Add(Ui.Note("This import contains headings, which this version of Taskfold can’t bring over yet. Nothing was changed."));
        var go = Ui.Action(_flow.Busy ? "Importing… this can take a few minutes" : "Import", () => _ = Run(false), "primary", _flow.CanImport);
        go.HorizontalAlignment = HorizontalAlignment.Right;
        stack.Children.Add(go);
        return stack;
    }

    static Control Receipt(JsonObject r)
    {
        var rows = TodoistImportFlow.ResultKeys.Where(k => Num(r[k]) > 0)
            .Select(k => (Control?)Ui.CountRow(TodoistImportFlow.ResultTitle(k), Num(r[k]).ToString())).ToList();
        if (rows.Count == 0) rows.Add(Ui.Row("Nothing new to import", "Everything in this Todoist account is already here."));
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(Ui.Heading("Import finished"));
        stack.Children.Add(Ui.Card(rows.ToArray()));
        stack.Children.Add(Ui.Note("Your tasks appear after the next sync, which has started."));
        return stack;
    }
}
