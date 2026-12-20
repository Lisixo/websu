using System.Reflection;
using System.Runtime.CompilerServices;
using osu.Framework.Allocation;
using osu.Framework.Platform;
using osu.Framework.Threading;
using osu.Game.Overlays;
using osu.Game.Screens.Menu;

namespace OsuWasm.Core.Screens;

/// <summary>
/// IL-patched shim that displays <see cref="ProjectDisclaimerDialog"/> after
/// <c>MobileDisclaimerDialog</c> (or directly on logo click if already dismissed)
/// before proceeding to <c>MainMenu.displayLoginIfApplicable</c>.
/// </summary>
public static class MainMenuDisclaimerShim
{
    private const string acknowledged_marker_file = "project_disclaimer_acknowledged";
    private const double dialog_delay_ms = 500;

    private static readonly MethodInfo? displayLoginIfApplicableMethod =
        typeof(MainMenu).GetMethod("displayLoginIfApplicable", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly ConditionalWeakTable<MainMenu, ScheduleSlot> pendingSchedules = new();
    private static bool acknowledgedInSession;

    private sealed class ScheduleSlot
    {
        public ScheduledDelegate? Delegate;
    }

    public static void DisplayProjectDisclaimerThenLogin(object instance)
    {
        if (instance is not MainMenu menu)
            return;

        Storage? storage = menu.Dependencies?.Get<Storage>();
        if (isAcknowledged(storage))
        {
            invokeDisplayLoginIfApplicable(menu);
            return;
        }

        IDialogOverlay? dialogOverlay = menu.Dependencies?.Get<IDialogOverlay>();
        if (dialogOverlay == null)
        {
            invokeDisplayLoginIfApplicable(menu);
            return;
        }

        if (dialogOverlay.CurrentDialog is ProjectDisclaimerDialog)
            return;

        var slot = pendingSchedules.GetOrCreateValue(menu);
        slot.Delegate?.Cancel();
        slot.Delegate = menu.Scheduler.AddDelayed(() =>
        {
            slot.Delegate = null;

            if (isAcknowledged(storage))
            {
                invokeDisplayLoginIfApplicable(menu);
                return;
            }

            if (dialogOverlay.CurrentDialog is ProjectDisclaimerDialog)
                return;

            dialogOverlay.Push(new ProjectDisclaimerDialog(() =>
            {
                markAcknowledged(storage);
                invokeDisplayLoginIfApplicable(menu);
            }));
        }, dialog_delay_ms);
    }

    private static bool isAcknowledged(Storage? storage)
    {
        if (acknowledgedInSession)
            return true;

        if (storage == null)
            return false;

        try
        {
            if (storage.Exists(acknowledged_marker_file))
            {
                acknowledgedInSession = true;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static void markAcknowledged(Storage? storage)
    {
        acknowledgedInSession = true;

        if (storage == null)
            return;

        try
        {
            using var stream = storage.GetStream(acknowledged_marker_file, FileAccess.Write, FileMode.Create);
            stream.WriteByte((byte)'1');
        }
        catch
        {
        }
    }

    private static void invokeDisplayLoginIfApplicable(MainMenu menu)
    {
        displayLoginIfApplicableMethod?.Invoke(menu, null);
    }
}
