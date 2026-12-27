using System.Text.RegularExpressions;
using Rasengan.Core.Models;

namespace Rasengan.Core.Safety;

public sealed partial class ActionRiskClassifier
{
    private static readonly string[] HighRiskUiKeywords =
    [
        "delete", "erase", "format", "uninstall", "empty trash", "empty recycle",
        "remove account", "remove user", "remove file", "remove permanently",
        "send", "publish", "confirm order", "place order", "checkout",
        "pay", "purchase", "buy now", "transfer", "wire", "authorize", "grant access",
        "factory reset", "reset settings", "reset pc", "reset password",
        "sign out", "deactivate", "close account",
        "post reply", "publish post", "create post", "submit post",
        "supprimer", "effacer", "envoyer", "publier", "payer", "acheter", "commander", "valider le paiement"
    ];

    [GeneratedRegex(@"(?i)\b(show|view|load|see|read|open|more|new|\d+)\s+posts?\b", RegexOptions.Compiled)]
    private static partial Regex BenignPostsNavigationRegex();

    private static readonly string[] TerminalProcessHints =
    [
        "powershell", "pwsh", "cmd", "windowsterminal", "wt", "bash", "wsl", "conhost", "git-bash"
    ];

    [GeneratedRegex(
        @"(?i)(\brm\s+-[rf]{1,2}\b|\bdel\s+/[fsq]|\bremove-item\b|\bformat-volume\b|\bformat\s+[a-z]:|\breg\s+delete\b|\bshutdown\b|\bstop-computer\b|\brestart-computer\b|\bdrop\s+(table|database)\b|\btruncate\s+table\b|\bgit\s+push\s+.*--force|\bcurl\b.*\|\s*(bash|sh|iex)|\birm\b.*\|\s*iex|\bnet\s+user\b|\btakeown\b|\bicacls\b)",
        RegexOptions.Compiled)]
    private static partial Regex DestructiveCommandRegex();

    [GeneratedRegex(@"(?i)\b(close|exit|quit|shut\s*down|kill|dismiss|bye|alt\s*\+?\s*f4)\b", RegexOptions.Compiled)]
    private static partial Regex UserRequestedCloseRegex();

    private static readonly HashSet<string> WindowCloseControlNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "close", "close window", "close application", "close button", "close app"
    };

    public RiskAssessment Assess(
        AgentAction action,
        AgentMode mode,
        UiSnapshot snapshot,
        UiElementNode? resolvedElement,
        bool requireApprovalForRiskyActions,
        string? userPrompt = null)
    {
        if (IsReadOnlyOrVisualAction(action.Kind))
        {
            return new RiskAssessment(RiskLevel.Safe, "Visual", "Read-only or visual overlay action.");
        }

        if (mode == AgentMode.Guide)
        {
            return new RiskAssessment(
                RiskLevel.Blocked,
                "GuideMode",
                "Mouse and keyboard input is disabled in Guide mode.");
        }

        // Always-on Accidental Window-Close Guard: never click a window's Close (X) frame button
        // or send Alt+F4 unless the user actually asked to close/exit/quit!
        if (IsAccidentalWindowClose(action, resolvedElement, userPrompt))
        {
            return new RiskAssessment(
                RiskLevel.Blocked,
                "AccidentalWindowClose",
                $"Blocked accidental close of '{snapshot.ActiveWindowTitle}' because the user did not ask to close the window.");
        }

        if (!requireApprovalForRiskyActions)
        {
            return new RiskAssessment(RiskLevel.Safe, "PolicyBypass", "Risk confirmation prompts are disabled in Settings.");
        }

        switch (action.Kind)
        {
            case ActionKind.Click:
            case ActionKind.DoubleClick:
            case ActionKind.RightClick:
                return AssessClick(action, resolvedElement);

            case ActionKind.TypeText:
                return AssessTypeText(action, snapshot, resolvedElement);

            case ActionKind.PressHotkey:
                return AssessHotkey(action, snapshot);

            default:
                return new RiskAssessment(RiskLevel.Safe, "Standard", "Standard desktop interaction.");
        }
    }

    public static bool IsReadOnlyOrVisualAction(ActionKind kind) =>
        kind is ActionKind.Annotate
            or ActionKind.ClearAnnotations
            or ActionKind.ZoomRegion
            or ActionKind.Look
            or ActionKind.Wait
            or ActionKind.Done;

    public static bool IsAccidentalWindowClose(
        AgentAction action,
        UiElementNode? resolvedElement,
        string? userPrompt)
    {
        if (!string.IsNullOrWhiteSpace(userPrompt) && UserRequestedCloseRegex().IsMatch(userPrompt))
        {
            return false;
        }

        if (action.Kind == ActionKind.PressHotkey && action.Keys is { Count: >= 2 })
        {
            bool hasAlt = false;
            bool hasF4 = false;
            for (int i = 0; i < action.Keys.Count; i++)
            {
                string k = action.Keys[i].Trim().ToLowerInvariant();
                if (k is "alt" or "lalt" or "ralt" or "menu") hasAlt = true;
                else if (k == "f4") hasF4 = true;
            }

            if (hasAlt && hasF4)
            {
                return true;
            }
        }

        if (action.Kind is ActionKind.Click or ActionKind.DoubleClick)
        {
            if (resolvedElement is not null)
            {
                string name = resolvedElement.Name.Trim();
                string autoId = resolvedElement.AutomationId.Trim();
                bool isWindowCloseButton =
                    resolvedElement.ControlType.Equals("Button", StringComparison.OrdinalIgnoreCase) &&
                    (WindowCloseControlNames.Contains(name) ||
                     autoId.Equals("Close", StringComparison.OrdinalIgnoreCase) ||
                     autoId.Equals("CloseButton", StringComparison.OrdinalIgnoreCase));

                if (isWindowCloseButton)
                {
                    return true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(action.TargetText) &&
                     WindowCloseControlNames.Contains(action.TargetText.Trim()))
            {
                return true;
            }
        }

        return false;
    }

    private static RiskAssessment AssessClick(AgentAction action, UiElementNode? element)
    {
        if (element?.IsPassword == true)
        {
            return new RiskAssessment(
                RiskLevel.NeedsApproval,
                "Credentials",
                "Target element is a password or credential input field.");
        }

        // Prefer the actual UI element label when resolved so prose in action.Reason cannot cause false positives.
        string[] inspectParts = element is not null && (!string.IsNullOrWhiteSpace(element.Name) || !string.IsNullOrWhiteSpace(element.AutomationId))
            ? [element.Name, element.AutomationId]
            : [action.Reason ?? string.Empty, action.Label ?? string.Empty];

        string combined = string.Join(' ', inspectParts.Where(static s => !string.IsNullOrWhiteSpace(s))).ToLowerInvariant();

        // Exact "Post" submit button triggers approval, whereas reading/loading feed items ("Show 26 posts") is safe.
        string exactName = (element?.Name ?? string.Empty).Trim().ToLowerInvariant();
        if (exactName == "post" && !BenignPostsNavigationRegex().IsMatch(combined))
        {
            return new RiskAssessment(
                RiskLevel.NeedsApproval,
                "IrreversibleOrExternal",
                "Clicking 'Post' may publish content publicly.");
        }

        foreach (string keyword in HighRiskUiKeywords)
        {
            if (ContainsWholePhrase(combined, keyword))
            {
                return new RiskAssessment(
                    RiskLevel.NeedsApproval,
                    "IrreversibleOrExternal",
                    $"Clicking '{element?.Name ?? action.Reason ?? keyword}' may trigger a destructive, financial, or external action.");
            }
        }

        return new RiskAssessment(RiskLevel.Safe, "Click", "Standard UI click.");
    }

    private static bool ContainsWholePhrase(string text, string phrase)
    {
        int idx = text.IndexOf(phrase, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int end = idx + phrase.Length;
            bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            idx = text.IndexOf(phrase, idx + 1, StringComparison.Ordinal);
        }

        return false;
    }

    private static RiskAssessment AssessTypeText(AgentAction action, UiSnapshot snapshot, UiElementNode? element)
    {
        string text = action.Text ?? string.Empty;

        if (element?.IsPassword == true)
        {
            return new RiskAssessment(
                RiskLevel.NeedsApproval,
                "Credentials",
                "Typing into a password field requires explicit approval.");
        }

        if (DestructiveCommandRegex().IsMatch(text))
        {
            return new RiskAssessment(
                RiskLevel.NeedsApproval,
                "DestructiveCommand",
                $"Typed command matches a potentially destructive pattern: '{Truncate(text, 72)}'.");
        }

        string proc = snapshot.ActiveProcessName.ToLowerInvariant();
        if (TerminalProcessHints.Any(h => proc.Contains(h, StringComparison.Ordinal)) &&
            (text.Contains('\n') || text.Contains('\r')))
        {
            return new RiskAssessment(
                RiskLevel.NeedsApproval,
                "TerminalExecution",
                $"Executing a command inside '{snapshot.ActiveProcessName}' requires approval.");
        }

        return new RiskAssessment(RiskLevel.Safe, "TypeText", "Standard text input.");
    }

    private static RiskAssessment AssessHotkey(AgentAction action, UiSnapshot snapshot)
    {
        if (action.Keys is null || action.Keys.Count == 0)
        {
            return new RiskAssessment(RiskLevel.Safe, "Hotkey", "Empty hotkey.");
        }

        HashSet<string> normalized = new(
            action.Keys.Select(static k => k.Trim().ToLowerInvariant()),
            StringComparer.Ordinal);

        if (normalized.Contains("shift") && (normalized.Contains("delete") || normalized.Contains("del")))
        {
            return new RiskAssessment(
                RiskLevel.NeedsApproval,
                "PermanentDelete",
                "Shift+Delete permanently bypasses the Recycle Bin.");
        }

        if (normalized.Contains("alt") && normalized.Contains("f4"))
        {
            return new RiskAssessment(
                RiskLevel.NeedsApproval,
                "CloseApplication",
                $"Alt+F4 will close '{snapshot.ActiveWindowTitle}'.");
        }

        if ((normalized.Contains("ctrl") || normalized.Contains("control")) && normalized.Contains("enter"))
        {
            string title = snapshot.ActiveWindowTitle.ToLowerInvariant();
            if (title.Contains("mail", StringComparison.Ordinal) ||
                title.Contains("outlook", StringComparison.Ordinal) ||
                title.Contains("gmail", StringComparison.Ordinal) ||
                title.Contains("discord", StringComparison.Ordinal) ||
                title.Contains("slack", StringComparison.Ordinal) ||
                title.Contains("teams", StringComparison.Ordinal))
            {
                return new RiskAssessment(
                    RiskLevel.NeedsApproval,
                    "SendMessage",
                    $"Ctrl+Enter in '{snapshot.ActiveWindowTitle}' may send an external message.");
            }
        }

        return new RiskAssessment(RiskLevel.Safe, "Hotkey", "Standard keyboard shortcut.");
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : string.Concat(value.AsSpan(0, maxLen - 1), "…");
}
