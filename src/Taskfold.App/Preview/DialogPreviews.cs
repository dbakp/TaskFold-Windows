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

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("auth-error", () => Auth(v => v.Preview("signin", "That email and password don't match. Check them and try again.")));
        yield return ("auth-busy", () => Auth(v => v.Preview("signin", busy: true)));
        yield return ("auth-signup", () => Auth(v => v.Preview("signup")));
        yield return ("auth-confirm", () => Auth(v => v.Preview("confirm")));
        yield return ("auth-narrow", () => Auth(v => v.Preview("signin"), 420, 640));
    }
}
