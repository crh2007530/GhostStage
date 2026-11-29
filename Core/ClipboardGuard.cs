namespace GhostStage.Core;

/// <summary>
/// Saves and restores the user's text clipboard so background automation actions
/// never clobber what the user copied on the main desktop.
/// </summary>
internal static class ClipboardGuard
{
    public static (bool ok, string? previousText) RunProtectedTextAction(Action action)
    {
        string? backup = null;
        bool hadText = false;

        RunOnSta(() =>
        {
            if (Clipboard.ContainsText())
            {
                backup = Clipboard.GetText();
                hadText = true;
            }
        });

        try
        {
            action();
            return (true, backup);
        }
        finally
        {
            if (hadText && backup is not null)
            {
                RunOnSta(() =>
                {
                    try { Clipboard.SetText(backup); } catch { /* ignore transient clipboard lock */ }
                });
            }
        }
    }

    private static void RunOnSta(Action work)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            work();
            return;
        }

        Exception? captured = null;
        var t = new Thread(() =>
        {
            try { work(); }
            catch (Exception ex) { captured = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(2000);
        if (captured is not null) throw captured;
    }
}
