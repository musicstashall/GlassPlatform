using GlassSettings.Controls;

namespace GlassSettings.Services;

internal sealed class TopNoticeMirrorStripSpec
{
    public TopNoticeMirrorStripSpec(
        SettingsNoticeSeverity severity,
        string message,
        bool showSave,
        bool saveEnabled,
        SettingsUnsavedNoticeStrip? sourceStrip = null,
        bool showAction = false,
        string? actionText = null,
        bool actionEnabled = true,
        bool allowDismiss = true)
    {
        Severity = severity;
        Message = message;
        ShowSave = showSave;
        SaveEnabled = saveEnabled;
        SourceStrip = sourceStrip;
        ShowAction = showAction;
        ActionText = actionText ?? string.Empty;
        ActionEnabled = actionEnabled;
        AllowDismiss = allowDismiss;
    }

    public SettingsNoticeSeverity Severity { get; }

    public string Message { get; }

    public bool ShowSave { get; }

    public bool SaveEnabled { get; }

    public bool ShowAction { get; }

    public string ActionText { get; }

    public bool ActionEnabled { get; }

    public bool AllowDismiss { get; }

    public SettingsUnsavedNoticeStrip? SourceStrip { get; }
}
