using Godot;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private Control petMenu = null!;
    private Control? supportReturn;

    private void BindSurfaces()
    {
        petMenu = monitor.GetNode<Control>("PetMenu");
        petMenu.VisibilityChanged += () =>
        {
            if (!petMenu.IsVisibleInTree()) return;
            if (Guiding) monitor.CloseMenu();
            else ShowSurface(petMenu);
        };
    }

    private Control? CurrentSurface => support.Visible ? support :
        body.Visible ? body : chatPanel.Visible ? chatPanel : null;

    internal bool PetSurfaceActive => Guiding || CurrentSurface != null;

    // Reuse the live controls so tabs, scroll positions and unsaved edits survive a visit to Help.
    private void ShowSurface(Control? next, bool enteringGuide = false)
    {
        if (Guiding) return;
        if (next != petMenu) monitor.CloseMenu();
        if (next != body) body.Hide();
        if (next != chatPanel) chatPanel.Hide();
        if (next != support && support.Visible)
        {
            if (enteringGuide) support.Hide();
            else CloseSupport(restore: false);
        }
        if (next == body)
        {
            key.Secret = true;
            RefreshBattleStatus();
            FitSettings();
            body.Show();
        }
        else if (next == chatPanel)
        {
            FitChat();
            chatPanel.Show();
            RevealChat();
            chatInput.GrabFocus();
        }
        else if (next == support) support.Show();
    }

    private void OpenSettingsSurface() => ShowSurface(body);

    internal bool HandleHelpKey(Key keyCode)
    {
        if (manual is { } reading)
        {
            if (keyCode is Key.Escape or Key.F8) reading.CloseManual();
            return keyCode is Key.Escape or Key.F8 or Key.F9 or Key.F10;
        }
        if (guide is { } current)
        {
            if (keyCode == Key.Escape) current.BackOrSkip();
            return keyCode is Key.Escape or Key.F8 or Key.F9 or Key.F10;
        }
        if (keyCode != Key.Escape) return false;
        if (support.Visible) CloseSupport();
        else if (petMenu.Visible) monitor.CloseMenu();
        else if (chatPanel.Visible) chatPanel.Hide();
        else if (body.Visible) body.Hide();
        else return false;
        return true;
    }
}
