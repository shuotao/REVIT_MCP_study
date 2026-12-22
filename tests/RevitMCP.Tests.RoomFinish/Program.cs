using System;
using System.Collections.Generic;
using System.Linq;
using RevitMCP.Core;
using P2 = RevitMCP.Core.RoomFinishMath.P2;

namespace RevitMCP.Tests.RoomFinish
{
    /// <summary>
    /// Pure checks for RoomFinishMath, the Revit-free logic behind the experimental room finish tools (#174):
    /// loop cleanup, inward offset with corner joins (rectangle, L-shape, island loop, short and collapsed edges),
    /// threshold rectangle, wall height band, finish-code normalisation and the colour-scheme filter plan.
    /// All shapes are synthetic, in mm. Reading room boundaries and creating elements in Revit is NOT covered.
    /// Exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _checks, _failures;

        private static int Main()
        {
            Rectangle();
            LShape();
            Island();
            ShortAndCollapsedEdges();
            Cleanup();
            Segments();
            Threshold();
            Heights();
            FinishValues();
            ColorGroups();
            Names();
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} checks passed");
            return _failures == 0 ? 0 : 1;
        }

        private static void Check(string name, bool ok, string detail = null)
        {
            _checks++;
            if (!ok) _failures++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{(ok || detail == null ? "" : "  -> " + detail)}");
        }

        private static bool Near(P2 a, double x, double y, double tol = 1e-6) => Math.Abs(a.X - x) <= tol && Math.Abs(a.Y - y) <= tol;

        private static List<P2> Pts(params double[] xy)
        {
            var l = new List<P2>();
            for (int i = 0; i < xy.Length; i += 2) l.Add(new P2(xy[i], xy[i + 1]));
            return l;
        }

        private static string Dump(IEnumerable<RoomFinishMath.OffsetEdge> edges) =>
            string.Join(" ", edges.Select(e => $"{e.Start}->{e.End}{(e.SkipReason != null ? "[" + e.SkipReason + "]" : "")}"));

        private static void Rectangle()
        {
            var rect = Pts(0, 0, 4000, 0, 4000, 3000, 0, 3000);
            var loop = RoomFinishMath.OrientInteriorLeft(RoomFinishMath.CleanLoop(rect, 1), true);
            var edges = RoomFinishMath.OffsetStraightLoop(loop, 50, 10);
            Check("rectangle: 4 edges, none skipped", edges.Count == 4 && edges.All(e => e.SkipReason == null), Dump(edges));
            Check("rectangle: corners joined 50 mm inside",
                Near(edges[0].Start, 50, 50) && Near(edges[1].Start, 3950, 50) && Near(edges[2].Start, 3950, 2950) && Near(edges[3].Start, 50, 2950),
                Dump(edges));
            Check("rectangle: closed (end of each edge = start of next)",
                Enumerable.Range(0, 4).All(i => RoomFinishMath.Dist(edges[i].End, edges[(i + 1) % 4].Start) < 1e-9));

            // same room delivered clockwise: orientation is normalised, result is the same rectangle
            var cw = Enumerable.Reverse(rect).ToList();
            var edgesCw = RoomFinishMath.OffsetStraightLoop(RoomFinishMath.OrientInteriorLeft(cw, true), 50, 10);
            var cornersCw = edgesCw.Select(e => e.Start).ToList();
            Check("rectangle given clockwise: still offset inward",
                cornersCw.Any(p => Near(p, 50, 50)) && cornersCw.Any(p => Near(p, 3950, 2950)) && cornersCw.All(p => p.X >= 49 && p.X <= 3951),
                Dump(edgesCw));
        }

        private static void LShape()
        {
            var l = Pts(0, 0, 4000, 0, 4000, 2000, 2000, 2000, 2000, 4000, 0, 4000);
            var edges = RoomFinishMath.OffsetStraightLoop(RoomFinishMath.OrientInteriorLeft(l, true), 50, 10);
            var c = edges.Select(e => e.Start).ToList();
            Check("L-shape: 6 edges, none skipped", edges.Count == 6 && edges.All(e => e.SkipReason == null), Dump(edges));
            Check("L-shape: convex corners 50 mm inside",
                Near(c[0], 50, 50) && Near(c[1], 3950, 50) && Near(c[2], 3950, 1950) && Near(c[4], 1950, 3950) && Near(c[5], 50, 3950), Dump(edges));
            Check("L-shape: re-entrant corner moves to (1950, 1950)", Near(c[3], 1950, 1950), Dump(edges));
            double area = Math.Abs(RoomFinishMath.SignedArea(c));
            double expected = 3900.0 * 1900 + 1900.0 * 2000; // 3900x1900 lower bar + 1900x2000 upper leg
            Check("L-shape: offset polygon area", Math.Abs(area - expected) < 1e-6, $"{area} vs {expected}");
        }

        private static void Island()
        {
            // column 400 x 400 inside the room; Revit gives islands clockwise, here it comes counter-clockwise on purpose
            var column = Pts(1000, 1000, 1400, 1000, 1400, 1400, 1000, 1400);
            var loop = RoomFinishMath.OrientInteriorLeft(column, false);
            Check("island: oriented clockwise", RoomFinishMath.SignedArea(loop) < 0);
            var edges = RoomFinishMath.OffsetStraightLoop(loop, 50, 10);
            var c = edges.Select(e => e.Start).ToList();
            Check("island: wall wraps the column on the room side (500 x 500 centre-line square)",
                edges.Count == 4 && edges.All(e => e.SkipReason == null) &&
                c.All(p => (Math.Abs(p.X - 950) < 1e-6 || Math.Abs(p.X - 1450) < 1e-6) && (Math.Abs(p.Y - 950) < 1e-6 || Math.Abs(p.Y - 1450) < 1e-6)),
                Dump(edges));
            Check("island: area 500 x 500", Math.Abs(Math.Abs(RoomFinishMath.SignedArea(c)) - 250000) < 1e-6);
        }

        private static void ShortAndCollapsedEdges()
        {
            // 30 mm chamfer: 42.4 mm long, after a 50 mm offset only ~1 mm remains -> "short"
            var chamfer = Pts(0, 0, 4000, 0, 4000, 2970, 3970, 3000, 0, 3000);
            var edges = RoomFinishMath.OffsetStraightLoop(RoomFinishMath.OrientInteriorLeft(chamfer, true), 50, 10);
            Check("short edge: chamfer marked short", edges.Count(e => e.SkipReason == "short") == 1 && edges[2].SkipReason == "short", Dump(edges));
            Check("short edge: other edges kept", edges.Count(e => e.SkipReason == null) == 4, Dump(edges));
            Check("short edge: remaining length below 10 mm", edges[2].Length < 10 && edges[2].Length > 0, edges[2].Length.ToString());

            // 8 mm chamfer: the offset flips its direction -> "collapsed"
            var tiny = Pts(0, 0, 4000, 0, 4000, 2992, 3992, 3000, 0, 3000);
            var e2 = RoomFinishMath.OffsetStraightLoop(RoomFinishMath.OrientInteriorLeft(tiny, true), 50, 10);
            Check("collapsed edge: tiny chamfer marked collapsed", e2[2].SkipReason == "collapsed", Dump(e2));

            // 10 mm minimum is exclusive of the limit: exactly 10 mm stays
            var strip = Pts(0, 0, 110, 0, 110, 1000, 0, 1000);
            var e3 = RoomFinishMath.OffsetStraightLoop(strip, 50, 10);
            Check("10 mm edge after offset is kept", e3[0].SkipReason == null && Math.Abs(e3[0].Length - 10) < 1e-6, Dump(e3));
        }

        private static void Cleanup()
        {
            // duplicate point, a 0.5 mm edge and a collinear mid-point on the bottom edge
            var dirty = Pts(0, 0, 2000, 0, 2000, 0, 4000, 0, 4000, 3000, 4000.5, 3000, 0, 3000);
            var clean = RoomFinishMath.CleanLoop(dirty, 1);
            Check("cleanup: 4 vertices remain", clean.Count == 4, string.Join(" ", clean));
            Check("cleanup: area unchanged within tolerance", Math.Abs(Math.Abs(RoomFinishMath.SignedArea(clean)) - 12000000) < 2000);

            // closing point repeated at the end
            var closed = Pts(0, 0, 10, 0, 10, 10, 0, 10, 0, 0);
            Check("cleanup: repeated closing point dropped", RoomFinishMath.CleanLoop(closed, 1).Count == 4);

            // a U-turn (antiparallel neighbours) is NOT merged
            var spike = Pts(0, 0, 100, 0, 50, 0, 50, 50);
            Check("cleanup: antiparallel edges kept", RoomFinishMath.CleanLoop(spike, 1).Count == 4);
        }

        private static void Segments()
        {
            Check("segments match same direction", RoomFinishMath.SegmentsMatch(new P2(0, 0), new P2(10, 0), new P2(0.5, 0), new P2(10, 0.5), 1));
            Check("segments match reversed", RoomFinishMath.SegmentsMatch(new P2(0, 0), new P2(10, 0), new P2(10, 0), new P2(0, 0), 1));
            Check("segments differ", !RoomFinishMath.SegmentsMatch(new P2(0, 0), new P2(10, 0), new P2(0, 0), new P2(12, 0), 1));
        }

        private static void Threshold()
        {
            var r = RoomFinishMath.ThresholdRectangle(new P2(100, 200), 0, 1, 900, 200);
            Check("threshold: counter-clockwise", RoomFinishMath.SignedArea(r) > 0);
            Check("threshold: area = width x depth", Math.Abs(RoomFinishMath.SignedArea(r) - 180000) < 1e-6);
            Check("threshold: width along the wall, depth across",
                r.All(p => (Math.Abs(p.X - 0) < 1e-6 || Math.Abs(p.X - 200) < 1e-6) && (Math.Abs(p.Y + 250) < 1e-6 || Math.Abs(p.Y - 650) < 1e-6)),
                string.Join(" ", r));
            var skew = RoomFinishMath.ThresholdRectangle(new P2(0, 0), 1, 1, 1000, 100);
            Check("threshold: diagonal wall keeps area", Math.Abs(RoomFinishMath.SignedArea(skew) - 100000) < 1e-6);
        }

        private static void Heights()
        {
            double? h = RoomFinishMath.WallHeight(0, 0, 3000, -100, null, 1, 10, out string err);
            Check("height: top level + offset", h.HasValue && Math.Abs(h.Value - 2900) < 1e-9 && err == null);
            h = RoomFinishMath.WallHeight(0, 50, 3000, 0, null, 1, 10, out err);
            Check("height: base offset subtracted", h.HasValue && Math.Abs(h.Value - 2950) < 1e-9);
            h = RoomFinishMath.WallHeight(3000, 0, 3000, 0.5, null, 1, 10, out err);
            Check("height: top less than 1 mm above base refused", !h.HasValue && err != null);
            h = RoomFinishMath.WallHeight(0, 0, null, 0, 5, 1, 10, out err);
            Check("height: fixed height clamped to 10 mm", h.HasValue && Math.Abs(h.Value - 10) < 1e-9);
            h = RoomFinishMath.WallHeight(0, 0, null, 0, null, 1, 10, out err);
            Check("height: neither top nor height refused", !h.HasValue && err != null);
        }

        private static void FinishValues()
        {
            Check("blank: empty", RoomFinishMath.IsBlankFinishValue(""));
            Check("blank: full-width space", RoomFinishMath.IsBlankFinishValue("　 "));
            Check("blank: dash", RoomFinishMath.IsBlankFinishValue(" - "));
            Check("blank: code is not blank", !RoomFinishMath.IsBlankFinishValue("F1"));
            Check("whitespace key", RoomFinishMath.WhitespaceKey(" F1 +　W2 ") == "F1+W2");
            var codes = RoomFinishMath.ParseCodes("F1+ F2　+ ");
            Check("parse codes", codes.SequenceEqual(new[] { "F1", "F2" }), string.Join(",", codes));
            Check("code diff", RoomFinishMath.CodeDiff("F1+F2", "F2+F3") == "-F1 +F3", RoomFinishMath.CodeDiff("F1+F2", "F2+F3"));
            Check("code diff: same set, other spacing", RoomFinishMath.CodeDiff("F1 + F2", "F2+F1") == "");
            Check("code diff: from blank", RoomFinishMath.CodeDiff("", "C3") == "+C3");
            Check("code diff: F1 does not match F11", RoomFinishMath.CodeDiff("F11", "F1") == "-F11 +F1");
        }

        private static void ColorGroups()
        {
            var values = new[] { "F1+W2", "F1 + W2", "F3", "", "-", "F1+W2", "　" };
            var g = RoomFinishMath.BuildColorGroups(values, "粉刷-", "樓板塗層", "byCode");
            Check("groups: blank and '-' excluded, whitespace variants merged", g.Count == 2, string.Join(" | ", g.Select(x => x.FilterName)));
            var merged = g.First(x => x.Key == "F1+W2");
            Check("groups: merged group keeps both raw spellings", merged.RawValues.Count == 2 && merged.RawValues.Contains("F1 + W2"));
            Check("groups: room count", merged.RoomCount == 3 && g.First(x => x.Key == "F3").RoomCount == 1);
            Check("groups: filter name <prefix><field>-<value>", merged.FilterName == "粉刷-樓板塗層-F1+W2", merged.FilterName);

            var again = RoomFinishMath.BuildColorGroups(values, "粉刷-", "樓板塗層", "byCode");
            Check("byCode: same colours on re-run", g.Zip(again, (a, b) => a.R == b.R && a.G == b.G && a.B == b.B).All(x => x));
            var alone = RoomFinishMath.BuildColorGroups(new[] { "F3" }, "粉刷-", "樓板塗層", "byCode")[0];
            var f3 = g.First(x => x.Key == "F3");
            Check("byCode: colour depends on the value only", alone.R == f3.R && alone.G == f3.G && alone.B == f3.B);
            Check("byCode: different values, different colours", !(merged.R == f3.R && merged.G == f3.G && merged.B == f3.B));

            var even = RoomFinishMath.BuildColorGroups(new[] { "A", "B", "C" }, "p-", "f", "even");
            Check("even: three distinct colours",
                even.Select(x => (x.R, x.G, x.B)).Distinct().Count() == 3);

            RoomFinishMath.HsvToRgb(0, 1, 1, out byte r, out byte gg, out byte b);
            Check("hsv: pure red", r == 255 && gg == 0 && b == 0);
            RoomFinishMath.HsvToRgb(120, 1, 1, out r, out gg, out b);
            Check("hsv: pure green", r == 0 && gg == 255 && b == 0);
        }

        private static void Names()
        {
            Check("sanitize: colon to full width", RoomFinishMath.SanitizeElementName("a:b[1]") == "a：b［1］");
            var g = RoomFinishMath.BuildColorGroups(new[] { "a:b", "a：b" }, "p-", "f", "byCode");
            Check("sanitize collision gets a numbered name",
                g.Count == 2 && g.Select(x => x.FilterName).Distinct().Count() == 2 && g.Any(x => x.FilterName.EndsWith(" (2)")),
                string.Join(" | ", g.Select(x => x.FilterName)));
            Check("identity: Number", RoomFinishMath.IsIdentityFieldName("Number"));
            Check("identity: 名稱", RoomFinishMath.IsIdentityFieldName("名稱"));
            Check("identity: level", RoomFinishMath.IsIdentityFieldName("level"));
            Check("identity: IFC GUID", RoomFinishMath.IsIdentityFieldName("IFC GUID"));
            Check("identity: IfcExportAs", RoomFinishMath.IsIdentityFieldName("IfcExportAs"));
            Check("identity: finish field allowed", !RoomFinishMath.IsIdentityFieldName("牆面塗層"));
            Check("identity: keyword allowed", !RoomFinishMath.IsIdentityFieldName("ceiling"));
        }
    }
}
