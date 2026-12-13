using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.DialogParts;
using Taskfold.App.Views.Onboarding;
using Taskfold.App.Views.Organize;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The shared dialog frame, shortcut uniqueness, and the first-run surfaces (auth, welcome, quick add).</summary>
internal static class DialogSelfTests
{
    public static void Run()
    {
        Group("dialogs", Chords);
        Group("dialogs", Frame);
        Group("dialogs", Auth);
        Group("dialogs", Welcome);
        Group("dialogs", QuickAddChips);
    }

    /// <summary>No two commands may share a gesture; Print keeps Ctrl+P and Plan into the ring has its own chord.</summary>
    static void Chords()
    {
        Filled();
        var seen = Shell.Commands.Where(c => c.Gesture is not null).GroupBy(c => c.Gesture!.ToString()).Where(g => g.Count() > 1).ToList();
        foreach (var g in seen) Check(false, $"shortcut {g.Key} is registered by {string.Join(", ", g.Select(c => c.Id))}");
        Check(seen.Count == 0, "no two registered commands share a shortcut");
        foreach (var (id, keys) in new[] { ("task.new", "Ctrl+N"), ("app.search", "Ctrl+F"), ("app.palette", "Ctrl+K"), ("app.settings", "Ctrl+OemComma"), ("help.help", "F1"), ("edit.undo", "Ctrl+Z") })
            Check(Shell.Commands.Find(c => c.Id == id)?.Gesture?.ToString() == keys, id + " keeps the Windows shortcut " + keys);
        Check(Shell.Commands.Find(c => c.Id == "file.print")?.Gesture?.ToString() == "Ctrl+P", "Print or export keeps Ctrl+P");
        Check(Shell.Commands.Find(c => c.Id == "plan.ring")?.Gesture?.ToString() == "Ctrl+Shift+P", "Plan into the ring uses Ctrl+Shift+P");
    }

    static void Frame()
    {
        Filled();
        var view = new ConfirmDialog("Delete “Home”?", "Its tasks will move to the Inbox.", "Delete project", true, true);
        var dialog = Shell.CreateDialog(view, "Delete", 440, 480);
        dialog.Show(); Pump(6);
        Check(dialog.SizeToContent == SizeToContent.Height && dialog.Bounds.Height < 300, "a framed dialog sizes to its content, not its cap: " + dialog.Bounds.Height);
        Check(HasText(dialog, "Delete “Home”?") && HasText(dialog, "You can undo this with Ctrl+Z."), "the title and the undo note show");
        var cancel = ButtonNamed(dialog, "Cancel");
        var delete = ButtonNamed(dialog, "Delete project");
        Check(cancel is { IsDefault: true, IsCancel: true } && delete is { IsDefault: false }, "Cancel takes Enter and Escape; the destructive button never takes Enter");
        var buttons = cancel?.Parent as Panel;
        Check(buttons?.Children.Last() == delete, "the primary action is right-most");
        Press(dialog, Key.Escape);
        Check(Until(() => !dialog.IsVisible), "Escape closes the dialog");

        var filter = Shell.CreateDialog(new ConfirmDialog("Delete the filter?", "Your tasks stay in place.", "Delete filter", true, false), "Delete", 440, 480);
        filter.Show(); Pump(4);
        Check(HasText(filter, "This can't be undone."), "a delete that cannot be undone says so");
        Close(filter);

        var tall = new DialogFrame { Title = "Tall", Content = new Border { Height = 2000 }, Footer = DialogFrame.Buttons(DialogFrame.Primary("Done", () => { })) };
        var window = Shell.CreateDialog(tall, "Tall", 480, 500);
        window.Show(); Pump(6);
        Check(window.Bounds.Height <= 500 && All<ScrollViewer>(window).Any() && ButtonNamed(window, "Done") is { } done && done.Bounds.Bottom <= window.Bounds.Height, "a tall body scrolls and the footer stays in view");
        Close(window);
    }

    static void Auth()
    {
        Filled();
        var view = new AuthView();
        var window = Show(view, 700, 700);
        var password = view.FindControl<TextBox>("PasswordBox")!;
        var reveal = view.FindControl<ToggleButton>("RevealPassword")!;
        Check(!password.RevealPassword && reveal.IsVisible, "the password is hidden at first, with an eye button");
        reveal.IsChecked = true; Pump();
        Check(password.RevealPassword, "the eye button shows the password");
        reveal.IsChecked = false; Pump();
        Check(!password.RevealPassword, "and hides it again");
        Click(view.FindControl<Button>("Primary")!); Pump(6);
        Check(view.FindControl<Border>("ErrorBar")!.IsVisible && HasText(view, "Enter your email and password."), "an empty sign-in shows an inline error");
        view.Preview("signin", busy: true); Pump();
        Check(view.FindControl<ProgressBar>("Busy")!.IsVisible && !view.FindControl<Button>("Primary")!.IsEnabled, "busy shows progress and disables the button");
        Close(window);
    }

    static void Welcome()
    {
        Filled();
        var skipped = false; var shown = false;
        var view = new WelcomeView(true, () => shown = true, () => skipped = true);
        var window = Show(view, 480, 560);
        var start = ButtonNamed(view, "Get started");
        var skip = ButtonNamed(view, "Skip");
        Check(start is { IsDefault: true } && skip is { IsCancel: true }, "Get started is the default, Skip takes Escape");
        Check((start?.Parent as Panel)?.Children.Last() == start, "Get started sits right-most");
        Click(start!); Check(shown, "Get started continues");
        Click(skip!); Check(skipped, "Skip dismisses");
        Close(window);
    }

    static void QuickAddChips()
    {
        var host = Filled();
        var window = new QuickAddWindow();
        window.Show(); Pump(4);
        var box = window.FindControl<TextBox>("Box")!;
        Type(box, "Call Sam tomorrow #Home");
        var chips = window.FindControl<ItemsControl>("Chips")!.ItemsSource?.Cast<string>().ToList() ?? [];
        Check(!chips.Contains("Home") && window.FindControl<TextBlock>("Destination")!.Text == "Home", "the project shows once (on the picker), not again as a chip: " + string.Join(", ", chips));
        Check(window.FindControl<Button>("ProjectButton") is not null, "the destination is a project picker");
        window.Close(); Pump();
    }
}
