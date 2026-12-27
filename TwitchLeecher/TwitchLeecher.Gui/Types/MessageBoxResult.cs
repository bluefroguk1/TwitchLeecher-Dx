namespace TwitchLeecher.Gui.Types;

public enum MessageBoxResult
{
    // first, so it is the default: a question closed without an answer (Alt+F4) must not count as Yes
    No,
    Yes,
    Ok,
    Cancel
}