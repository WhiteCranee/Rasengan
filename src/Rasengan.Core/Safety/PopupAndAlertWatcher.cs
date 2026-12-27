using System.Text.RegularExpressions;
using Rasengan.Core.Models;

namespace Rasengan.Core.Safety;

/// <summary>
/// Zero-model local watcher that inspects UIA snapshots between batched actions to catch
/// unexpected modal dialogs, focus steals, and newly appearing error/warning messages
/// before subsequent clicks or keystrokes land in the wrong place.
/// </summary>
public sealed partial class PopupAndAlertWatcher
{
    public const int MaxAlertsPerTurn = 3;

    [GeneratedRegex(
        @"(?i)\b(?:errors?|failed|failure|warning|could(?:n'?t| not)|can(?:'?t|not)|unable to|not responding|stopped working|invalid|incorrect|expired|denied|not found|no internet|offline|disconnected|are you sure|try again|went wrong|is required|not enough|already exists)\b",
        RegexOptions.Compiled)]
    private static partial Regex AlertRegex();

    [GeneratedRegex(
        @"(?i)\b(?:no|0|zero|without(?: any)?)\s+(?:errors?|warnings?|failures?)\b|\b(?:errors?|warnings?|failures?|failed)\s*:?\s*0\b",
        RegexOptions.Compiled)]
    private static partial Regex FineNegationRegex();

    [GeneratedRegex(
        @"(?i)^(?:ok|okay|yes|no|yes to all|no to all|retry|try again|abort|ignore|don.?t save|allow|deny|block|replace|got it|not now|no,? thanks|close the program|end now)$",
        RegexOptions.Compiled)]
    private static partial Regex DialogAnswerButtonRegex();

    [GeneratedRegex(
        @"(?i)^(?:minimi[sz]e|maximi[sz]e|restore|close|close window|help|context help|system)$",
        RegexOptions.Compiled)]
    private static partial Regex FrameButtonRegex();

    private static readonly HashSet<string> FieldControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Edit", "Document", "ComboBox", "Spinner"
    };

    public static bool IsAlarmingText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string normalized = text.Replace('\u2019', '\'');
        string stripped = FineNegationRegex().Replace(normalized, " ");
        return AlertRegex().IsMatch(stripped);
    }

    public static bool IsModalDialog(UiSnapshot snapshot)
    {
        if (!snapshot.IsReadable)
        {
            return false;
        }

        bool hasField = false;
        var buttons = new List<string>();
        for (int i = 0; i < snapshot.Elements.Count; i++)
        {
            UiElementNode el = snapshot.Elements[i];
            if (FieldControlTypes.Contains(el.ControlType))
            {
                hasField = true;
                break;
            }

            if (el.ControlType.Equals("Button", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(el.Name) &&
                !FrameButtonRegex().IsMatch(el.Name.Trim()))
            {
                buttons.Add(el.Name.Replace("&", string.Empty, StringComparison.Ordinal).Trim());
            }
        }

        if (hasField || buttons.Count == 0 || buttons.Count > 5)
        {
            return false;
        }

        if (buttons.Any(static b => DialogAnswerButtonRegex().IsMatch(b)))
        {
            return true;
        }

        if (IsAlarmingText(snapshot.ActiveWindowTitle))
        {
            return true;
        }

        return snapshot.VisibleAlerts is { Count: > 0 } &&
               snapshot.VisibleAlerts.Any(IsAlarmingText);
    }

    public static string? CheckUnexpectedEvent(
        UiSnapshot baseline,
        UiSnapshot current,
        AgentAction? nextPlannedAction,
        ActionKind previousActionKind,
        ref int alertInterruptCount)
    {
        if (!current.IsReadable)
        {
            return null;
        }

        bool windowChanged =
            (baseline.WindowHandle != nint.Zero && current.WindowHandle != nint.Zero && baseline.WindowHandle != current.WindowHandle) ||
            (!string.IsNullOrWhiteSpace(baseline.ActiveWindowTitle) &&
             !string.IsNullOrWhiteSpace(current.ActiveWindowTitle) &&
             !string.Equals(baseline.ActiveWindowTitle, current.ActiveWindowTitle, StringComparison.Ordinal));

        if (windowChanged)
        {
            // 1. Surprise modal popup dialog that next action does not expect
            if (IsModalDialog(current) && !IsForeseenByAction(nextPlannedAction, current))
            {
                string buttons = string.Join(", ",
                    current.Elements
                        .Where(static e => e.ControlType.Equals("Button", StringComparison.OrdinalIgnoreCase) &&
                                           !string.IsNullOrWhiteSpace(e.Name) &&
                                           !FrameButtonRegex().IsMatch(e.Name.Trim()))
                        .Take(5)
                        .Select(static e => $"\"{e.Name}\""));

                string alertSummary = current.VisibleAlerts is { Count: > 0 }
                    ? $" saying \"{string.Join(" | ", current.VisibleAlerts.Take(2))}\""
                    : string.Empty;

                string btnSummary = string.IsNullOrWhiteSpace(buttons) ? string.Empty : $" (buttons: {buttons})";
                return $"Unexpected dialog appeared: \"{current.ActiveWindowTitle}\"{alertSummary}{btnSummary}. Remaining batched actions were held back so you can handle it.";
            }

            // 2. Surprise focus steal during typing/scrolling (not expected to change windows!)
            if (previousActionKind is ActionKind.TypeText or ActionKind.Scroll &&
                !IsForeseenByAction(nextPlannedAction, current))
            {
                return $"Unexpected window stole focus: \"{current.ActiveWindowTitle}\" ({current.ActiveProcessName}). Remaining batched actions were held back.";
            }

            return null;
        }

        // 3. Newly appeared in-window error/warning banner
        if (alertInterruptCount >= MaxAlertsPerTurn || current.VisibleAlerts is not { Count: > 0 })
        {
            return null;
        }

        var baselineAlerts = new HashSet<string>(
            baseline.VisibleAlerts ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        foreach (string alert in current.VisibleAlerts)
        {
            if (string.IsNullOrWhiteSpace(alert) || alert.Length > 260)
            {
                continue;
            }

            if (baselineAlerts.Contains(alert) || !IsAlarmingText(alert))
            {
                continue;
            }

            if (IsForeseenByText(nextPlannedAction, alert))
            {
                continue;
            }

            alertInterruptCount++;
            return $"An alert message appeared in \"{current.ActiveWindowTitle}\": \"{alert}\". Remaining batched actions were held back.";
        }

        return null;
    }

    private static bool IsForeseenByAction(AgentAction? action, UiSnapshot current)
    {
        if (action is null)
        {
            return false;
        }

        string want = (action.TargetText ?? action.WindowQuery ?? action.Reason ?? string.Empty).Trim().ToLowerInvariant();
        if (want.Length < 2)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(current.ActiveWindowTitle) &&
            current.ActiveWindowTitle.Contains(want, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (UiElementNode el in current.Elements)
        {
            if (!string.IsNullOrWhiteSpace(el.Name) &&
                (el.Name.Equals(want, StringComparison.OrdinalIgnoreCase) ||
                 (action.TargetText is not null && el.Name.Contains(action.TargetText, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsForeseenByText(AgentAction? action, string alertText)
    {
        if (action is null || string.IsNullOrWhiteSpace(action.TargetText))
        {
            return false;
        }

        return alertText.Contains(action.TargetText.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
