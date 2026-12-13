using System;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Taskfold.App.Views;

/// <summary>A calm placeholder shown until the account has been restored, with a failure state (a reason, Try again, Work offline).</summary>
public partial class LoadingView : UserControl
{
    Action? _retry, _offline;

    public LoadingView() => InitializeComponent();

    /// <summary>Replaces the line under the title (for example after a slow start).</summary>
    public string Text { get => Message.Text ?? ""; set => Message.Text = value; }

    /// <summary>
    /// Swaps the spinner for what went wrong and what can be done: <paramref name="reason"/> says why in one sentence,
    /// <paramref name="retry"/> tries again and <paramref name="workOffline"/> (when there is a local copy to open) carries on without the account.
    /// </summary>
    public void Fail(string title, string reason, Action retry, Action? workOffline = null)
    {
        _retry = retry; _offline = workOffline;
        Progress.IsVisible = false;
        Message.Text = reason;
        FailureTitle.Text = title;
        OfflineButton.IsVisible = workOffline is not null;
        Failure.IsVisible = FailureHead.IsVisible = true;
    }

    /// <summary>Back to the working state after "Try again".</summary>
    public void Retrying()
    {
        Failure.IsVisible = FailureHead.IsVisible = false;
        Progress.IsVisible = true;
        Message.Text = "Opening your tasks…";
    }

    void OnRetry(object? sender, RoutedEventArgs e) { Retrying(); _retry?.Invoke(); }
    void OnOffline(object? sender, RoutedEventArgs e) => _offline?.Invoke();
}
