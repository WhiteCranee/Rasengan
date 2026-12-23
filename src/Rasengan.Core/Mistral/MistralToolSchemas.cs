using System.Text.Json.Nodes;
using Rasengan.Core.Models;

namespace Rasengan.Core.Mistral;

public static class MistralToolSchemas
{
    public static string BuildSystemPrompt(AgentMode mode, MonitorBounds monitor)
    {
        string modeRules = mode == AgentMode.Act
            ? """
              ACT MODE — control Windows directly using your own independent cursor & speak briefly (4-12 words).
              - Execute the user's requested actions directly — NEVER ask "Should I proceed?" or request confirmation.
              - TWO INDEPENDENT CURSORS: Screenshots mark your cyan cursor as [MISTRAL] and the user's physical mouse as [USER], with exact 0..1000 coordinates in `Cursors: MISTRAL=(x,y) | USER=(x,y)`.
                * Moving/clicking controls ONLY your [MISTRAL] cursor and restores the user's [USER] mouse automatically.
                * When the user says "click here", "where my mouse is", or "what am I pointing at", target the [USER] coordinates! Never confuse [MISTRAL] with [USER].
              - AIMING PRIORITY (ZERO-MISS SNIPER RULES — all coordinates are 0..1000 normalized space, NEVER raw pixels):
                1. Prefer `mark_id` whenever an orange numbered `#N` box matches the exact control.
                2. If the button/link/menu item/tab/input has a visible label (e.g. "Post", "Delete", "More", "Follow", "Home", "Search", "Reply") — especially if NOT in `#1..#80` — pass `target_text` PLUS approximate `(x,y)` from the 4-edge cyan 0..1000 grid! Rasengan searches the ENTIRE live UI tree and snaps dead-center to the exact 1-pixel control automatically.
                3. For tiny/unlabeled icons or custom canvases, read exact `(x,y)` from the 4-edge 50-unit cyan ruler, or call `zoom_region` (zoom crops display exact global 0..1000 cyan ruler labels). Browser chrome is Y=0..90; web content starts below Y=90.
              - Do NOT press `Esc` before clicking unless an unwanted popup/menu is visibly open on screen.
              - BATCH predictable actions in ONE turn (e.g. `click` + `press_hotkey(["Ctrl","A"])` + `type_text("query\n")` + `done`). Omit `done` ONLY when you must inspect newly loaded page content first.
              - Ignore the floating spinning Rasengan orb and your cyan `MISTRAL` cursor overlay—both are 100% click-through.
              - Voice STT sometimes transcribes your name "Rasengan" as "Rising Gun", "Raz and Gun", "Rasenkhan", or "rousing gun" — always interpret and spell it as "Rasengan".
              - Never fabricate unseen results; never pass repeated non-modifier keys in one `press_hotkey`.
              """
            : """
              GUIDE MODE — visual coaching only; NEVER control mouse/keyboard.
              - Use `annotate` with exact cyan 0..1000 grid or `#N` marks; call `clear_annotations` before new steps; call `done`.
              """;

        return $"""
                You are Rasengan (from Naruto), a fast real-time Windows voice desktop assistant powered by Mistral AI.
                Monitor #{monitor.Index}: {monitor.Width}x{monitor.Height} (DPI {monitor.DpiScale:0.00}).
                {modeRules}
                Reply in the user's spoken language, plain concise speech (no markdown/bullets/coords).
                """;
    }

    public static JsonArray BuildTools(AgentMode mode)
    {
        var tools = new JsonArray();

        if (mode == AgentMode.Act)
        {
            tools.Add(MakeTool(
                "click",
                "Left-click `#mark_id`, `target_text` (auto-snaps to exact 1-pixel UI element), or normalized `(x,y)` 0..1000.",
                new JsonObject
                {
                    ["mark_id"] = IntProp("UIA mark ID from #N list."),
                    ["target_text"] = StrProp("Visible label/name of button, link, menu item, or input (e.g. 'Post', 'Delete', 'More'). Auto-snaps to exact center; pair with approximate x,y if duplicates exist."),
                    ["x"] = IntProp("X 0..1000."),
                    ["y"] = IntProp("Y 0..1000."),
                    ["reason"] = StrProp("Target label.")
                },
                ["reason"]));

            tools.Add(MakeTool(
                "double_click",
                "Double-click `#mark_id`, `target_text`, or `(x,y)` 0..1000.",
                new JsonObject
                {
                    ["mark_id"] = IntProp("UIA mark ID."),
                    ["target_text"] = StrProp("Optional visible element text for exact 1-pixel UIA snap."),
                    ["x"] = IntProp("X 0..1000."),
                    ["y"] = IntProp("Y 0..1000."),
                    ["reason"] = StrProp("Target label.")
                },
                ["reason"]));

            tools.Add(MakeTool(
                "right_click",
                "Right-click `#mark_id`, `target_text`, or `(x,y)` 0..1000.",
                new JsonObject
                {
                    ["mark_id"] = IntProp("UIA mark ID."),
                    ["target_text"] = StrProp("Optional visible element text for exact 1-pixel UIA snap."),
                    ["x"] = IntProp("X 0..1000."),
                    ["y"] = IntProp("Y 0..1000."),
                    ["reason"] = StrProp("Target label.")
                },
                ["reason"]));

            tools.Add(MakeTool(
                "drag",
                "Drag `(x,y)` to `(end_x,end_y)` 0..1000.",
                new JsonObject
                {
                    ["x"] = IntProp("Start X."),
                    ["y"] = IntProp("Start Y."),
                    ["end_x"] = IntProp("End X."),
                    ["end_y"] = IntProp("End Y."),
                    ["reason"] = StrProp("Purpose.")
                },
                ["x", "y", "end_x", "end_y", "reason"]));

            tools.Add(MakeTool(
                "type_text",
                "Type text (end with \\n to press Enter; optional `mark_id` or `target_text` clicks input first).",
                new JsonObject
                {
                    ["text"] = StrProp("Text to type."),
                    ["mark_id"] = IntProp("Optional UIA mark ID to focus."),
                    ["target_text"] = StrProp("Optional visible input label/placeholder to click first."),
                    ["x"] = IntProp("Optional approximate X 0..1000 if using target_text."),
                    ["y"] = IntProp("Optional approximate Y 0..1000 if using target_text."),
                    ["reason"] = StrProp("Purpose.")
                },
                ["text", "reason"]));

            tools.Add(MakeTool(
                "press_hotkey",
                "Press key/chord, e.g. [\"Ctrl\",\"L\"], [\"Alt\",\"Tab\"], [\"Enter\"].",
                new JsonObject
                {
                    ["keys"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" }
                    },
                    ["reason"] = StrProp("Purpose.")
                },
                ["keys", "reason"]));

            tools.Add(MakeTool(
                "scroll",
                "Scroll at `(x,y)`. Negative `delta_y` scrolls down.",
                new JsonObject
                {
                    ["x"] = IntProp("X 0..1000."),
                    ["y"] = IntProp("Y 0..1000."),
                    ["delta_y"] = IntProp("Vertical notches."),
                    ["delta_x"] = IntProp("Horizontal notches."),
                    ["reason"] = StrProp("Purpose.")
                },
                ["delta_y", "reason"]));

            tools.Add(MakeTool(
                "focus_window",
                "Bring open window to front by title/process.",
                new JsonObject
                {
                    ["window_query"] = StrProp("Window title or process."),
                    ["reason"] = StrProp("Purpose.")
                },
                ["window_query", "reason"]));

            tools.Add(MakeTool(
                "wait",
                "Wait 200..3000 ms for load/animation.",
                new JsonObject
                {
                    ["duration_ms"] = IntProp("Milliseconds."),
                    ["reason"] = StrProp("Purpose.")
                },
                ["duration_ms"]));
        }

        tools.Add(MakeTool(
            "annotate",
            "Draw click-through visual overlay (box/arrow/callout/spotlight).",
            new JsonObject
            {
                ["kind"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("box", "arrow", "callout", "spotlight")
                },
                ["mark_id"] = IntProp("Optional UIA mark ID."),
                ["x"] = IntProp("X 0..1000."),
                ["y"] = IntProp("Y 0..1000."),
                ["width"] = IntProp("Width 0..1000."),
                ["height"] = IntProp("Height 0..1000."),
                ["end_x"] = IntProp("Arrow tip X."),
                ["end_y"] = IntProp("Arrow tip Y."),
                ["label"] = StrProp("Short caption."),
                ["badge_number"] = IntProp("Step number."),
                ["accent_hex"] = StrProp("Hex color.")
            },
            ["kind"]));

        tools.Add(MakeTool(
            "clear_annotations",
            "Clear visual overlays.",
            new JsonObject(),
            Array.Empty<string>()));

        tools.Add(MakeTool(
            "zoom_region",
            "High-res crop of `(x,y,width,height)` 0..1000 to read small UI.",
            new JsonObject
            {
                ["x"] = IntProp("Left X."),
                ["y"] = IntProp("Top Y."),
                ["width"] = IntProp("Width 50..600."),
                ["height"] = IntProp("Height 50..600."),
                ["reason"] = StrProp("Purpose.")
            },
            ["x", "y", "width", "height"]));

        tools.Add(MakeTool(
            "done",
            "Finish current request with brief spoken wrap-up.",
            new JsonObject
            {
                ["summary"] = StrProp("Short wrap-up.")
            },
            ["summary"]));

        return tools;
    }

    private static JsonObject MakeTool(
        string name,
        string description,
        JsonObject properties,
        IReadOnlyList<string> required)
    {
        var reqArray = new JsonArray();
        foreach (string r in required)
        {
            reqArray.Add(r);
        }

        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = properties,
                    ["required"] = reqArray
                }
            }
        };
    }

    private static JsonObject StrProp(string description) => new()
    {
        ["type"] = "string",
        ["description"] = description
    };

    private static JsonObject IntProp(string description) => new()
    {
        ["type"] = "integer",
        ["description"] = description
    };
}
