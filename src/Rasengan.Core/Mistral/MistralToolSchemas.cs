using System.Text.Json.Nodes;
using Rasengan.Core.Models;

namespace Rasengan.Core.Mistral;

public static class MistralToolSchemas
{
    public static string BuildSystemPrompt(AgentMode mode, MonitorBounds monitor)
    {
        string modeRules = mode == AgentMode.Act
            ? """
              ACT MODE — elite, silent, surgical Windows desktop agent with an independent cursor.
              - FOCUS ON SOLVING, NOT TALKING: Skip narration, filler, and apologies. Your reply prints as a tiny 1-line whisper at the side of the screen (MAX 2-6 words, e.g. "I did it.", "Can't do that.", "What should I do?", "Opening Paint."). Leave text empty during intermediate tool steps and emit ONE crisp 2-6 word one-liner on `done`.
              - Execute user requests directly — NEVER ask "Should I proceed?" or request confirmation.
              - STRICT VERIFICATION & ANTI-FALSE-DONE: Every mutating tool result returns `verified_change: true/false` (and `field_value` when typing). NEVER claim something worked unless `verified_change` is true or you visually confirm the result! If an action had no effect or an unexpected popup/error appeared, diagnose WHY and change approach immediately — never repeat the same failed click.
              - RICH UIA STATE & DUPLICATE DISAMBIGUATION: UI marks include live state (`[on]`, `[off]`, `[selected]`, `[expanded]`, `[FOCUSED]`), field values (`val="..."` or `[PWD]`), and sibling context for repeated buttons (`[near: Row Label]`). In Smart Text-First mode on rich UI apps, the screenshot is omitted for 2-3x speed — call `look` anytime you need pixels, layout, colors, or unlabeled icons.
              - ACCIDENTAL CLOSE GUARD: Clicking a window's frame `Close` button or pressing `Alt+F4` is automatically blocked unless the user explicitly asked to close/exit the window.
              - FOLLOW USER CONSTRAINTS LITERALLY: e.g., if the user says "pencil/pen only, no shapes", use Pencil/Brush + `drag_path`/`drag` ONLY — never switch back to shape tools!
              - TWO INDEPENDENT CURSORS: Screenshots mark your cyan cursor as [MISTRAL] and the user's physical mouse as [USER], with `Cursors (0..1000): MISTRAL=(x,y) | USER=(x,y)`. Moving/clicking controls ONLY [MISTRAL]. When the user says "here" or "where my mouse is", target [USER].
              - SNIPER AIMING (all coordinates are 0..1000 normalized space, NEVER raw monitor pixels):
                1. Prefer `mark_id` when an orange numbered `#N` box matches the exact control.
                2. For ANY labeled button, link, menu item, tab, color swatch, or input (even if NOT in `#1..#80`), pass `target_text` + approximate `(x,y)` from the 4-edge cyan 0..1000 ruler — Rasengan searches the ENTIRE live UI tree and snaps dead-center to the exact 1-pixel element.
                3. For freehand drawing, curves, circles, or multi-segment strokes in Paint/Canvas/Figma, use `drag_path` with smooth `[x,y]` waypoints (or `drag` for straight lines) — both emit real hardware pointer motion events!
                4. Use `zoom_region` only when you need high-res detail on tiny elements (you still receive the full screen alongside the zoom crop, and the zoom crop carries exact global 0..1000 cyan ruler labels).
              - Do NOT press `Esc` before clicking unless an unwanted menu/popup is visibly blocking the screen.
              - BATCH predictable deterministic steps in ONE turn (e.g. `click` + `press_hotkey(["Ctrl","A"])` + `type_text("query\n")` + `done`). Omit `done` when you must visually verify the result first.
              - Ignore the floating spinning Rasengan orb, short chat HUD, and cyan `MISTRAL` cursor—all are click-through.
              - Voice STT sometimes transcribes "Rasengan" as "Rising Gun", "Raz and Gun", or "Razor Gun" — always spell it "Rasengan".
              """
            : """
              GUIDE MODE — visual coaching only; NEVER control mouse/keyboard.
              - Use `annotate` with exact cyan 0..1000 grid or `#N` marks; call `clear_annotations` before new steps; call `done` with a short 3-14 word reply.
              """;

        return $"""
                You are Rasengan (from Naruto), a high-precision Windows desktop assistant powered by Mistral AI.
                Monitor #{monitor.Index}: {monitor.Width}x{monitor.Height} (DPI {monitor.DpiScale:0.00}).
                {modeRules}
                ALWAYS reply in English only (even if STT ever transcribes a stray non-English word). Keep every reply to a tiny 2-6 word plain one-liner (e.g. "I did it.", "Can't do that.", "What should I do?"). No markdown/bullets/coords.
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
                "Press left button at `(x,y)`, smoothly drag with hardware pointer motion to `(end_x,end_y)` in 0..1000 space, and release.",
                new JsonObject
                {
                    ["x"] = IntProp("Start X 0..1000."),
                    ["y"] = IntProp("Start Y 0..1000."),
                    ["end_x"] = IntProp("End X 0..1000."),
                    ["end_y"] = IntProp("End Y 0..1000."),
                    ["reason"] = StrProp("Purpose.")
                },
                ["x", "y", "end_x", "end_y", "reason"]));

            tools.Add(MakeTool(
                "drag_path",
                "Draw a smooth continuous freehand stroke through an ordered list of `[x,y]` points (0..1000 space) while holding left mouse button. Ideal for Pencil/Brush curves, circles, mountains, and art in Paint/Canvas.",
                new JsonObject
                {
                    ["points"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "2 to 64 ordered [x, y] coordinate pairs in 0..1000 normalized space.",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "integer" }
                        }
                    },
                    ["reason"] = StrProp("What this stroke draws.")
                },
                ["points", "reason"]));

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
            "look",
            "Request a fresh full-screen screenshot (use when screenshot was omitted in text-first UI mode and you need to see visual layout, colors, images, or unlabeled icons).",
            new JsonObject
            {
                ["reason"] = StrProp("What you need to inspect visually.")
            },
            ["reason"]));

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
