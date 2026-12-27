using System.Text;

namespace Rasengan.Core.Models;

public readonly record struct UiTextAnchor(
    string Text,
    int Left,
    int Top,
    int Right,
    int Bottom);

/// <summary>
/// Disambiguates repeated UI buttons/links that share the exact same label (e.g. nine "Edit" or "Add to cart" buttons)
/// by pairing each duplicate with the closest 1-2 nearby sibling text/header/row labels in physical screen coordinates.
/// </summary>
public static class UiDisambiguator
{
    public static List<UiElementNode> AttachDuplicateContextLabels(
        IReadOnlyList<UiElementNode> elements,
        IReadOnlyList<UiTextAnchor> contextAnchors)
    {
        var result = new List<UiElementNode>(elements);
        if (result.Count < 2)
        {
            return result;
        }

        var groups = new Dictionary<(string ControlType, string Name), List<int>>();
        for (int i = 0; i < result.Count; i++)
        {
            UiElementNode el = result[i];
            if (string.IsNullOrWhiteSpace(el.Name))
            {
                continue;
            }

            if (el.ControlType is "Document" or "Text" or "Header")
            {
                continue;
            }

            var key = (el.ControlType, el.Name.Trim());
            if (!groups.TryGetValue(key, out List<int>? indices))
            {
                indices = [];
                groups[key] = indices;
            }

            indices.Add(i);
        }

        bool hasDuplicates = false;
        foreach (List<int> list in groups.Values)
        {
            if (list.Count > 1 && list.Count <= 80)
            {
                hasDuplicates = true;
                break;
            }
        }

        if (!hasDuplicates)
        {
            return result;
        }

        // Build unified candidate text pool from explicit text/header anchors + non-duplicate list/link items
        var pool = new List<UiTextAnchor>(Math.Min(contextAnchors.Count + result.Count, 480));
        for (int i = 0; i < contextAnchors.Count && pool.Count < 400; i++)
        {
            UiTextAnchor a = contextAnchors[i];
            if (!string.IsNullOrWhiteSpace(a.Text) && a.Text.Length < 180)
            {
                pool.Add(a);
            }
        }

        for (int i = 0; i < result.Count && pool.Count < 480; i++)
        {
            UiElementNode el = result[i];
            if (!string.IsNullOrWhiteSpace(el.Name) &&
                el.Name.Length < 180 &&
                el.ControlType is "Hyperlink" or "ListItem" or "TabItem" or "TreeItem" or "Text" or "Header")
            {
                pool.Add(new UiTextAnchor(el.Name.Trim(), el.Left, el.Top, el.Left + el.Width, el.Top + el.Height));
            }
        }

        if (pool.Count == 0)
        {
            return result;
        }

        foreach (((string _, string dupName), List<int> sameIndices) in groups)
        {
            if (sameIndices.Count <= 1 || sameIndices.Count > 80)
            {
                continue;
            }

            var nearPerElement = new Dictionary<int, List<(long GapSq, int Order, string Text)>>();

            for (int order = 0; order < pool.Count; order++)
            {
                UiTextAnchor anchor = pool[order];
                if (string.Equals(anchor.Text, dupName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Skip outer container labels that physically enclose any of the duplicate controls
                bool enclosesAny = false;
                for (int k = 0; k < sameIndices.Count; k++)
                {
                    UiElementNode el = result[sameIndices[k]];
                    if (el.Left >= anchor.Left &&
                        el.Top >= anchor.Top &&
                        (el.Left + el.Width) <= anchor.Right &&
                        (el.Top + el.Height) <= anchor.Bottom)
                    {
                        enclosesAny = true;
                        break;
                    }
                }

                if (enclosesAny)
                {
                    continue;
                }

                int bestElementIdx = -1;
                long bestGapSq = long.MaxValue;
                for (int k = 0; k < sameIndices.Count; k++)
                {
                    int elemIdx = sameIndices[k];
                    UiElementNode el = result[elemIdx];
                    long gapSq = ComputeRectEdgeDistanceSq(
                        anchor.Left, anchor.Top, anchor.Right, anchor.Bottom,
                        el.Left, el.Top, el.Left + el.Width, el.Top + el.Height);

                    if (gapSq < bestGapSq)
                    {
                        bestGapSq = gapSq;
                        bestElementIdx = elemIdx;
                    }
                }

                // Ignore distant unrelated text more than ~420px away
                if (bestElementIdx >= 0 && bestGapSq <= 420L * 420L)
                {
                    if (!nearPerElement.TryGetValue(bestElementIdx, out List<(long, int, string)>? list))
                    {
                        list = [];
                        nearPerElement[bestElementIdx] = list;
                    }

                    list.Add((bestGapSq, order, anchor.Text));
                }
            }

            foreach ((int elemIdx, List<(long GapSq, int Order, string Text)> hits) in nearPerElement)
            {
                hits.Sort(static (a, b) => a.GapSq.CompareTo(b.GapSq));
                var chosen = new List<(int Order, string Text)>(2);
                var seenTexts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < hits.Count && chosen.Count < 2; i++)
                {
                    string clean = CleanSingleLine(hits[i].Text);
                    if (clean.Length > 0 && seenTexts.Add(clean))
                    {
                        chosen.Add((hits[i].Order, clean));
                    }
                }

                if (chosen.Count == 0)
                {
                    continue;
                }

                chosen.Sort(static (a, b) => a.Order.CompareTo(b.Order));
                string label = string.Join(" · ", chosen.Select(static x => x.Text));
                if (label.Length > 72)
                {
                    label = string.Concat(label.AsSpan(0, 71), "…");
                }

                result[elemIdx] = result[elemIdx] with { ContextLabel = label };
            }
        }

        return result;
    }

    private static long ComputeRectEdgeDistanceSq(
        int l1, int t1, int r1, int b1,
        int l2, int t2, int r2, int b2)
    {
        long dx = Math.Max(Math.Max(l1 - r2, l2 - r1), 0);
        long dy = Math.Max(Math.Max(t1 - b2, t2 - b1), 0);
        return (dx * dx) + (dy * dy);
    }

    private static string CleanSingleLine(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        bool prevWs = true;
        foreach (char c in raw)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevWs)
                {
                    sb.Append(' ');
                    prevWs = true;
                }
            }
            else
            {
                sb.Append(c);
                prevWs = false;
            }
        }

        return sb.ToString().Trim();
    }
}
