using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RevitMCP.Core
{
    /// <summary>
    /// Pure logic behind the experimental room-finish tools (#174):
    /// create_room_finish_walls / create_room_finish_slabs / apply_room_finish_color_scheme /
    /// copy_room_finish_values.
    ///
    /// Methods: domain/room-finish-element-modeling.md (geometry, threshold rectangle, heights)
    /// and domain/finish-schedule-governance.md (code normalisation: trim, full-width space, '+' tokens,
    /// blank / '-' = no code).
    ///
    /// No Revit types on purpose: tests/RevitMCP.Tests.RoomFinish compiles this file directly.
    /// Units are whatever the caller uses consistently (the add-in passes feet, the tests pass mm).
    /// </summary>
    internal static class RoomFinishMath
    {
        internal struct P2
        {
            public double X;
            public double Y;

            public P2(double x, double y)
            {
                X = x;
                Y = y;
            }

            public override string ToString()
            {
                return string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###})", X, Y);
            }
        }

        internal sealed class OffsetEdge
        {
            /// <summary>Index of the source edge (p[i] -> p[i+1]) in the cleaned loop.</summary>
            public int SourceIndex;
            public P2 Start;
            public P2 End;
            public double Length;
            /// <summary>null when the edge is usable; otherwise "short" or "collapsed".</summary>
            public string SkipReason;
        }

        // ------------------------------------------------------------------ geometry

        internal static double Dist(P2 a, P2 b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>Shoelace signed area; &gt; 0 means counter-clockwise.</summary>
        internal static double SignedArea(IList<P2> pts)
        {
            double s = 0;
            int n = pts.Count;
            for (int i = 0; i < n; i++)
            {
                P2 a = pts[i], b = pts[(i + 1) % n];
                s += a.X * b.Y - b.X * a.Y;
            }
            return s / 2.0;
        }

        /// <summary>
        /// Domain step "迴圈先清理": drop edges no longer than <paramref name="minEdge"/> (and duplicate
        /// points), drop a repeated closing point, and merge adjacent collinear edges that run in the
        /// same direction (|sin| &lt; 1e-6, cos &gt; 0). Repeats until stable.
        /// </summary>
        internal static List<P2> CleanLoop(IList<P2> input, double minEdge)
        {
            var pts = new List<P2>(input);
            bool changed = true;
            while (changed && pts.Count >= 2)
            {
                changed = false;

                // short edges / duplicate points (closing edge included)
                for (int i = 0; i < pts.Count && pts.Count >= 2; i++)
                {
                    int j = (i + 1) % pts.Count;
                    if (Dist(pts[i], pts[j]) <= minEdge)
                    {
                        pts.RemoveAt(j);
                        changed = true;
                        i--;
                    }
                }

                // collinear, same-direction neighbours: drop the middle vertex
                for (int i = 0; i < pts.Count && pts.Count >= 3; i++)
                {
                    P2 prev = pts[(i - 1 + pts.Count) % pts.Count];
                    P2 cur = pts[i];
                    P2 next = pts[(i + 1) % pts.Count];
                    double ax = cur.X - prev.X, ay = cur.Y - prev.Y;
                    double bx = next.X - cur.X, by = next.Y - cur.Y;
                    double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
                    if (la <= 0 || lb <= 0) continue;
                    double sin = (ax * by - ay * bx) / (la * lb);
                    double cos = (ax * bx + ay * by) / (la * lb);
                    if (Math.Abs(sin) < 1e-6 && cos > 0)
                    {
                        pts.RemoveAt(i);
                        changed = true;
                        i--;
                    }
                }
            }
            return pts;
        }

        /// <summary>
        /// Returns the loop ordered so that the room interior lies on the LEFT of every edge:
        /// an outer loop counter-clockwise, an island loop (column, shaft) clockwise.
        /// Revit already delivers boundaries this way; this makes the offset independent of that.
        /// </summary>
        internal static List<P2> OrientInteriorLeft(IList<P2> pts, bool isOuterLoop)
        {
            var list = new List<P2>(pts);
            double a = SignedArea(list);
            bool ccw = a > 0;
            if (isOuterLoop != ccw) list.Reverse();
            return list;
        }

        /// <summary>
        /// Offsets an all-straight loop to the left (the room interior, see OrientInteriorLeft) by
        /// <paramref name="distance"/> and re-joins every corner at the intersection of the two
        /// neighbouring offset lines. Parallel neighbours (no intersection) keep the offset start
        /// point. Edges shorter than <paramref name="minLength"/> after offset are marked "short";
        /// edges whose direction flips are marked "collapsed". Both stay in the list with SkipReason
        /// set so the caller can report them.
        /// </summary>
        internal static List<OffsetEdge> OffsetStraightLoop(IList<P2> loop, double distance, double minLength)
        {
            int n = loop.Count;
            var result = new List<OffsetEdge>();
            if (n < 3) return result;

            var ux = new double[n];
            var uy = new double[n];
            var ox = new double[n];   // offset start point of edge i
            var oy = new double[n];
            for (int i = 0; i < n; i++)
            {
                P2 a = loop[i], b = loop[(i + 1) % n];
                double len = Dist(a, b);
                ux[i] = (b.X - a.X) / len;
                uy[i] = (b.Y - a.Y) / len;
                // left normal = (-uy, ux)
                ox[i] = a.X - uy[i] * distance;
                oy[i] = a.Y + ux[i] * distance;
            }

            var v = new P2[n];
            for (int i = 0; i < n; i++)
            {
                int p = (i - 1 + n) % n;
                // line p: O_p + t * u_p ; line i: O_i + s * u_i
                double cross = ux[p] * uy[i] - uy[p] * ux[i];
                if (Math.Abs(cross) < 1e-9)
                {
                    v[i] = new P2(ox[i], oy[i]);
                    continue;
                }
                double dx = ox[i] - ox[p], dy = oy[i] - oy[p];
                double t = (dx * uy[i] - dy * ux[i]) / cross;
                v[i] = new P2(ox[p] + ux[p] * t, oy[p] + uy[p] * t);
            }

            for (int i = 0; i < n; i++)
            {
                P2 s = v[i], e = v[(i + 1) % n];
                double len = Dist(s, e);
                var edge = new OffsetEdge { SourceIndex = i, Start = s, End = e, Length = len };
                double dot = (e.X - s.X) * ux[i] + (e.Y - s.Y) * uy[i];
                if (dot <= 0 && len > 0) edge.SkipReason = "collapsed";
                else if (len < minLength) edge.SkipReason = "short";
                result.Add(edge);
            }
            return result;
        }

        /// <summary>True when two segments have the same end points (either direction) within tol.</summary>
        internal static bool SegmentsMatch(P2 a0, P2 a1, P2 b0, P2 b1, double tol)
        {
            return (Dist(a0, b0) <= tol && Dist(a1, b1) <= tol) ||
                   (Dist(a0, b1) <= tol && Dist(a1, b0) <= tol);
        }

        /// <summary>
        /// Threshold slab (過門石): rectangle centred on <paramref name="center"/>, <paramref name="width"/>
        /// along the wall direction, <paramref name="depth"/> across it. Returned counter-clockwise.
        /// </summary>
        internal static List<P2> ThresholdRectangle(P2 center, double dirX, double dirY, double width, double depth)
        {
            double len = Math.Sqrt(dirX * dirX + dirY * dirY);
            if (len <= 0) throw new ArgumentException("wall direction has zero length");
            double ux = dirX / len, uy = dirY / len;
            double nx = -uy, ny = ux;
            double hw = width / 2.0, hd = depth / 2.0;
            var pts = new List<P2>
            {
                new P2(center.X - ux * hw - nx * hd, center.Y - uy * hw - ny * hd),
                new P2(center.X + ux * hw - nx * hd, center.Y + uy * hw - ny * hd),
                new P2(center.X + ux * hw + nx * hd, center.Y + uy * hw + ny * hd),
                new P2(center.X - ux * hw + nx * hd, center.Y - uy * hw + ny * hd),
            };
            if (SignedArea(pts) < 0) pts.Reverse();
            return pts;
        }

        /// <summary>
        /// Wall height band (domain step 1.5): top - topOffset - base - baseOffset, or the fixed height.
        /// The top must be at least 1 unit-mm above the base; the result is never below minHeight.
        /// All arguments in the same unit. Returns null and sets error when invalid.
        /// </summary>
        internal static double? WallHeight(
            double baseElevation, double baseOffset,
            double? topElevation, double topOffset,
            double? fixedHeight, double oneMm, double minHeight, out string error)
        {
            error = null;
            double h;
            if (topElevation.HasValue)
            {
                h = topElevation.Value + topOffset - (baseElevation + baseOffset);
            }
            else if (fixedHeight.HasValue)
            {
                h = fixedHeight.Value;
            }
            else
            {
                error = "Give a top level (topLevelId / topLevelName) or heightMm.";
                return null;
            }

            if (h < oneMm)
            {
                error = "The wall top must be at least 1 mm above the wall base.";
                return null;
            }
            return Math.Max(h, minHeight);
        }

        // ------------------------------------------------------------------ finish values

        /// <summary>domain/finish-schedule-governance.md: blank, whitespace-only and "-" mean "no code".</summary>
        internal static bool IsBlankFinishValue(string value)
        {
            if (value == null) return true;
            string t = value.Replace('　', ' ').Trim();
            return t.Length == 0 || t == "-";
        }

        /// <summary>Key under which values that differ only by whitespace (incl. full-width) are merged.</summary>
        internal static string WhitespaceKey(string value)
        {
            if (value == null) return "";
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (!char.IsWhiteSpace(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>finish-schedule-governance step 1.4: trim, full-width space to half, split on '+', drop empty tokens.</summary>
        internal static List<string> ParseCodes(string value)
        {
            if (value == null) return new List<string>();
            return value.Replace('　', ' ')
                .Split('+')
                .Select(t => t.Trim())
                .Where(t => t.Length > 0 && t != "-")
                .ToList();
        }

        /// <summary>
        /// Token-level difference between two finish values, e.g. "F1+F2" -> "F2+F3" gives "-F1 +F3".
        /// Empty string when the code sets are equal (the raw strings may still differ in spacing/order).
        /// </summary>
        internal static string CodeDiff(string oldValue, string newValue)
        {
            var oldCodes = ParseCodes(oldValue);
            var newCodes = ParseCodes(newValue);
            var removed = oldCodes.Where(c => !newCodes.Contains(c, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal);
            var added = newCodes.Where(c => !oldCodes.Contains(c, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal);
            var parts = removed.Select(c => "-" + c).Concat(added.Select(c => "+" + c)).ToList();
            return string.Join(" ", parts);
        }

        // ------------------------------------------------------------------ colour scheme / filters

        /// <summary>
        /// Field names that identify a room rather than describe its finish. They are refused by the
        /// colour scheme and the copy tool (copying a room number onto many rooms would corrupt the model).
        /// The add-in also refuses the matching built-in parameters by id.
        /// </summary>
        internal static bool IsIdentityFieldName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            string n = name.Trim();
            if (n.StartsWith("IFC", StringComparison.OrdinalIgnoreCase)) return true;
            var identity = new List<string>
            {
                "number", "name", "level", "room number", "room name",
                "編號", "名稱", "樓層", "房間編號", "房間名稱", "標高"
            };
            return identity.Any(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Characters Revit refuses in element names, replaced by full-width look-alikes.</summary>
        internal static string SanitizeElementName(string name)
        {
            if (name == null) return "";
            var map = new Dictionary<char, char>
            {
                { '\\', '＼' }, { ':', '：' }, { '{', '｛' }, { '}', '｝' }, { '[', '［' }, { ']', '］' },
                { '|', '｜' }, { ';', '；' }, { '<', '＜' }, { '>', '＞' }, { '?', '？' }, { '`', '｀' }, { '~', '～' }
            };
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                sb.Append(map.TryGetValue(c, out char r) ? r : c);
            }
            return sb.ToString();
        }

        internal sealed class ColorGroup
        {
            public string Key;
            /// <summary>Distinct raw values (ordinal) that collapse to Key; each becomes one equals-rule (OR).</summary>
            public List<string> RawValues = new List<string>();
            public string FilterName;
            public byte R, G, B;
            public int RoomCount;
        }

        /// <summary>
        /// Groups the non-blank values of the chosen field (one entry per room) into one filter per
        /// whitespace-insensitive key, names the filters &lt;prefix&gt;&lt;field&gt;-&lt;key&gt; (sanitised; a
        /// collision after sanitising gets " (2)", " (3)"... in key order) and assigns colours.
        /// colorMode "byCode": colour derived from the key alone (stable across runs and models);
        /// "even": hues spread evenly over the sorted keys.
        /// </summary>
        internal static List<ColorGroup> BuildColorGroups(IEnumerable<string> roomValues, string prefix, string fieldLabel, string colorMode)
        {
            var groups = new Dictionary<string, ColorGroup>(StringComparer.Ordinal);
            foreach (string raw in roomValues)
            {
                if (IsBlankFinishValue(raw)) continue;
                string key = WhitespaceKey(raw);
                if (!groups.TryGetValue(key, out ColorGroup g))
                {
                    g = new ColorGroup { Key = key };
                    groups[key] = g;
                }
                if (!g.RawValues.Contains(raw, StringComparer.Ordinal)) g.RawValues.Add(raw);
                g.RoomCount++;
            }

            var ordered = groups.Values.OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool even = string.Equals(colorMode, "even", StringComparison.OrdinalIgnoreCase);
            for (int i = 0; i < ordered.Count; i++)
            {
                ColorGroup g = ordered[i];
                g.RawValues.Sort(StringComparer.Ordinal);
                string baseName = SanitizeElementName((prefix ?? "") + (fieldLabel ?? "") + "-" + g.Key);
                string name = baseName;
                int k = 2;
                while (!usedNames.Add(name))
                {
                    name = baseName + " (" + k.ToString(CultureInfo.InvariantCulture) + ")";
                    k++;
                }
                g.FilterName = name;

                double hue = even
                    ? (ordered.Count == 0 ? 0 : 360.0 * i / ordered.Count)
                    : HueFromKey(g.Key);
                HsvToRgb(hue, 0.55, 0.92, out g.R, out g.G, out g.B);
            }
            return ordered;
        }

        /// <summary>Stable hue in [0, 360) from FNV-1a over the key's UTF-16 code units.</summary>
        internal static double HueFromKey(string key)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char c in key ?? "")
                {
                    h ^= c;
                    h *= 16777619;
                }
                return (h % 3600) / 10.0;
            }
        }

        internal static void HsvToRgb(double h, double s, double v, out byte r, out byte g, out byte b)
        {
            h = ((h % 360) + 360) % 360;
            double c = v * s;
            double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
            double m = v - c;
            double rr, gg, bb;
            if (h < 60) { rr = c; gg = x; bb = 0; }
            else if (h < 120) { rr = x; gg = c; bb = 0; }
            else if (h < 180) { rr = 0; gg = c; bb = x; }
            else if (h < 240) { rr = 0; gg = x; bb = c; }
            else if (h < 300) { rr = x; gg = 0; bb = c; }
            else { rr = c; gg = 0; bb = x; }
            r = (byte)Math.Round((rr + m) * 255);
            g = (byte)Math.Round((gg + m) * 255);
            b = (byte)Math.Round((bb + m) * 255);
        }
    }
}
