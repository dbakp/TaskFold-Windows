using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Interactivity;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>Sign in, create account, email-code confirmation and password reset, as on the Mac.</summary>
public partial class AuthView : UserControl
{
    enum Step { SignIn, SignUp, ConfirmSignUp, ResetRequest, ResetCode }

    Step _step = Step.SignIn;
    bool _busy;
    string? _googleVerifier;

    /// <summary>Hides the local-workspace option (used when the view is shown as a sheet in local mode).</summary>
    public bool AllowLocal { get; set; } = true;

    public AuthView()
    {
        InitializeComponent();
        Render();
        RevealPassword.IsCheckedChanged += (_, _) => Reveal(PasswordBox, RevealPassword, RevealIcon);
        RevealNewPassword.IsCheckedChanged += (_, _) => Reveal(NewPasswordBox, RevealNewPassword, RevealNewIcon);
        AttachedToVisualTree += (_, _) => FocusFirst();
    }

    /// <summary>The eye button: shows the typed characters while it is on, and says so to screen readers.</summary>
    static void Reveal(TextBox box, ToggleButton toggle, FluentIcons.Avalonia.SymbolIcon icon)
    {
        var on = toggle.IsChecked == true;
        box.RevealPassword = on;
        icon.Symbol = on ? FluentIcons.Common.Symbol.EyeOff : FluentIcons.Common.Symbol.Eye;
        var name = on ? "Hide password" : "Show password";
        Avalonia.Automation.AutomationProperties.SetName(toggle, name);
        ToolTip.SetTip(toggle, name);
    }

    /// <summary>Puts the keyboard in the first field the current step asks for.</summary>
    void FocusFirst()
    {
        TextBox first = _step switch
        {
            Step.ConfirmSignUp => CodeBox,
            Step.ResetCode => CodeBox,
            Step.SignUp when string.IsNullOrEmpty(NameBox.Text) => NameBox,
            _ => string.IsNullOrEmpty(EmailBox.Text) ? EmailBox : PasswordBox.IsVisible ? PasswordBox : EmailBox,
        };
        Dispatcher.UIThread.Post(() => first.Focus(), DispatcherPriority.Input);
    }

    void OnFieldKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !Primary.IsEnabled) return;
        e.Handled = true;
        OnPrimary(sender, e);
    }

    AppHost Host => AppHost.Current;

    void Render()
    {
        Heading.Text = _step switch
        {
            Step.SignIn => "Sign in", Step.SignUp => "Create account", Step.ConfirmSignUp => "Check your email",
            Step.ResetRequest => "Reset password", _ => "Choose a new password",
        };
        Explain.Text = _step switch
        {
            Step.ConfirmSignUp => "We sent a 6-digit code to " + EmailBox.Text + ". Enter it to finish creating your account.",
            Step.ResetRequest => "Enter your email and we'll send you a 6-digit code to reset your password.",
            Step.ResetCode => "Enter the 6-digit code we emailed you, then choose a new password.",
            _ => "",
        };
        Explain.IsVisible = Explain.Text.Length > 0;
        var entry = _step is Step.SignIn or Step.SignUp;
        GoogleButton.IsVisible = OrRow.IsVisible = entry;
        NameBox.IsVisible = _step == Step.SignUp;
        EmailBox.IsVisible = _step is Step.SignIn or Step.SignUp or Step.ResetRequest;
        PasswordBox.IsVisible = entry;
        CodeBox.IsVisible = _step is Step.ConfirmSignUp or Step.ResetCode;
        NewPasswordBox.IsVisible = _step == Step.ResetCode;
        Rules.IsVisible = _step is Step.SignUp or Step.ResetCode;
        Forgot.IsVisible = _step == Step.SignIn;
        Resend.IsVisible = _step == Step.ConfirmSignUp;
        Primary.Content = _step switch
        {
            Step.SignIn => "Sign in", Step.SignUp => "Create account", Step.ConfirmSignUp => "Confirm",
            Step.ResetRequest => "Send code", _ => "Save password",
        };
        SwitchPrompt.Text = _step == Step.SignIn ? "New to Taskfold?" : "Already have an account?";
        SwitchText.Text = _step == Step.SignIn ? "Create account" : "Sign in";
        LocalButton.IsVisible = LocalNote.IsVisible = LocalRule.IsVisible = AllowLocal && entry;
        Primary.IsEnabled = !_busy;
        Busy.IsVisible = _busy;
        if (_busy) Primary.Content = _step switch { Step.SignIn => "Signing in…", Step.SignUp => "Creating account…", Step.ConfirmSignUp => "Confirming…", Step.ResetRequest => "Sending…", _ => "Saving…" };
    }

    /// <summary>Puts the view in a given state for the preview captures and self tests: a step name, an optional error and busy flag.</summary>
    internal void Preview(string step, string? error = null, bool busy = false)
    {
        _step = step switch { "signup" => Step.SignUp, "confirm" => Step.ConfirmSignUp, "reset" => Step.ResetRequest, "resetcode" => Step.ResetCode, _ => Step.SignIn };
        _busy = busy; Render(); Fail(error);
    }

    void Fail(string? message, Control? field = null)
    {
        Error.Text = message ?? "";
        ErrorBar.IsVisible = !string.IsNullOrEmpty(message);
        field?.Focus();
    }

    static string Describe(Exception e) => e is BackendException b
        ? AuthFeedback.Text(b) ?? b.Message
        : "Something went wrong. Check your connection and try again.";

    async Task Run(Func<Task> work)
    {
        if (_busy) return;
        var before = _step;
        _busy = true; Fail(null); Render();
        try { await work(); }
        catch (Exception e) { Fail(Describe(e)); }
        finally { _busy = false; Render(); if (_step != before) FocusFirst(); }
    }

    string EmailText => (EmailBox.Text ?? "").Trim().ToLowerInvariant();

    async void OnPrimary(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        switch (_step)
        {
            case Step.SignIn:
                if (EmailText.Length == 0 || string.IsNullOrEmpty(PasswordBox.Text)) { Fail("Enter your email and password.", EmailText.Length == 0 ? EmailBox : PasswordBox); return; }
                await Host.Backend.SignInAsync(EmailText, PasswordBox.Text!);
                await Host.OpenCloudAsync();
                break;
            case Step.SignUp:
                if (EmailText.Length == 0) { Fail("Enter your email address.", EmailBox); return; }
                if (!PasswordRules.IsAcceptable(PasswordBox.Text ?? "")) { Fail("Use at least 10 characters for your password.", PasswordBox); return; }
                var outcome = await Host.Backend.SignUpAsync(EmailText, PasswordBox.Text!, string.IsNullOrWhiteSpace(NameBox.Text) ? null : NameBox.Text!.Trim());
                if (outcome == SignUpOutcome.SignedIn) await Host.OpenCloudAsync();
                else { _step = Step.ConfirmSignUp; CodeBox.Text = ""; }
                break;
            case Step.ConfirmSignUp:
                if (Backend.NormalizeCode(CodeBox.Text ?? "").Length != 6) { Fail("Enter the 6-digit code from your email.", CodeBox); return; }
                await Host.Backend.VerifySignupAsync(EmailText, Backend.NormalizeCode(CodeBox.Text ?? ""));
                await Host.OpenCloudAsync();
                break;
            case Step.ResetRequest:
                if (EmailText.Length == 0) { Fail("Enter your email address.", EmailBox); return; }
                await Host.Backend.SendPasswordResetAsync(EmailText);
                _step = Step.ResetCode; CodeBox.Text = "";
                break;
            case Step.ResetCode:
                if (!PasswordRules.IsAcceptable(NewPasswordBox.Text ?? "")) { Fail("Use at least 10 characters for your password.", NewPasswordBox); return; }
                if (Backend.NormalizeCode(CodeBox.Text ?? "").Length != 6) { Fail("Enter the 6-digit code from your email.", CodeBox); return; }
                await Host.Backend.VerifyRecoveryAsync(EmailText, Backend.NormalizeCode(CodeBox.Text ?? ""));
                await Host.Backend.UpdateUserAsync(password: NewPasswordBox.Text);
                await Host.OpenCloudAsync();
                break;
        }
    });

    void OnSwitch(object? sender, RoutedEventArgs e)
    {
        _step = _step == Step.SignIn ? Step.SignUp : Step.SignIn;
        Fail(null); Render(); FocusFirst();
    }

    void OnForgot(object? sender, RoutedEventArgs e) { _step = Step.ResetRequest; Fail(null); Render(); FocusFirst(); }

    async void OnResend(object? sender, RoutedEventArgs e) => await Run(async () =>
    {
        await Host.Backend.ResendConfirmationAsync(EmailText);
        Explain.Text = "We sent a new code to " + EmailBox.Text + ".";
    });

    void OnLocal(object? sender, RoutedEventArgs e) => Host.OpenLocal();

    void OnGoogle(object? sender, RoutedEventArgs e)
    {
        Fail(null);
        _googleVerifier = GooglePkce.CreateVerifier();
        PendingGoogle = this;
        var url = Host.Backend.BuildGoogleAuthorizeUrl(GooglePkce.Challenge(_googleVerifier));
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { Fail("Could not open your browser."); return; }
        Explain.Text = "Finish signing in with Google in your browser. Taskfold will continue here.";
        Explain.IsVisible = true;
    }

    /// <summary>The view waiting for a <c>taskfold://auth/callback</c> link, if any.</summary>
    public static AuthView? PendingGoogle { get; private set; }

    /// <summary>Called by the app when the browser hands the OAuth callback back to Taskfold.</summary>
    public async Task CompleteGoogleAsync(string callbackUrl)
    {
        var verifier = _googleVerifier;
        if (verifier is null) return;
        _googleVerifier = null; PendingGoogle = null;
        await Run(async () =>
        {
            await Host.Backend.CompleteGoogleSignInAsync(callbackUrl, verifier);
            await Host.OpenCloudAsync();
        });
    }
}
