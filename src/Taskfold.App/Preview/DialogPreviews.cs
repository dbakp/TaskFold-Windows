using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Taskfold.App.Views;

namespace Taskfold.App.Preview;

/// <summary>Preview screens for the shared dialog anatomy and the first-run surfaces (auth states, loading failures, onboarding).</summary>
public static class DialogPreviews
{
    static Window Auth(Action<AuthView> state, double width = 1100, double height = 700)
    {
        var view = new AuthView();
        state(view);
        return new Window { Width = width, Height = height, Content = view };
    }

    static Window Loading(Action<LoadingView> state)
    {
        var view = new LoadingView();
        state(view);
        return new Window { Width = 1100, Height = 700, Content = view };
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("loading-error", () => Loading(v => v.Fail("Couldn't reach your account", "Taskfold couldn't sign you in. Your tasks on this PC are safe.", () => { }, () => { })));
        yield return ("loading-offline", () => Loading(v => v.Fail("You're offline", "Check your internet connection. You can keep working and Taskfold will sync when you're back.", () => { }, () => { })));
        yield return ("loading-slow", () => Loading(v => v.Text = "Still opening your tasks…"));
        yield return ("auth-error", () => Auth(v => v.Preview("signin", "That email and password don't match. Check them and try again.")));
        yield return ("auth-busy", () => Auth(v => v.Preview("signin", busy: true)));
        yield return ("auth-signup", () => Auth(v => v.Preview("signup")));
        yield return ("auth-confirm", () => Auth(v => v.Preview("confirm")));
        yield return ("auth-narrow", () => Auth(v => v.Preview("signin"), 420, 640));
    }
}
