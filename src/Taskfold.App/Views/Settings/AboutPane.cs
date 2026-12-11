using Avalonia.Controls;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings > About: the same content as Help > About Taskfold, without the dialog margin.</summary>
public static class AboutPane { public static Control Build() => Ui.TitledPage("About", new AboutView(embedded: true)); }
