namespace Goatify.Views.Widgets;

/// <summary>Common surface implemented by each widget view so the host can update options.</summary>
internal interface IWidgetView
{
    event EventHandler? LockToggleRequested;
    event EventHandler? HideRequested;

    void SetOptions(bool locked, bool showProgress, bool reduceEffects);
}
