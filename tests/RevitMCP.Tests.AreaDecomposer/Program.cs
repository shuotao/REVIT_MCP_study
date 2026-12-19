using System;
using System.Collections.Generic;
using System.Linq;
using RevitMCP.Core;
using Piece = RevitMCP.Core.AreaDecomposer.Piece;

namespace RevitMCP.Tests.Decomposer
{
    /// <summary>
    /// Pure checks for the splitting, coverage and formula logic behind check_area_calculation.
    /// All shapes are synthetic. Reading Area boundaries from a live model is NOT covered here.
    /// Exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _checks, _failures;

        private static int Main()
        {
            PieceCounts();
            RotationAndMirror();
            Coverage();
            RandomRectilinear();
            RandomChamfered();
            SkewedShapes();
            Snapping();
            Rounding();
            Parsing();
            Strips();
            Trapezoids();
            Lengths();
            WritePlan();
            CutLines();
            Numbers();
            Arcs();
            Dimensions();
            LineChecks();
            LineFixes();
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} checks passed");
            return _failures == 0 ? 0 : 1;
        }

        private static void Check(string name, object expected, object actual)
        {
            _checks++;
            if (Equals(expected, actual)) return;
            _failures++;
            Console.WriteLine($"  FAIL {name}: expected {expected ?? "null"}, got {actual ?? "null"}");
        }

        private static List<double[]> L(params double[] xy) =>
            Enumerable.Range(0, xy.Length / 2).Select(i => new[] { xy[2 * i], xy[2 * i + 1] }).ToList();

        private static List<List<double[]>> Loops(params List<double[]>[] loops) => loops.ToList();

        private static AreaDecomposer.Decomposition Split(List<List<double[]>> loops, double snap = 1, string style = "fewest") =>
            AreaDecomposer.Decompose(loops, snap, style);

        private static string Shapes(AreaDecomposer.Decomposition d) =>
            d.Error ?? $"{d.Pieces.Count(p => p.Shape == "rectangle")}R{d.Pieces.Count(p => p.Shape == "triangle")}T";

        private static readonly List<double[]> LShape = L(0, 0, 6000, 0, 6000, 2000, 2500, 2000, 2500, 5000, 0, 5000);
        private static readonly List<double[]> Chamfered = L(0, 0, 8000, 0, 8000, 3400, 7400, 4000, 0, 4000);

        private static void PieceCounts()
        {
            Check("rectangle", "1R0T", Shapes(Split(Loops(L(0, 0, 3000, 0, 3000, 2000, 0, 2000)))));
            Check("rectangle with a split wall", "1R0T", Shapes(Split(Loops(L(0, 0, 1500, 0, 3000, 0, 3000, 2000, 0, 2000)))));
            Check("L", "2R0T", Shapes(Split(Loops(LShape))));
            Check("U", "3R0T", Shapes(Split(Loops(L(0, 0, 9000, 0, 9000, 5000, 6000, 5000, 6000, 2000, 3000, 2000, 3000, 5000, 0, 5000)))));
            // Four reflex corners on two shared cuts: 3 pieces. Cutting each corner separately gives 5.
            Check("plus", "3R0T", Shapes(Split(Loops(L(2000, 0, 4000, 0, 4000, 2000, 6000, 2000, 6000, 4000, 4000, 4000, 4000, 6000, 2000, 6000, 2000, 4000, 0, 4000, 0, 2000, 2000, 2000)))));
            // Notches facing each other across the body: one shared cut, 3 pieces.
            Check("H", "3R0T", Shapes(Split(Loops(L(0, 0, 2000, 0, 2000, 2000, 5000, 2000, 5000, 0, 7000, 0, 7000, 6000, 5000, 6000, 5000, 4000, 2000, 4000, 2000, 6000, 0, 6000)))));
            Check("ring", "4R0T", Shapes(Split(Loops(L(0, 0, 9000, 0, 9000, 9000, 0, 9000), L(3000, 3000, 6000, 3000, 6000, 6000, 3000, 6000)))));
            Check("right triangle", "0R1T", Shapes(Split(Loops(L(0, 0, 6000, 0, 0, 3000)))));
            Check("scalene triangle", "0R1T", Shapes(Split(Loops(L(0, 0, 6000, 0, 2000, 3000)))));
            Check("chamfered corner", "2R1T", Shapes(Split(Loops(Chamfered))));
            Check("trapezoid", "1R1T", Shapes(Split(Loops(L(0, 0, 6000, 0, 4000, 3000, 0, 3000)))));
            Check("degenerate", true, Split(Loops(L(0, 0, 1000, 0, 2000, 0))).Error != null);
        }

        private static void RotationAndMirror()
        {
            foreach (var shape in new[] { LShape, Chamfered })
            {
                string expected = Shapes(Split(Loops(shape)));
                string text = AreaDecomposer.BuildFormula(Split(Loops(shape)).Pieces, 3, 2).Text;
                foreach (double deg in new[] { 7.3, 30.0, 44.0, -20.0, 90.0 })
                {
                    double a = deg * Math.PI / 180;
                    var turned = shape.Select(p => new[]
                    {
                        5e6 + p[0] * Math.Cos(a) - p[1] * Math.Sin(a),
                        -3e6 + p[0] * Math.Sin(a) + p[1] * Math.Cos(a)
                    }).ToList();
                    var d = Split(Loops(turned));
                    Check($"rotated {deg}", expected, Shapes(d));
                    Check($"rotated {deg} maps back", true, AreaDecomposer.CheckCoverage(Loops(turned), d.Pieces).Ok);
                }
                var mirrored = Enumerable.Reverse(shape).Select(p => new[] { -p[0], p[1] }).ToList();
                Check("mirror gives the same total",
                    AreaDecomposer.BuildFormula(Split(Loops(shape)).Pieces, 3, 2).TotalM2,
                    AreaDecomposer.BuildFormula(Split(Loops(mirrored)).Pieces, 3, 2).TotalM2);
                for (int k = 1; k < shape.Count; k++)
                {
                    var shifted = shape.Skip(k).Concat(shape.Take(k)).ToList();
                    Check($"start vertex {k}", text, AreaDecomposer.BuildFormula(Split(Loops(shifted)).Pieces, 3, 2).Text);
                }
            }
        }

        private static Piece Rect(double x0, double y0, double x1, double y1) => new Piece
        {
            Shape = "rectangle",
            DimensionsMm = new[] { x1 - x0, y1 - y0 },
            Vertices = L(x0, y0, x1, y0, x1, y1, x0, y1)
        };

        private static void Coverage()
        {
            var square = Loops(L(0, 0, 2000, 0, 2000, 2000, 0, 2000));
            Func<Piece[], AreaDecomposer.CoverageCheck> run = p => AreaDecomposer.CheckCoverage(square, p.ToList());
            Check("exact cover", true, run(new[] { Rect(0, 0, 1000, 2000), Rect(1000, 0, 2000, 2000) }).Ok);
            Check("gap", false, run(new[] { Rect(0, 0, 1000, 2000), Rect(1001, 0, 2000, 2000) }).Ok);
            Check("overlap", false, run(new[] { Rect(0, 0, 1001, 2000), Rect(1000, 0, 2000, 2000) }).Ok);
            Check("outside", false, run(new[] { Rect(0, 0, 1000, 2000), Rect(1000, 0, 2001, 2000) }).Ok);
            // Same total area as the square: comparing sums alone would pass this.
            var cancelling = run(new[] { Rect(0, 0, 1000, 2000), Rect(500, 0, 1500, 2000) });
            Check("gap and overlap that cancel", false, cancelling.Ok);
            Check("cancelling sums match", true, Math.Abs(cancelling.PiecesAreaM2 - cancelling.PolygonAreaM2) < 1e-9);
            var ring = Loops(square[0], L(500, 500, 1500, 500, 1500, 1500, 500, 1500));
            Check("piece over a hole", false, AreaDecomposer.CheckCoverage(ring, new List<Piece> { Rect(0, 0, 2000, 2000) }).Ok);
            var wrong = Rect(0, 0, 2000, 2000);
            wrong.DimensionsMm = new[] { 2000.0, 1900.0 };
            Check("printed size differs from the shape", false, run(new[] { wrong }).Ok);
        }

        /// <summary>Random orthogonal outline with a stepped top and a stepped bottom; always a simple polygon.</summary>
        private static List<double[]> RandomOutline(Random r, int columns)
        {
            var top = new List<double[]>();
            var bottom = new List<double[]>();
            double x = 0;
            for (int i = 0; i < columns; i++)
            {
                double next = x + 300 + r.Next(0, 4000);
                double t = 5000 + r.Next(0, 6) * 700, b = -r.Next(0, 6) * 700;
                top.Add(new[] { x, t });
                top.Add(new[] { next, t });
                bottom.Add(new[] { x, b });
                bottom.Add(new[] { next, b });
                x = next;
            }
            top.Reverse();
            return bottom.Concat(top).ToList();
        }

        private static void RandomRectilinear()
        {
            var r = new Random(20261212);
            int worse = 0, failed = 0;
            for (int n = 0; n < 400; n++)
            {
                int columns = 1 + r.Next(8);
                var loops = Loops(RandomOutline(r, columns));
                bool hole = n % 3 == 0;
                if (hole) loops.Add(L(100, 1000, 200, 1000, 200, 2000, 100, 2000));
                var d = Split(loops);
                if (d.Error != null || !AreaDecomposer.CheckCoverage(loops, d.Pieces).Ok) { failed++; continue; }
                // One rectangle per column (plus three around the hole) always works, so the minimum cannot exceed it.
                if (d.Pieces.Count > columns + (hole ? 3 : 0)) worse++;
            }
            Check("random rectilinear: not covered", 0, failed);
            Check("random rectilinear: more pieces than one per column", 0, worse);
        }

        private static void RandomChamfered()
        {
            var r = new Random(7);
            int failed = 0;
            for (int n = 0; n < 300; n++)
            {
                var outline = RandomOutline(r, 1 + r.Next(5));
                double right = outline.Max(p => p[0]);
                int corner = outline.FindIndex(p => p[0] == right && p[1] >= 5000);
                double top = outline[corner][1], c = 50 + r.Next(0, 200);
                outline.RemoveAt(corner);
                outline.InsertRange(corner, new[] { new[] { right, top - c }, new[] { right - c, top } });
                var d = Split(Loops(outline));
                if (d.Error != null || !AreaDecomposer.CheckCoverage(Loops(outline), d.Pieces).Ok) failed++;
            }
            Check("random chamfered: not covered", 0, failed);
        }

        private static void SkewedShapes()
        {
            var shapes = new Dictionary<string, List<double[]>>
            {
                ["parallelogram"] = L(0, 0, 5000, 0, 6500, 3000, 1500, 3000),
                ["both sides sloped"] = L(0, 0, 6000, 0, 5000, 3000, 1500, 3000),
                ["skewed wing"] = L(0, 0, 8000, 0, 8000, 4000, 6000, 4000, 4700, 6500, 2300, 5200, 3000, 4000, 0, 4000),
                ["irregular quad"] = L(0, 0, 5000, 400, 4600, 3900, -300, 3000),
            };
            foreach (var kv in shapes)
            {
                var d = Split(Loops(kv.Value), 0);
                Check(kv.Key + " is split", null, d.Error);
                Check(kv.Key + " is covered", true, AreaDecomposer.CheckCoverage(Loops(kv.Value), d.Pieces).Ok);
            }
        }

        private static void Snapping()
        {
            // A 0.6 mm jog must not create a 0.6 mm sliver, and the shift has to be reported.
            var d = Split(Loops(L(0, 0, 6000, 0, 6000, 2000.6, 2500, 2000, 2500, 5000, 0, 5000)));
            Check("jog below tolerance", "2R0T", Shapes(d));
            Check("shift is reported", true, d.MaxSnapMm > 0.29 && d.MaxSnapMm < 0.31);
            Check("5 mm step is kept", "2R0T", Shapes(Split(Loops(L(0, 0, 6000, 0, 6000, 2000, 3000, 2000, 3000, 2005, 0, 2005)))));
        }

        private static void Rounding()
        {
            Check("length rounds half up", 1.235m, AreaDecomposer.RoundLengthM(1234.5, 3));
            Check("floating noise below half", 1.235m, AreaDecomposer.RoundLengthM(1234.49999999, 3));
            Check("real value below half", 1.234m, AreaDecomposer.RoundLengthM(1234.49, 3));
            // 1.5 x 0.67 = 1.005: binary doubles round this to 1.00.
            Check("product rounds half up", 1.01m, AreaDecomposer.BuildFormula(new[] { Rect(0, 0, 1500, 670) }, 3, 2).TotalM2);
            // Each 0.335 x 0.335 = 0.112225 prints 0.11; summing raw values first would print 0.34.
            var three = AreaDecomposer.BuildFormula(Enumerable.Range(0, 3).Select(i => Rect(0, 0, 335, 335)), 3, 2);
            Check("terms are rounded before summing", 0.33m, three.TotalM2);
            Check("text", "(0.335×0.335)+(0.335×0.335)+(0.335×0.335)=0.33", three.Text);
            var tri = new Piece { Shape = "triangle", DimensionsMm = new[] { 600.0, 600.0 }, Vertices = L(0, 0, 600, 0, 0, 600) };
            Check("triangle text", "((0.6×0.6)÷2)=0.18", AreaDecomposer.BuildFormula(new[] { tri }, 3, 2).Text);
        }

        private static string Text(List<double[]> loop, string style) =>
            AreaDecomposer.BuildFormula(Split(Loops(loop), 1, style).Pieces, 3, 2).Text;

        private static void Strips()
        {
            // Top strip, main body, bottom strip, listed from the top down.
            var body = L(0, 0, 4000, 0, 4000, -300, 10000, -300, 10000, 7000, 5500, 7000, 5500, 5000, 0, 5000);
            Check("horizontal strips", "(4.5×2)+(10×5)+(6×0.3)=60.80", Text(body, "horizontal"));
            Check("chamfer stays inside its strip", "(7.4×0.6)+((0.6×0.6)÷2)+(8×3.4)=31.82", Text(Chamfered, "horizontal"));
            Check("vertical strips of an L", "(2.5×5)+(3.5×2)=19.50", Text(LShape, "vertical"));
            Check("default is horizontal", Text(body, "horizontal"), AreaDecomposer.BuildFormula(AreaDecomposer.Decompose(Loops(body), 1).Pieces, 3, 2).Text);

            var r = new Random(99);
            int failed = 0, sliced = 0;
            for (int n = 0; n < 300; n++)
            {
                var outline = RandomOutline(r, 1 + r.Next(6));
                foreach (string style in new[] { "horizontal", "vertical" })
                {
                    var d = Split(Loops(outline), 1, style);
                    if (d.Error != null || !AreaDecomposer.CheckCoverage(Loops(outline), d.Pieces).Ok) { failed++; continue; }
                    // In a strip layout no cut may run across the strip direction inside the shape:
                    // two pieces never share a full edge perpendicular to the strips.
                    int axis = style == "horizontal" ? 0 : 1;
                    for (int i = 0; i < d.Pieces.Count; i++)
                        for (int j = 0; j < d.Pieces.Count; j++)
                        {
                            if (i == j) continue;
                            double end = d.Pieces[i].Vertices.Max(v => v[axis]), begin = d.Pieces[j].Vertices.Min(v => v[axis]);
                            double low = Math.Max(d.Pieces[i].Vertices.Min(v => v[1 - axis]), d.Pieces[j].Vertices.Min(v => v[1 - axis]));
                            double high = Math.Min(d.Pieces[i].Vertices.Max(v => v[1 - axis]), d.Pieces[j].Vertices.Max(v => v[1 - axis]));
                            if (Math.Abs(end - begin) < 1e-6 && high - low > 1e-6) sliced++;
                        }
                }
            }
            Check("random strips: not covered", 0, failed);
            Check("random strips: cut across the strip", 0, sliced);
        }

        private static void Trapezoids()
        {
            // Upper base first, then lower base, then height
            Check("trapezoid", "((4+6)×3÷2)=15.00", Text(L(0, 0, 6000, 0, 4000, 3000, 0, 3000), "trapezoid"));
            Check("trapezoid upside down", "((6+4)×3÷2)=15.00", Text(L(0, 0, 4000, 0, 6000, 3000, 0, 3000), "trapezoid"));
            Check("both sides sloped", "((3.5+6)×3÷2)=14.25", Text(L(0, 0, 6000, 0, 5000, 3000, 1500, 3000), "trapezoid"));
            Check("parallelogram", "((5+5)×3÷2)=15.00", Text(L(0, 0, 5000, 0, 6500, 3000, 1500, 3000), "trapezoid"));
            Check("chamfer", "((7.4+8)×0.6÷2)+(8×3.4)=31.82", Text(Chamfered, "trapezoid"));
            Check("rectangles are untouched", Text(LShape, "horizontal"), Text(LShape, "trapezoid"));
            Check("triangle stays a triangle", "((3×6)÷2)=9.00", Text(L(0, 0, 6000, 0, 0, 3000), "trapezoid"));
            Check("default still splits", "1R1T", Shapes(Split(Loops(L(0, 0, 6000, 0, 4000, 3000, 0, 3000)), 1, "horizontal")));

            // A wall 10 mm out of line no longer leaves a sliver, but must still be reported
            Func<List<double[]>, string> narrowest = l => $"{AreaDecomposer.NarrowestMm(Split(Loops(l), 1, "trapezoid").Pieces):F1}";
            Check("crooked wall", "10.0", narrowest(L(0, 0, 5000, 0, 5010, 3000, 0, 3000)));
            Check("crooked wall, both styles agree", "10.0", $"{AreaDecomposer.NarrowestMm(Split(Loops(L(0, 0, 5000, 0, 5010, 3000, 0, 3000)), 1, "horizontal").Pieces):F1}");
            Check("true slope is not narrow", "2000.0", narrowest(L(0, 0, 6000, 0, 4000, 3000, 0, 3000)));

            var pieces = Split(Loops(Chamfered), 1, "trapezoid").Pieces;
            Check("only the strip line is drawn", "0,3400>8000,3400", Describe(Cuts(Loops(Chamfered), "trapezoid")));
            var formula = AreaDecomposer.BuildFormula(pieces, 3, 2);
            var parsed = AreaDecomposer.ParseFormula(formula.Text, 3, 2);
            Check("round trip", formula.TotalM2, parsed.RecomputedTotalM2);
            Check("round trip allowance", formula.RoundingAllowanceM2, parsed.RoundingAllowanceM2);
            Check("bases may swap", true, AreaDecomposer.SameTerms("((2+3)×4÷2)=10.00", "((3+2)×4÷2)=10.00", 3, 2));
            Check("height may not", false, AreaDecomposer.SameTerms("((2+3)×4÷2)=10.00", "((2+4)×3÷2)=10.00", 3, 2));

            // Random sloped outlines, some turned and some with a hole: covered, in balance, never more pieces, no strip left split
            var r = new Random(41);
            int failed = 0, off = 0, more = 0, split = 0, before = 0, after = 0;
            for (int n = 0; n < 500; n++)
            {
                int k = 2 + r.Next(5);
                var upper = Enumerable.Range(0, k).Select(i => new[] { i * 2000.0 + r.Next(1500), 6000.0 + r.Next(4000) }).ToList();
                var lower = Enumerable.Range(0, k).Select(i => new[] { i * 2000.0 + r.Next(1500), 1.0 * r.Next(3000) }).ToList();
                var loops = Loops(lower.Concat(Enumerable.Reverse(upper)).ToList());
                if (n % 4 == 0 && k > 3) loops.Add(L(4000, 4000, 4500, 4000, 4700, 4800, 4000, 4800));
                double a = n % 2 == 0 ? 0 : r.NextDouble() * Math.PI;
                loops = loops.Select(l => l.Select(p => new[] { p[0] * Math.Cos(a) - p[1] * Math.Sin(a) + 1e6, p[0] * Math.Sin(a) + p[1] * Math.Cos(a) - 2e6 }).ToList()).ToList();
                var d = Split(loops, 0, "trapezoid");
                var old = Split(loops, 0, "horizontal");
                if (d.Error != null || !AreaDecomposer.CheckCoverage(loops, d.Pieces).Ok) { failed++; continue; }
                var f = AreaDecomposer.BuildFormula(d.Pieces, 3, 2);
                if (Math.Abs((double)f.TotalM2 - AreaDecomposer.NetAreaM2(loops)) > (double)f.RoundingAllowanceM2 + 1e-6) off++;
                if (old.Error == null && d.Pieces.Count > old.Pieces.Count) more++;
                before += old.Pieces.Count;
                after += d.Pieces.Count;
                // Every cut must run along the strips
                double t = d.RotationDeg * Math.PI / 180;
                if (AreaPieceLayout.CutLines(loops, d.Pieces, 1.5).Any(c =>
                    Math.Abs((c.End[0] - c.Start[0]) * -Math.Sin(t) + (c.End[1] - c.Start[1]) * Math.Cos(t)) > 3)) split++;
            }
            Console.WriteLine($"[trapezoids] 500 random shapes: {before} pieces split, {after} kept whole");
            Check("random: not covered", 0, failed);
            Check("random: formula off", 0, off);
            Check("random: more pieces than before", 0, more);
            Check("random: cuts across a strip", 0, split);
        }

        private static void Lengths()
        {
            Func<List<double[]>, string, string> missing = (loop, text) => string.Join(",",
                AreaDecomposer.UnmeasurableLengths(AreaDecomposer.ParseFormula(text, 3, 2).LengthsM, AreaDecomposer.MeasurableLengths(Loops(loop)), 3));
            foreach (var loop in new[] { LShape, Chamfered })
                foreach (string style in new[] { "horizontal", "vertical", "fewest" })
                    Check($"own lengths are measurable ({style})", "", missing(loop, Text(loop, style)));
            // A strip 20 mm too long: 5.98 x 0.1 and 6 x 0.1 both print 0.60, so only the length check sees it.
            var strip = L(0, 0, 6000, 0, 6000, 100, 9000, 100, 9000, 3000, 0, 3000);
            Check("total hides a wrong length", 26.70m, AreaDecomposer.ParseFormula("(9×2.9)+(5.98×0.1)=26.70", 3, 2).RecomputedTotalM2);
            Check("wrong length is found", "5.98", missing(strip, "(9×2.9)+(5.98×0.1)=26.70"));
            Check("rounded length is accepted", "", missing(L(0, 0, 1234.5, 0, 1234.5, 2000, 0, 2000), "(1.235×2)=2.47"));
        }

        private static void WritePlan()
        {
            foreach (string status in new[] { "stale", "lengths-changed", "inconsistent", "empty" })
                Check($"{status} is rewritten", "write", AreaFormulaPlan.Decide(status, false, false));
            Check("current is left alone", "keep", AreaFormulaPlan.Decide("current", false, true));
            foreach (string status in new[] { "unparsable", "conflicting" })
            {
                Check($"{status} is not overwritten silently", "needs-confirmation", AreaFormulaPlan.Decide(status, false, false));
                Check($"{status} can be confirmed", "write", AreaFormulaPlan.Decide(status, false, true));
            }
            foreach (string status in new[] { "unverified", "some-future-status", null })
                Check($"{status ?? "null"} is blocked", "blocked", AreaFormulaPlan.Decide(status, false, true));
            foreach (string status in new[] { "stale", "current", "unparsable" })
                Check($"a block reason wins over {status}", "blocked", AreaFormulaPlan.Decide(status, true, true));

            Check("total after piece numbers", 12.34m, AreaFormulaPlan.StatedTotal("(9)+(11)=12.34"));
            Check("trailing zeros compare equal", true, AreaFormulaPlan.StatedTotal("(1)=106.00") == 106m);
            foreach (string text in new[] { null, "", "(9)+(11)", "=12.3 m2", "12.34" })
                Check($"no total in '{text}'", null, AreaFormulaPlan.StatedTotal(text));

            string id = AreaFormulaPlan.Id(new[] { "a", "old", "new" });
            Check("plan id is stable", id, AreaFormulaPlan.Id(new[] { "a", "old", "new" }));
            Check("plan id sees a changed old value", false, id == AreaFormulaPlan.Id(new[] { "a", "old2", "new" }));
            Check("plan id keeps fields apart", false, AreaFormulaPlan.Id(new[] { "ab", "c" }) == AreaFormulaPlan.Id(new[] { "a", "bc" }));
        }

        private static List<AreaPieceLayout.Segment> Cuts(List<List<double[]>> loops, string style = "horizontal") =>
            AreaPieceLayout.CutLines(loops, Split(loops, 1, style).Pieces, 1.5);

        private static string Describe(IEnumerable<AreaPieceLayout.Segment> lines) => string.Join(" ", lines
            .Select(l => l.Start[0] + l.Start[1] * 1e-3 <= l.End[0] + l.End[1] * 1e-3 ? (l.Start, l.End) : (l.End, l.Start))
            .Select(l => FormattableString.Invariant($"{l.Item1[0]:F0},{l.Item1[1]:F0}>{l.Item2[0]:F0},{l.Item2[1]:F0}")).OrderBy(s => s));

        private static void CutLines()
        {
            Check("rectangle needs no cut", "", Describe(Cuts(Loops(L(0, 0, 3000, 0, 3000, 2000, 0, 2000)))));
            Check("L shape, horizontal", "0,2000>2500,2000", Describe(Cuts(Loops(LShape))));
            Check("L shape, vertical", "2500,0>2500,2000", Describe(Cuts(Loops(LShape), "vertical")));
            Check("chamfer: one line per cut", "0,3400>8000,3400 7400,3400>7400,4000", Describe(Cuts(Loops(Chamfered))));
            // Two strips share only part of their edge; the part on the boundary must not be drawn.
            Check("offset strips", "1000,1000>3000,1000",
                Describe(Cuts(Loops(L(0, 0, 3000, 0, 3000, 1000, 5000, 1000, 5000, 2000, 1000, 2000, 1000, 1000, 0, 1000)))));
            Check("hole: cut lines stop at the hole", "0,1000>1000,1000 0,2000>1000,2000 2000,1000>3000,1000 2000,2000>3000,2000",
                Describe(Cuts(Loops(L(0, 0, 3000, 0, 3000, 3000, 0, 3000), L(1000, 1000, 1000, 2000, 2000, 2000, 2000, 1000)))));

            // Twice the cut length + the perimeter must equal the pieces' perimeters: nothing missing, nothing doubled.
            var random = new Random(7);
            int bad = 0;
            for (int i = 0; i < 300; i++)
            {
                var loop = new List<double[]> { new[] { 0.0, 0.0 } };
                double x = 0, top = 0;
                var heights = new List<double>();
                int n = random.Next(1, 7);
                for (int k = 0; k < n; k++) { double h = 500 + 10 * random.Next(1, 400); if (h == top) h += 10; heights.Add(h); top = h; }
                var upper = new List<double[]>();
                foreach (double h in heights) { double w = 200 + 10 * random.Next(1, 300); upper.Add(new[] { x, h }); upper.Add(new[] { x + w, h }); x += w; }
                loop.Add(new[] { x, 0.0 });
                loop.AddRange(Enumerable.Reverse(upper));
                double angle = i % 3 == 0 ? 0.3 : 0;
                loop = loop.Select(p => new[] { p[0] * Math.Cos(angle) - p[1] * Math.Sin(angle), p[0] * Math.Sin(angle) + p[1] * Math.Cos(angle) }).ToList();
                var split = Split(Loops(loop), 1, "horizontal");
                Func<List<double[]>, double> around = v => v.Select((p, k) => Dist(p, v[(k + 1) % v.Count])).Sum();
                double cuts = AreaPieceLayout.CutLines(Loops(loop), split.Pieces, 1.5).Sum(l => Dist(l.Start, l.End));
                if (Math.Abs(split.Pieces.Sum(p => around(p.Vertices)) - around(loop) - 2 * cuts) > 1) bad++;
            }
            Check("random: cut length adds up", 0, bad);

            var lines = Cuts(Loops(Chamfered));
            var reversed = lines.AsEnumerable().Reverse().Select(l => new AreaPieceLayout.Segment { Start = l.End, End = l.Start }).ToList();
            Check("same lines, other order and direction", true, AreaPieceLayout.SameLines(lines, reversed, 1));
            Check("a missing line is noticed", false, AreaPieceLayout.SameLines(lines, reversed.Skip(1).ToList(), 1));
            reversed[0].End = new[] { reversed[0].End[0] + 5, reversed[0].End[1] };
            Check("a moved line is noticed", false, AreaPieceLayout.SameLines(lines, reversed, 1));
        }

        private static double Dist(double[] a, double[] b) => Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2));

        private static void Numbers()
        {
            Check("number formula", "(1)+(2)+(3)=106.00", AreaPieceLayout.NumberFormula(new[] { new Piece(), new Piece(), new Piece() }, null, "(5×2)+(3×1)+(2×1)=106.00"));
            foreach (string text in new[] { null, " ", "(9)+(11)=12.34", AreaPieceLayout.NumberFormula(new[] { new Piece() }, null, "(2×3)=6.00"), "(1)+(2)-(3)=8.00", "(1)+(D)-(C)=8.00", "(AA)+(B)=8.00" })
                Check($"'{text}' may be replaced", true, AreaPieceLayout.IsNumberFormula(text));
            foreach (string text in new[] { "see A-101", "(9)+(11)", "(2×3)=6.00", "(NOTE)=6.00", "(a)=6.00" })
                Check($"'{text}' is not ours", false, AreaPieceLayout.IsNumberFormula(text));

            Func<string, string, bool> same = (a, b) => AreaDecomposer.SameTerms(a, b, 3, 2);
            Check("swapped factors are the same term", true, same("(1.235×0.875)=1.08", "(0.875×1.235)=1.08"));
            Check("trailing zero is the same length", true, same("(2.50×2)=5.00", "(2.5×2)=5"));
            Check("another order is not the same", false, same("(2×3)+(1×1)=7.00", "(1×1)+(2×3)=7.00"));
            Check("rectangle is not a triangle", false, same("(2×3)=6.00", "((2×3)÷2)=6.00"));
            Check("blank never matches", false, same("", ""));

            // 編號位置：文字框 400×250
            Func<AreaDecomposer.Piece, AreaPieceLayout.LabelRequest> ask = p => new AreaPieceLayout.LabelRequest { Piece = p, Width = 400, Height = 250, Shoulder = 300 };
            Func<List<double[]>, bool, AreaPieceLayout.Zone> zone = (l, roomy) => new AreaPieceLayout.Zone { Loop = l, Roomy = roomy };
            Func<List<double[]>, List<AreaPieceLayout.Segment>> border = l =>
                l.Select((p, i) => new AreaPieceLayout.Segment { Start = p, End = l[(i + 1) % l.Count] }).ToList();
            Func<AreaPieceLayout.Box, List<double[]>, bool> touches = (b, l) =>
                b.Overlaps(new AreaPieceLayout.Box { X0 = l.Min(p => p[0]), Y0 = l.Min(p => p[1]), X1 = l.Max(p => p[0]), Y1 = l.Max(p => p[1]) });
            Func<AreaPieceLayout.LabelRequest[], List<AreaPieceLayout.Box>, List<AreaPieceLayout.Box>, AreaPieceLayout.Zone[], AreaPieceLayout.Label[]> place =
                (requests, texts, numbers, zones) =>
                {
                    AreaPieceLayout.PlaceAll(requests.ToList(), texts, numbers, zones.SelectMany(z => border(z.Loop)).ToList(), zones.ToList());
                    return requests.Select(r => r.Result).ToArray();
                };
            var none = new List<AreaPieceLayout.Box>();

            var wide = Split(Loops(L(0, 0, 8000, 0, 8000, 3000, 0, 3000))).Pieces[0];
            var numbered = new List<AreaPieceLayout.Box>();
            var label = place(new[] { ask(wide) }, none, numbered, new[] { zone(wide.Vertices, true) })[0];
            Check("free piece: centred", "4000,1500", $"{label.Center[0]:F0},{label.Center[1]:F0}");
            Check("no leader inside", true, label.LeaderTo == null && !label.Crowded);
            Check("label becomes an obstacle", 1, numbered.Count);
            label = place(new[] { ask(wide) }, none, numbered, new[] { zone(wide.Vertices, true) })[0];
            Check("second label avoids the first", false, numbered[0].Overlaps(label.Box));

            var strip = Split(Loops(L(0, 0, 8000, 0, 8000, 40, 0, 40))).Pieces[0];
            label = place(new[] { ask(strip) }, none, new List<AreaPieceLayout.Box>(), new[] { zone(strip.Vertices, false) })[0];
            Check("narrow piece gets a leader", "4000,20", $"{label.LeaderTo?[0]:F0},{label.LeaderTo?[1]:F0}");
            Check("narrow label clears the strip", false, touches(label.Box, strip.Vertices));
            Func<AreaPieceLayout.Label, bool> bent = l => Math.Abs(Math.Abs(l.Elbow[0] - l.LeaderTo[0]) - Math.Abs(l.Elbow[1] - l.LeaderTo[1])) < 1e-6
                && l.Elbow[1] != l.LeaderTo[1] && l.Elbow[1] == l.Center[1]
                && (l.Elbow[0] - l.LeaderTo[0]) * (l.Center[0] - l.Elbow[0]) > 0
                && Math.Abs(l.Center[0] - l.Elbow[0]) >= 200 + 300 - 1e-6;
            Check("leader is a 45 degree slope plus a level run", true, bent(label));

            // 上下都是大塊、成本相同：放進自己的 Area，不放進別人的
            Func<string, AreaPieceLayout.Label> between = above =>
            {
                AreaPieceLayout.LabelRequest r = ask(strip);
                r.Owner = "mine";
                var zones = new[] { zone(strip.Vertices, false), zone(L(-20000, 40, 28000, 40, 28000, 20000, -20000, 20000), true), zone(L(-20000, -20000, 28000, -20000, 28000, 0, -20000, 0), true) };
                zones[0].Owner = "mine";
                zones[1].Owner = above;
                zones[2].Owner = above == "mine" ? "other" : "mine";
                return place(new[] { r }, none, new List<AreaPieceLayout.Box>(), zones)[0];
            };
            Check("leader prefers its own area (below)", true, between("other").Center[1] < 0);
            Check("leader prefers its own area (above)", true, between("mine").Center[1] > 40);
            // 上方不遠處有別的 Area 的同一個號碼：換到另一側；號碼不同就不必
            Func<string, AreaPieceLayout.Label> beside = text =>
            {
                AreaPieceLayout.LabelRequest r = ask(strip), o = ask(Split(Loops(L(0, 900, 8000, 900, 8000, 1500, 0, 1500))).Pieces[0]);
                r.Owner = "mine"; r.Text = "(1)";
                o.Owner = "other"; o.Text = text;
                return place(new[] { r, o }, none, new List<AreaPieceLayout.Box>(), new[] { zone(strip.Vertices, false), zone(o.Piece.Vertices, false) })[0];
            };
            Check("same number next door: goes to the other side", true, beside("(1)").Center[1] < 0);
            Check("different number next door: no detour", true, beside("(2)").Center[1] > 40);
            // 引線不貼著編號邊緣畫過去
            var pass = new AreaPieceLayout.Box { X0 = 4300, Y0 = 290, X1 = 4500, Y1 = 500 };
            label = place(new[] { ask(strip) }, none, new List<AreaPieceLayout.Box> { pass }, new[] { zone(strip.Vertices, false) })[0];
            var run = new[] { new AreaPieceLayout.Segment { Start = label.LeaderTo, End = label.Elbow }, new AreaPieceLayout.Segment { Start = label.Elbow, End = label.Center } };
            Check("leader keeps clear of a number", true, border(L(4300, 290, 4500, 290, 4500, 500, 4300, 500)).All(e => run.All(s => AreaPieceLayout.Gap(s, e) >= 75 - 1e-6)));

            var small = Split(Loops(L(0, 0, 1400, 0, 1400, 1000, 0, 1000))).Pieces[0];
            var tag = new AreaPieceLayout.Box { X0 = -200, Y0 = -100, X1 = 1600, Y1 = 1100 };
            label = place(new[] { ask(small) }, new List<AreaPieceLayout.Box> { tag }, new List<AreaPieceLayout.Box>(), new[] { zone(small.Vertices, false) })[0];
            Check("piece covered by a tag: number moves out", true, label.LeaderTo != null && !tag.Overlaps(label.Box));
            var partTag = new AreaPieceLayout.Box { X0 = -200, Y0 = 400, X1 = 1600, Y1 = 1100 };
            label = place(new[] { ask(small) }, new List<AreaPieceLayout.Box> { partTag }, new List<AreaPieceLayout.Box>(), new[] { zone(small.Vertices, false) })[0];
            Check("room left beside the tag: stays inside", true, label.LeaderTo == null && !partTag.Overlaps(label.Box));

            // 被標籤蓋滿的小塊，三面緊鄰別的小塊，只有下方是空白
            var ring = new[] { L(-1400, 0, 0, 0, 0, 1000, -1400, 1000), L(1400, 0, 2800, 0, 2800, 1000, 1400, 1000), L(-1400, 1000, 2800, 1000, 2800, 2000, -1400, 2000) };
            var innerTag = new AreaPieceLayout.Box { X0 = 50, Y0 = 50, X1 = 1350, Y1 = 950 };
            var tight = new[] { zone(small.Vertices, false) }.Concat(ring.Select(l => zone(l, false))).ToArray();
            var asks = new[] { small }.Concat(ring.Select(l => Split(Loops(l)).Pieces[0])).Select(ask).ToArray();
            AreaPieceLayout.Label[] placed = place(asks, new List<AreaPieceLayout.Box> { innerTag }, new List<AreaPieceLayout.Box>(), tight);
            Check("leader number never lands in a neighbouring small piece", false, tight.Any(z => touches(placed[0].Box, z.Loop)));
            Check("neighbours keep their numbers inside", true, placed.Skip(1).All(l => l.LeaderTo == null));
            // 左右換成大塊：可以進去，但要離那塊自己的編號夠遠
            var roomyLoop = L(1400, -9000, 11400, -9000, 11400, 9000, 1400, 9000);
            var blockLeft = L(-20000, -20000, 0, -20000, 0, 20000, -20000, 20000);
            var blockTop = L(0, 1000, 1400, 1000, 1400, 20000, 0, 20000);
            var blockBottom = L(0, -20000, 1400, -20000, 1400, 0, 0, 0);
            var enclosed = new[] { zone(small.Vertices, false), zone(roomyLoop, true), zone(blockLeft, false), zone(blockTop, false), zone(blockBottom, false) };
            var own = new AreaPieceLayout.Box { X0 = 1900, Y0 = 400, X1 = 2300, Y1 = 650 };
            label = place(new[] { ask(small) }, new List<AreaPieceLayout.Box> { innerTag }, new List<AreaPieceLayout.Box> { own }, enclosed)[0];
            Check("roomy piece is allowed", true, label.LeaderTo != null && touches(label.Box, roomyLoop));
            Check("but well away from its own number", false, own.Overlaps(AreaPieceLayout.Box.Around(label.Center[0], label.Center[1], 400 + 4 * 250, 250 + 3 * 250)));
            label = place(new[] { ask(small) }, new List<AreaPieceLayout.Box> { innerTag }, new List<AreaPieceLayout.Box>(), new[] { zone(L(-20000, -20000, 20000, -20000, 20000, 20000, -20000, 20000), false) })[0];
            Check("nowhere safe: stays on its own piece and says so", true, label.Crowded && label.LeaderTo == null && touches(label.Box, small.Vertices));
            // 兩個相鄰小塊都要拉引線：編號不重疊、引線不交叉
            var twin = Split(Loops(L(1400, 0, 2800, 0, 2800, 1000, 1400, 1000))).Pieces[0];
            var bothTag = new AreaPieceLayout.Box { X0 = 50, Y0 = 50, X1 = 2750, Y1 = 950 };
            placed = place(new[] { ask(small), ask(twin) }, new List<AreaPieceLayout.Box> { bothTag }, new List<AreaPieceLayout.Box>(),
                new[] { zone(small.Vertices, false), zone(twin.Vertices, false) });
            Check("two leaders: both 45 degrees plus level", true, placed.All(bent));
            Check("two leaders: numbers apart", true, placed.All(l => l.LeaderTo != null) && !placed[0].Box.Overlaps(placed[1].Box));

            // 同一個方格的兩個三角形：45° 斜線容易剛好壓過另一條的端點
            var pair = new[] { L(0, 0, 600, 600, 0, 600), L(0, 0, 600, 0, 600, 600) }.Select(l => Split(Loops(l)).Pieces[0]).ToArray();
            placed = place(pair.Select(ask).ToArray(), none, new List<AreaPieceLayout.Box>(), pair.Select(p => zone(p.Vertices, false)).ToArray());
            Func<AreaPieceLayout.Label, AreaPieceLayout.Segment[]> path = l => new[]
            {
                new AreaPieceLayout.Segment { Start = l.LeaderTo, End = l.Elbow }, new AreaPieceLayout.Segment { Start = l.Elbow, End = l.Center }
            };
            Check("twin triangles: leaders keep apart", true, placed.All(bent) && path(placed[0]).All(a => path(placed[1]).All(b => AreaPieceLayout.Gap(a, b) >= 125 - 1e-6)));

            var corner = Split(Loops(L(0, 0, 600, 0, 0, 600))).Pieces[0];
            label = place(new[] { new AreaPieceLayout.LabelRequest { Piece = corner, Width = 150, Height = 100 } }, none, new List<AreaPieceLayout.Box>(), new[] { zone(corner.Vertices, false) })[0];
            Check("small triangle fits its centre", true, label.LeaderTo == null);
            label = place(new[] { ask(corner) }, none, new List<AreaPieceLayout.Box>(), new[] { zone(corner.Vertices, false) })[0];
            Check("triangle leader points at the centroid", "200,200", $"{label.LeaderTo?[0]:F0},{label.LeaderTo?[1]:F0}");

            var a1 = Split(Loops(LShape)).Pieces;
            var moved = Split(Loops(LShape.Select(p => new[] { p[0] + 2, p[1] }).ToList())).Pieces;
            Func<List<Piece>, int, string> print = (p, first) => AreaPieceLayout.Fingerprint(p, first, AreaPieceLayout.Names(p, first, null));
            Check("fingerprint is stable", print(a1, 1), print(Split(Loops(LShape)).Pieces, 1));
            Check("fingerprint sees a 2 mm move", false, print(a1, 1) == print(moved, 1));
            Check("fingerprint sees another start number", false, print(a1, 1) == print(a1, 2));
        }

        /// <summary>Path notation: x, y, sweepDeg of the edge that leaves this point (0 = straight, positive = counter-clockwise).</summary>
        private static List<AreaDecomposer.Edge> Path(params double[] v)
        {
            int n = v.Length / 3;
            return Enumerable.Range(0, n).Select(i =>
            {
                double[] a = { v[3 * i], v[3 * i + 1] }, b = { v[3 * ((i + 1) % n)], v[3 * ((i + 1) % n) + 1] };
                double sweep = v[3 * i + 2] * Math.PI / 180;
                var edge = new AreaDecomposer.Edge { Start = a, End = b };
                if (sweep == 0) return edge;
                // centre = midpoint + left normal * (chord / 2) / tan(sweep / 2)
                double k = 0.5 / Math.Tan(sweep / 2);
                edge.Center = new[] { (a[0] + b[0]) / 2 - (b[1] - a[1]) * k, (a[1] + b[1]) / 2 + (b[0] - a[0]) * k };
                edge.Sweep = sweep;
                return edge;
            }).ToList();
        }

        private static AreaDecomposer.Boundary B(params List<AreaDecomposer.Edge>[] loops) =>
            new AreaDecomposer.Boundary { Loops = loops.ToList() }.Normalized();

        /// <summary>Area by fine polylines. Shares no formula with the code under test.</summary>
        private static double Polyline(AreaDecomposer.Boundary b)
        {
            var areas = b.Loops.Select(l =>
            {
                var pts = l.SelectMany(e => e.IsArc ? Enumerable.Range(0, 4000).Select(i => e.At(i / 4000.0)) : new[] { e.Start }).ToList();
                return Math.Abs(pts.Select((p, i) => p[0] * pts[(i + 1) % pts.Count][1] - pts[(i + 1) % pts.Count][0] * p[1]).Sum()) / 2e6;
            }).OrderByDescending(a => a).ToList();
            return areas[0] - areas.Skip(1).Sum();
        }

        private static AreaDecomposer.Decomposition Arc(string name, AreaDecomposer.Boundary b, string expectedFormula = null)
        {
            var split = AreaDecomposer.Decompose(b, 1);
            Check(name + ": no error", null, split.Error);
            if (split.Error != null) return split;
            double truth = Polyline(b);
            Check(name + ": exact boundary area", true, Math.Abs(b.NetAreaM2 - truth) < 1e-3);
            var formula = AreaDecomposer.BuildFormula(split.Pieces, 3, 2);
            Check(name + ": formula within rounding", true, Math.Abs((double)formula.TotalM2 - truth) <= (double)formula.RoundingAllowanceM2 + 1e-3);
            var parsed = AreaDecomposer.ParseFormula(formula.Text, 3, 2);
            Check(name + ": round trip", formula.TotalM2, parsed.RecomputedTotalM2);
            Check(name + ": round trip allowance", formula.RoundingAllowanceM2, parsed.RoundingAllowanceM2);
            Check(name + ": terms", split.Pieces.Count, parsed.TermCount);
            if (expectedFormula != null) Check(name + ": formula", expectedFormula, formula.Text);
            return split;
        }

        private static void Arcs()
        {
            const double bow = 73.73979529168804; // chord 6 m, rise 1 m, radius 5 m
            var bulge = B(Path(0, 0, 0, 6000, 0, 0, 6000, 4000, bow, 0, 4000, 0));
            var split = Arc("bulge", bulge, "(6×4)+((asin(6÷(5×2))×5²)-(6×(5-1)÷2))=28.09");
            Check("bulge: only the chord is drawn", "1:6000", string.Join(",", new[] { AreaPieceLayout.CutLines(bulge, split.Pieces, 1.5) }
                .Select(c => $"{c.Count}:{c.Sum(l => Dist(l.Start, l.End)):F0}")));
            Arc("bulge read clockwise", B(Path(0, 4000, -bow, 6000, 4000, 0, 6000, 0, 0, 0, 0, 0)), "(6×4)+((asin(6÷(5×2))×5²)-(6×(5-1)÷2))=28.09");
            split = Arc("notch", B(Path(0, 0, 0, 6000, 0, 0, 6000, 4000, -bow, 0, 4000, 0)), "(6×4)-((asin(6÷(5×2))×5²)-(6×(5-1)÷2))=19.91");
            Check("notch: number formula", "(1)-(A)=19.91", AreaPieceLayout.NumberFormula(split.Pieces, AreaPieceLayout.SegmentLetters(split.Pieces, 3), AreaDecomposer.BuildFormula(split.Pieces, 3, 2).Text));
            Arc("half round end", B(Path(0, 0, 0, 6000, 0, 180, 6000, 4000, 0, 0, 4000, 0)), "(6×4)+(π×2²÷2)=30.28");
            Arc("more than a half circle", B(Path(0, 0, 0, 2000, 0, 270, 0, 0, 0).Take(2).ToList()));
            Arc("circle", B(Path(0, 0, 180, 4000, 0, 180)), "(π×2²÷2)+(π×2²÷2)=12.56");
            var full = new AreaDecomposer.Edge { Start = new[] { 4000.0, 0 }, End = new[] { 4000.0, 0 }, Center = new[] { 2000.0, 0 }, Sweep = 2 * Math.PI };
            Arc("circle as one closed curve", B(new List<AreaDecomposer.Edge> { full }));
            Arc("round hole", B(Path(-5000, -5000, 0, 5000, -5000, 0, 5000, 5000, 0, -5000, 5000, 0), Path(0, 0, -180, 2000, 0, -180)),
                "(10×10)-(π×1²÷2)-(π×1²÷2)=96.86");
            Arc("crescent", B(Path(0, 0, 120, 6000, 0, -60)));
            Arc("ring", B(Path(0, 0, 180, 8000, 0, 180), Path(1000, 0, 180, 7000, 0, 180)));
            Arc("round plan with a square hole", B(Path(0, 0, 180, 8000, 0, 180), Path(3000, -1000, 0, 5000, -1000, 0, 5000, 1000, 0, 3000, 1000, 0)));

            // Curved band: the chord of the outer arc passes through the band
            Func<double, double, double, double, List<AreaDecomposer.Edge>> band = (r, w, from, to) =>
            {
                Func<double, double, double[]> at = (radius, deg) => new[] { radius * Math.Cos(deg * Math.PI / 180), radius * Math.Sin(deg * Math.PI / 180) };
                double[] a = at(r, from), b = at(r, to), c = at(r - w, to), d = at(r - w, from);
                return Path(a[0], a[1], to - from, b[0], b[1], 0, c[0], c[1], from - to, d[0], d[1], 0);
            };
            split = Arc("curved balcony 90", B(band(10000, 1500, 45, 135)));
            Check("curved balcony: cut along the chord", "2 segments, 4 pieces, turned 0", $"{split.Pieces.Count(p => p.IsSegment)} segments, {split.Pieces.Count} pieces, turned {split.RotationDeg:F0}");
            // Long arcs on both sides, short level ends: the level ends must win over the longer chords
            split = Arc("balcony between two arcs", B(Path(0, 0, 0, 2000, 0, 4.5, 1000, 5000, 0, -1000, 5000, -4.6)));
            Check("balcony between two arcs", "4 pieces, turned 0", $"{split.Pieces.Count} pieces, turned {split.RotationDeg:F0}");
            Check("slivers along a chord are not drawing errors", null, AreaDecomposer.NarrowestMm(split.Pieces));
            Check("a thin strip still is", "30", $"{AreaDecomposer.NarrowestMm(Split(Loops(L(0, 0, 5000, 0, 5000, 3000, 2000, 3000, 2000, 3030, 0, 3030)), 1, "horizontal").Pieces):F0}");
            Arc("curved balcony 200", B(band(10000, 1500, -10, 190)));
            split = Arc("column hole beyond the chord", B(Path(0, 0, 0, 8000, 0, 0, 8000, 3000, 150, 0, 3000, 0), Path(3500, 4500, 0, 4500, 4500, 0, 4500, 5500, 0, 3500, 5500, 0)));
            Check("column hole: arc was subdivided", true, split.Pieces.Count(p => p.IsSegment) > 1);

            // Neighbours cut a boundary arc into several pieces; the formula must not depend on that
            var arc = Path(0, 0, 0, 6000, 0, 0, 6000, 4000, bow, 0, 4000, 0);
            Arc("arc broken by a neighbour", B(arc.Take(2).Concat(arc[2].Split(3)).Concat(arc.Skip(3)).ToList()), "(6×4)+((asin(6÷(5×2))×5²)-(6×(5-1)÷2))=28.09");
            Arc("broken arc at the start of the loop", B(arc[2].Split(2).Skip(1).Concat(arc.Skip(3)).Concat(arc.Take(2)).Concat(arc[2].Split(2).Take(1)).ToList()),
                "(6×4)+((asin(6÷(5×2))×5²)-(6×(5-1)÷2))=28.09");

            // Chord and radius are rounded together, so a large radius must not blow up the error
            var flat = B(Path(0, 0, 0, 30000, 0, 0, 30000, 4000, 8, 0, 4000, 0));
            foreach (double jitter in new[] { 0, 0.37, 0.49, 1.23, 2.71 })
            {
                var big = B(Path(0, 0, 0, 10000 + jitter, 0, 0, 10000 + jitter, 4000, 9 + jitter / 10, 0, 4000, 0));
                var f = AreaDecomposer.BuildFormula(AreaDecomposer.Decompose(big, 1).Pieces, 3, 2);
                Check($"large radius, case {jitter}: within 0.02", true, Math.Abs((double)f.TotalM2 - big.NetAreaM2) < 0.02);
            }
            Check("segment allowance stays tight", true, AreaDecomposer.BuildFormula(AreaDecomposer.Decompose(flat, 1).Pieces.Where(x => x.IsSegment), 3, 2).RoundingAllowanceM2 < 0.03m);
            Check("nearly a half circle is divided", 2, AreaDecomposer.Decompose(B(Path(0, 0, 0, 6000, 0, 176, 6000, 4000, 0, 0, 4000, 0)), 1).Pieces.Count(x => x.IsSegment));
            Arc("large radius", B(Path(0, 0, 0, 30000, 0, 0, 30000, 4000, 8, 0, 4000, 0)));
            Check("walls outweigh a slanted chord", 0.0, AreaDecomposer.Decompose(B(Path(0, 0, 0, 2000, 0, 60, 9000, 5000, 0, 9000, 6000, 0, 0, 6000, 0)), 1).RotationDeg);

            Check("stale rise is inconsistent", false, AreaDecomposer.ParseFormula("((asin(6÷(5×2))×5²)-(6×(5-0.9)÷2))+(6×4)=28.09", 3, 2).RecomputedTotalM2 == 28.09m);
            Check("same chord must be repeated", "unparsable", AreaDecomposer.ParseFormula("((asin(6÷(5×2))×5²)-(6.1×(5-1)÷2))=4.00", 3, 2).Status);
            Check("loose spelling", 28.09m, AreaDecomposer.ParseFormula("((asin(6 / (5 x 2)) x 5²) − (6 x (5 − 1) / 2)) + (6x4) = 28.09", 3, 2).RecomputedTotalM2);
            foreach (string bad in new[] { "+(6×4)=24.00", "(6×4)+-(1×1)=23.00", "(6×4)-=24.00", "(π×5÷2)=1.00" })
                Check($"'{bad}' is unparsable", "unparsable", AreaDecomposer.ParseFormula(bad, 3, 2).Status);
            Check("added and subtracted differ", false, AreaDecomposer.SameTerms("(6×4)+(1×1)=25.00", "(6×4)-(1×1)=25.00", 3, 2));

            var random = new Random(7);
            int failed = 0, off = 0;
            for (int i = 0; i < 400; i++)
            {
                double w = 3000 + random.Next(9000), h = 3000 + random.Next(9000), turn = random.NextDouble() * 360;
                Func<double> sweep = () => random.Next(3) == 0 ? 0 : (random.NextDouble() - 0.5) * 150;
                var path = Path(0, 0, sweep(), w, 0, sweep(), w, h, sweep(), w / 2, h, 0, w / 2, h * 1.5, sweep(), 0, h * 1.5, sweep());
                double c = Math.Cos(turn * Math.PI / 180), n = Math.Sin(turn * Math.PI / 180);
                Func<double[], double[]> move = q => q == null ? null : new[] { q[0] * c - q[1] * n + 1e6, q[0] * n + q[1] * c - 2e6 };
                var boundary = B(path.Select(e => new AreaDecomposer.Edge { Start = move(e.Start), End = move(e.End), Center = move(e.Center), Sweep = e.Sweep }).ToList());
                var d = AreaDecomposer.Decompose(boundary, 1);
                if (d.Error != null) { failed++; continue; }
                var f = AreaDecomposer.BuildFormula(d.Pieces, 3, 2);
                if (Math.Abs((double)f.TotalM2 - Polyline(boundary)) > (double)f.RoundingAllowanceM2 + boundary.LengthMm * d.MaxSnapMm / 1e6 + 2e-3) off++;
            }
            Console.WriteLine($"[arcs] 400 random shapes, {failed} rejected");
            Check("random arcs: none off", 0, off);
            Check("random arcs: few rejected", true, failed <= 40);

            // Labels: a segment has a letter of its own, and stays on that piece or gets a leader
            var notch = AreaDecomposer.Decompose(B(Path(0, 0, 0, 6000, 0, 0, 6000, 4000, -bow, 0, 4000, 0)), 1).Pieces;
            Func<IList<Piece>, Dictionary<Piece, string>, int, string> names = (p, l, first) => string.Join(" ", AreaPieceLayout.Names(p, first, l));
            Check("segment label", "(1) (A)", names(notch, AreaPieceLayout.SegmentLetters(notch, 3), 1));
            Check("letters skip I and O", "A H J N P Z AA AZ BA", string.Join(" ", new[] { 0, 7, 8, 12, 13, 23, 24, 47, 48 }.Select(AreaPieceLayout.Letter)));

            // The neighbour fills the notch: same segment, one letter, added on one side and subtracted on the other
            var above = AreaDecomposer.Decompose(B(Path(0, 4000, bow, 6000, 4000, 0, 6000, 8000, 0, 0, 8000, 0)), 1).Pieces;
            Check("neighbour adds it", true, above.Single(p => p.IsSegment).Subtract != notch.Single(p => p.IsSegment).Subtract);
            var floor = AreaPieceLayout.SegmentLetters(above.Concat(notch), 3);
            Check("shared segment: one letter", "(1) (A) | (1) (A)", names(above, floor, 1) + " | " + names(notch, floor, 1));
            // Same chord, but bulging to the other side or with another rise: a different segment
            var hump = AreaDecomposer.Decompose(B(Path(0, 0, 0, 6000, 0, 0, 6000, 4000, bow, 0, 4000, 0)), 1).Pieces;
            Check("other side of the chord: own letter", 2, AreaPieceLayout.SegmentLetters(hump.Concat(notch), 3).Values.Distinct().Count());
            var shallow = AreaDecomposer.Decompose(B(Path(0, 0, 0, 6000, 0, 0, 6000, 4000, -bow / 2, 0, 4000, 0)), 1).Pieces;
            Check("other radius: own letter", 2, AreaPieceLayout.SegmentLetters(shallow.Concat(notch), 3).Values.Distinct().Count());
            // Top to bottom, then left to right; a few mm of height difference is still the same row
            Func<double, double, List<Piece>> bump = (x, y) => AreaDecomposer.Decompose(B(Path(x, y, 0, x + 6000, y, 0, x + 6000, y + 4000, bow, x, y + 4000, 0)), 1).Pieces;
            List<Piece> low = bump(0, 0), left = bump(0, 9000), right = bump(9000, 9004);
            var order = AreaPieceLayout.SegmentLetters(low.Concat(right).Concat(left), 3);
            Check("letters run in reading order", "(1) (A),(1) (B),(1) (C)", string.Join(",", new[] { left, right, low }.Select(p => names(p, order, 1))));
            Check("numbers do not skip over segments", "(1) (C) (2) (A)", names(low.Concat(left).ToList(), order, 1));
            Check("fingerprint sees a changed letter", false, AreaPieceLayout.Fingerprint(low, 1, new[] { "(1)", "(C)" }) == AreaPieceLayout.Fingerprint(low, 1, new[] { "(1)", "(D)" }));
            Check("fingerprint sees who carries the label", false, AreaPieceLayout.Fingerprint(low, 1, new[] { "(1)", "(C)" }) == AreaPieceLayout.Fingerprint(low, 1, new[] { "(1)", null }));
            var request = notch.Select(p => new AreaPieceLayout.LabelRequest { Piece = p, Width = 300, Height = 200, Shoulder = 200 }).ToList();
            AreaPieceLayout.PlaceAll(request, new List<AreaPieceLayout.Box>(), new List<AreaPieceLayout.Box>(), new List<AreaPieceLayout.Segment>(),
                notch.Select(p => new AreaPieceLayout.Zone { Loop = p.Vertices, Roomy = true }).ToList());
            Check("segment label sits between chord and arc", true, request[1].Result.LeaderTo == null && request[1].Result.Center[1] > 3000 && request[1].Result.Center[1] < 4000);
            Check("fingerprint tells added from subtracted", false, AreaPieceLayout.Fingerprint(new[] { notch[1] }, 1, new[] { "(A)" })
                == AreaPieceLayout.Fingerprint(new[] { new Piece { Shape = "segment", Vertices = notch[1].Vertices, DimensionsMm = notch[1].DimensionsMm } }, 1, new[] { "(A)" }));
        }

        // ---- Dimension plan and coverage audit (AreaDimensionPlan). Pure geometry: nothing here touches Revit. ----

        private static double[] Foot(double[] p, double[] a, double[] b)
        {
            double dx = b[0] - a[0], dy = b[1] - a[1], t = ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / (dx * dx + dy * dy);
            return new[] { a[0] + t * dx, a[1] + t * dy };
        }

        /// <summary>What a careful draftsperson would place: one dimension per planned span, endpoints exactly on the piece.</summary>
        private static List<AreaDimensionPlan.Measured> Ideal(AreaDimensionPlan.PlanResult plan) =>
            plan.Items.Select(r =>
            {
                if (r.IsRadius) return new AreaDimensionPlan.Measured { Kind = "radial", ValueMm = r.ValueMm, PointA = r.A1, PointB = r.B1, Id = r.Role };
                return new AreaDimensionPlan.Measured
                {
                    ValueMm = r.ValueMm, PointA = r.A1, Id = r.Role,
                    PointB = r.Kind == "height" ? Foot(r.A1, r.B1, r.B2) : r.B1
                };
            }).ToList();

        /// <summary>The planned numbers must be exactly the numbers the printed formula contains, and a perfect set of dimensions must cover them all.</summary>
        private static AreaDimensionPlan.PlanResult Planned(string name, List<AreaDecomposer.Piece> pieces)
        {
            var plan = AreaDimensionPlan.Plan(pieces, 3);
            Check(name + ": plan has no errors", "", string.Join("; ", plan.Errors));
            var parsed = AreaDecomposer.ParseFormula(AreaDecomposer.BuildFormula(pieces, 3, 2).Text, 3, 2);
            Check(name + ": number count equals formula", parsed.LengthsM.Count, plan.NumberCount);
            var planned = plan.Items.SelectMany(i => i.PieceIndexes.Select(_ => i.ValueM)).OrderBy(v => v).ToList();
            Check(name + ": numbers equal formula numbers", string.Join(",", parsed.LengthsM.OrderBy(v => v).Select(v => v.ToString("0.######"))), string.Join(",", planned.Select(v => v.ToString("0.######"))));
            var audit = AreaDimensionPlan.Audit(plan, Ideal(plan), 3);
            Check(name + ": ideal dimensions cover everything", 0, audit.Missing.Count);
            Check(name + ": every number covered", plan.NumberCount, audit.CoveredNumbers);
            return plan;
        }

        private static List<double[]> Turn(List<double[]> outline, double deg)
        {
            double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            return outline.Select(p => new[] { p[0] * c - p[1] * s, p[0] * s + p[1] * c }).ToList();
        }

        private static void Dimensions()
        {
            // Counts per shape: rectangle 2, triangle 2, trapezoid 3, segment 3 (half circle 1)
            Check("rectangle: 2 numbers", 2, Planned("rectangle", Split(Loops(L(0, 0, 4315, 0, 4315, 3200, 0, 3200)), 1, "horizontal").Pieces).NumberCount);
            Check("trapezoid: 3 numbers", 3, Planned("trapezoid", Split(Loops(L(0, 0, 6000, 0, 4000, 3000, 0, 3000)), 1, "trapezoid").Pieces).NumberCount);
            Check("right triangle: 2 numbers", 2, Planned("triangle", Split(Loops(L(0, 0, 6000, 0, 0, 3000)), 1, "trapezoid").Pieces).NumberCount);
            Check("L shape: 4 numbers", 4, Planned("L shape", Split(Loops(LShape), 1, "horizontal").Pieces).NumberCount);
            Planned("L shape, trapezoid style", Split(Loops(LShape), 1, "trapezoid").Pieces);
            Planned("chamfer, trapezoid style", Split(Loops(Chamfered), 1, "trapezoid").Pieces);
            Planned("chamfer, horizontal style", Split(Loops(Chamfered), 1, "horizontal").Pieces);
            Planned("chamfer, fewest style", Split(Loops(Chamfered), 1, "fewest").Pieces);
            foreach (string style in new[] { "horizontal", "vertical", "fewest", "trapezoid" })
            {
                Planned("parallelogram " + style, Split(Loops(L(0, 0, 5000, 0, 6500, 3000, 1500, 3000)), 0, style).Pieces);
                Planned("both sides sloped " + style, Split(Loops(L(0, 0, 6000, 0, 5000, 3000, 1500, 3000)), 0, style).Pieces);
                Planned("skewed wing " + style, Split(Loops(L(0, 0, 8000, 0, 8000, 4000, 6000, 4000, 4700, 6500, 2300, 5200, 3000, 4000, 0, 4000)), 0, style).Pieces);
                Planned("irregular quad " + style, Split(Loops(L(0, 0, 5000, 400, 4600, 3900, -300, 3000)), 0, style).Pieces);
            }

            // Many random shapes, upright and turned: every decomposition must be dimensionable
            var r = new Random(20261213);
            int errors = 0, mismatched = 0, uncovered = 0;
            foreach (string style in new[] { "horizontal", "trapezoid", "fewest" })
                for (int n = 0; n < 120; n++)
                {
                    var outline = RandomOutline(r, 1 + r.Next(6));
                    if (n % 2 == 0)
                    {
                        double right = outline.Max(p => p[0]);
                        int corner = outline.FindIndex(p => p[0] == right && p[1] >= 5000);
                        if (corner >= 0)
                        {
                            double top = outline[corner][1], c = 50 + r.Next(0, 200);
                            outline.RemoveAt(corner);
                            outline.InsertRange(corner, new[] { new[] { right, top - c }, new[] { right - c, top } });
                        }
                    }
                    var loops = Loops(n % 3 == 1 ? Turn(outline, 11 + n % 70) : outline);
                    var d = Split(loops, 1, style);
                    if (d.Error != null) continue;
                    var plan = AreaDimensionPlan.Plan(d.Pieces, 3);
                    var parsed = AreaDecomposer.ParseFormula(AreaDecomposer.BuildFormula(d.Pieces, 3, 2).Text, 3, 2);
                    errors += plan.Errors.Count;
                    if (plan.NumberCount != parsed.LengthsM.Count) mismatched++;
                    if (!AreaDimensionPlan.Audit(plan, Ideal(plan), 3).Ok) uncovered++;
                }
            Check("random shapes: plan errors", 0, errors);
            Check("random shapes: planned numbers differ from formula", 0, mismatched);
            Check("random shapes: ideal dimensions miss something", 0, uncovered);

            // Revit measures the real distance between the two referenced points, not their projection on the dimension line.
            // So a placement made of two points must have those points lined up along its direction, or the drawn value is the slanted length.
            int slanted = 0, lineRefs = 0, totalHeights = 0, wrongValue = 0;
            var rr = new Random(20261214);
            foreach (string style in new[] { "horizontal", "trapezoid", "fewest" })
                for (int n = 0; n < 120; n++)
                {
                    var outline = RandomOutline(rr, 1 + rr.Next(6));
                    var d = Split(Loops(n % 3 == 1 ? Turn(outline, 11 + n % 70) : outline), 1, style);
                    if (d.Error != null) continue;
                    var plan = AreaDimensionPlan.Plan(d.Pieces, 3);
                    foreach (var pl in AreaDimensionPlan.Layout(plan, d.Pieces, 2000, 1500))
                    {
                        if (pl.Item.IsRadius || pl.Item.Role == "矢高") continue;
                        if (pl.Item.Kind == "height") totalHeights++;
                        if (pl.Helper != null) { lineRefs++; if (Math.Abs(Math.Sqrt(Math.Pow(pl.Helper[1][0] - pl.Helper[0][0], 2) + Math.Pow(pl.Helper[1][1] - pl.Helper[0][1], 2)) - pl.Item.ValueMm) > 1.0) wrongValue++; }
                        double dx = pl.PointB[0] - pl.PointA[0], dy = pl.PointB[1] - pl.PointA[1];
                        double along = dx * pl.Direction[0] + dy * pl.Direction[1], across = dx * -pl.Direction[1] + dy * pl.Direction[0];
                        if (Math.Abs(across) > 1.0) slanted++;
                        if (Math.Abs(Math.Abs(along) - pl.Item.ValueMm) > 1.0) wrongValue++;
                    }
                }
            AreaDimensionPlan.Placement Hor(double x0, double x1, decimal v) => new AreaDimensionPlan.Placement
            {
                Item = new AreaDimensionPlan.Required { Kind = "edge", ValueM = v }, LineStart = new[] { x0, 0.0 }, LineEnd = new[] { x1, 0.0 }, Outward = new[] { 0.0, 1.0 }
            };
            var sameSide = new[] { Hor(0, 6000, 6.123m), Hor(0, 5000, 5.321m) };
            AreaDimensionPlan.AssignSides(sameSide, 625);
            Check("sides: first number goes inward (outward is +y, so below)", false, sameSide[0].Above);
            Check("sides: overlapping second number goes to the other (outward) side", true, sameSide[1].Above);
            var apart = new[] { Hor(0, 3000, 3.123m), Hor(20000, 23000, 3.123m) };
            AreaDimensionPlan.AssignSides(apart, 625);
            Check("sides: numbers far apart both stay inward", true, apart[0].Above == false && apart[1].Above == false);
            AreaDimensionPlan.Placement Chord(double[] a, double[] b, decimal v) => new AreaDimensionPlan.Placement
            {
                Item = new AreaDimensionPlan.Required { Kind = "edge", Role = "弦長", ValueM = v }, PointA = a, PointB = b, LineStart = a, LineEnd = b
            };
            var seenKeys = new List<AreaDimensionPlan.SeenDimension>();
            int firstArea = AreaDimensionPlan.DropSeen(new List<AreaDimensionPlan.Placement> { Chord(new[] { 0.0, 0 }, new[] { 5000.0, 0 }, 5.0m) }, seenKeys).Count;
            int secondArea = AreaDimensionPlan.DropSeen(new List<AreaDimensionPlan.Placement> { Chord(new[] { 5002.0, 1.5 }, new[] { 0.0, 0 }, 5.0m), Chord(new[] { 0.0, 0 }, new[] { 4000.0, 0 }, 4.0m) }, seenKeys).Count;
            Check("shared: first area keeps its chord", 1, firstArea);
            Check("shared: second area drops the same chord (any order, within 3 mm) and keeps its own", 1, secondArea);
            // 矢高：兩個 Area 對同一段弧取樣不同，頂點差一個間距，但弦的端點相同——仍要視為同一個尺寸
            AreaDimensionPlan.Placement Rise(double[] apex, double[] chordA, double[] chordB, decimal v) => new AreaDimensionPlan.Placement
            {
                Item = new AreaDimensionPlan.Required { Kind = "height", Role = "矢高", ValueM = v, B1 = chordA, B2 = chordB }, PointA = new[] { apex[0], 0.0 }, PointB = apex
            };
            var seenRise = new List<AreaDimensionPlan.SeenDimension>();
            AreaDimensionPlan.DropSeen(new List<AreaDimensionPlan.Placement> { Rise(new[] { 2500.0, 742.0 }, new[] { 0.0, 0 }, new[] { 5185.0, 0 }, 0.742m) }, seenRise);
            int riseKept = AreaDimensionPlan.DropSeen(new List<AreaDimensionPlan.Placement> { Rise(new[] { 2700.0, 742.0 }, new[] { 5185.0, 0 }, new[] { 0.0, 0 }, 0.742m), Rise(new[] { 2500.0, 472.0 }, new[] { 0.0, 0 }, new[] { 4195.0, 0 }, 0.472m) }, seenRise).Count;
            Check("shared: same sagitta (same chord, different sampled apex) is dropped; a different one is kept", 1, riseKept);
            var vertical = new AreaDimensionPlan.Placement
            {
                Item = new AreaDimensionPlan.Required { Kind = "edge", ValueM = 5.0m }, LineStart = new[] { 0.0, 5000.0 }, LineEnd = new[] { 0.0, 0.0 }, Outward = new[] { 1.0, 0.0 }
            };
            AreaDimensionPlan.AssignSides(new[] { vertical }, 625);
            Check("sides: vertical line reads bottom-to-top, left side is above; outward +x means inward is left (above)", true, vertical.Above);
            Check("refs: two-point dimensions lie along their direction", 0, slanted);
            Check("refs: two-point dimensions measure the planned value", 0, wrongValue);
                        var rightTri = Split(Loops(L(0, 0, 6000, 0, 0, 3000)), 1, "trapezoid").Pieces;
            Check("refs: right triangle height uses two points", 0, AreaDimensionPlan.Layout(AreaDimensionPlan.Plan(rightTri, 3), rightTri, 2000, 1500).Count(x => x.Helper != null));
            var isosceles = Split(Loops(L(0, 0, 6000, 0, 2000, 3000)), 1, "trapezoid").Pieces;
            Check("refs: oblique triangle height needs the base line", 1, AreaDimensionPlan.Layout(AreaDimensionPlan.Plan(isosceles, 3), isosceles, 2000, 1500).Count(x => x.Helper != null));
            var rightTrapezoid = Split(Loops(L(0, 0, 6000, 0, 4000, 3000, 0, 3000)), 1, "trapezoid").Pieces;
            Check("refs: right trapezoid height uses two points", 0, AreaDimensionPlan.Layout(AreaDimensionPlan.Plan(rightTrapezoid, 3), rightTrapezoid, 2000, 1500).Count(x => x.Helper != null));
            var skewTrapezoid = Split(Loops(L(0, 0, 6000, 0, 5000, 3000, 1500, 3000)), 0, "trapezoid").Pieces;
            Check("refs: both-sloped trapezoid height needs the lines", 1, AreaDimensionPlan.Layout(AreaDimensionPlan.Plan(skewTrapezoid, 3), skewTrapezoid, 2000, 1500).Count(x => x.Helper != null));

            // Arcs: radius, chord and rise; a half circle needs only the radius
            const double bow = 73.73979529168804;
            var bulge = AreaDecomposer.Decompose(B(Path(0, 0, 0, 6000, 0, 0, 6000, 4000, bow, 0, 4000, 0)), 1).Pieces;
            Check("bulge: 2 + 3 numbers", 5, Planned("bulge", bulge).NumberCount);
            Planned("notch", AreaDecomposer.Decompose(B(Path(0, 0, 0, 6000, 0, 0, 6000, 4000, -bow, 0, 4000, 0)), 1).Pieces);
            Check("half round end: 2 + 1 numbers", 3, Planned("half round end", AreaDecomposer.Decompose(B(Path(0, 0, 0, 6000, 0, 180, 6000, 4000, 0, 0, 4000, 0)), 1).Pieces).NumberCount);
            var circle = Planned("circle", AreaDecomposer.Decompose(B(Path(0, 0, 180, 4000, 0, 180)), 1).Pieces);
            Check("circle: one radius dimension serves both halves", "1 dimension, 2 numbers", $"{circle.Items.Count} dimension, {circle.NumberCount} numbers");
            Planned("round hole", AreaDecomposer.Decompose(B(Path(-5000, -5000, 0, 5000, -5000, 0, 5000, 5000, 0, -5000, 5000, 0), Path(0, 0, -180, 2000, 0, -180)), 1).Pieces);
            Planned("large radius", AreaDecomposer.Decompose(B(Path(0, 0, 0, 30000, 0, 0, 30000, 4000, 8, 0, 4000, 0)), 1).Pieces);
            Func<double, double, double, double, List<AreaDecomposer.Edge>> band = (radius, width, from, to) =>
            {
                Func<double, double, double[]> at = (rad, deg) => new[] { rad * Math.Cos(deg * Math.PI / 180), rad * Math.Sin(deg * Math.PI / 180) };
                double[] a = at(radius, from), b = at(radius, to), c = at(radius - width, to), d = at(radius - width, from);
                return Path(a[0], a[1], to - from, b[0], b[1], 0, c[0], c[1], from - to, d[0], d[1], 0);
            };
            Planned("curved balcony", AreaDecomposer.Decompose(B(band(10000, 1500, 45, 135)), 1).Pieces);

            // Audit: what counts and what does not. Rectangle 4.315 × 3.2.
            var box = Split(Loops(L(0, 0, 4315, 0, 4315, 3200, 0, 3200)), 1, "horizontal").Pieces;
            var plan2 = AreaDimensionPlan.Plan(box, 3);
            var ideal = Ideal(plan2);
            Func<List<AreaDimensionPlan.Measured>, int> missing = m => AreaDimensionPlan.Audit(plan2, m, 3).Missing.Count;
            Check("audit: nothing placed", 2, missing(new List<AreaDimensionPlan.Measured>()));
            Check("audit: one of two placed", 1, missing(ideal.Take(1).ToList()));
            Check("audit: endpoints given in the other order", 0, missing(ideal.Select(m => new AreaDimensionPlan.Measured { ValueMm = m.ValueMm, PointA = m.PointB, PointB = m.PointA }).ToList()));
            var plan2Items = plan2.Items;
            Check("audit: the opposite edge of a rectangle is just as good", 0, missing(plan2Items.Select(i => new AreaDimensionPlan.Measured { ValueMm = i.ValueMm, PointA = i.AltA, PointB = i.AltB }).ToList()));
            Check("audit: only the two parallel edges, not the other pair", 2, missing(new[] { new AreaDimensionPlan.Measured { ValueMm = plan2Items[0].ValueMm, PointA = plan2Items[0].A1, PointB = plan2Items[1].B1 } }.Concat(new[] { new AreaDimensionPlan.Measured { ValueMm = plan2Items[1].ValueMm, PointA = plan2Items[1].A1, PointB = plan2Items[0].B1 } }).ToList()));
            Check("audit: 0.4 mm off still shows the same number", 0, missing(ideal.Select(m => new AreaDimensionPlan.Measured { ValueMm = m.ValueMm + 0.4, PointA = m.PointA, PointB = m.PointB }).ToList()));
            Check("audit: 0.6 mm off shows another number", 2, missing(ideal.Select(m => new AreaDimensionPlan.Measured { ValueMm = m.ValueMm + 0.6, PointA = m.PointA, PointB = m.PointB }).ToList()));
            Check("audit: right number in the wrong place does not count", 2,
                missing(ideal.Select(m => new AreaDimensionPlan.Measured { ValueMm = m.ValueMm, PointA = new[] { m.PointA[0] + 50, m.PointA[1] + 50 }, PointB = new[] { m.PointB[0] + 50, m.PointB[1] + 50 } }).ToList()));
            Check("audit: 3 mm off at one end does not count", 1,
                missing(new[] { ideal[0], new AreaDimensionPlan.Measured { ValueMm = ideal[1].ValueMm, PointA = ideal[1].PointA, PointB = new[] { ideal[1].PointB[0] + 3, ideal[1].PointB[1] } } }.ToList()));
            Check("audit: a radial dimension is not a linear one", 2, missing(ideal.Select(m => new AreaDimensionPlan.Measured { Kind = "radial", ValueMm = m.ValueMm, PointA = m.PointA, PointB = m.PointB }).ToList()));
            var extra = ideal.Concat(new[] { new AreaDimensionPlan.Measured { ValueMm = 1234, PointA = new[] { 0.0, 0 }, PointB = new[] { 1234.0, 0 } } }).ToList();
            var extraAudit = AreaDimensionPlan.Audit(plan2, extra, 3);
            Check("audit: an extra dimension is only reported", "True,1", $"{extraAudit.Ok},{extraAudit.Unused.Count}");

            // A shared span is dimensioned once; the dimension serves both pieces
            var two = Split(Loops(L(0, 0, 4000, 0, 4000, 5000, 0, 5000)), 1, "horizontal");
            var shared = AreaDimensionPlan.Plan(new List<AreaDecomposer.Piece>
            {
                new Piece { Shape = "rectangle", DimensionsMm = new[] { 4000.0, 2000 }, Vertices = L(0, 0, 4000, 0, 4000, 2000, 0, 2000) },
                new Piece { Shape = "rectangle", DimensionsMm = new[] { 4000.0, 3000 }, Vertices = L(0, 2000, 4000, 2000, 4000, 5000, 0, 5000) }
            }, 3);
            Check("shared edge is one dimension for two numbers", "3 dimensions, 4 numbers", $"{shared.Items.Count} dimensions, {shared.NumberCount} numbers");
            Check("whole 4 × 5 rectangle", 2, two.Pieces.Count == 1 ? 2 : -1);

            // A piece that does not agree with its own dimensions is reported, never silently accepted
            var broken = AreaDimensionPlan.Plan(new List<AreaDecomposer.Piece>
            {
                new Piece { Shape = "rectangle", DimensionsMm = new[] { 4000.0, 2100 }, Vertices = L(0, 0, 4000, 0, 4000, 2000, 0, 2000) },
                new Piece { Shape = "hexagon", DimensionsMm = new[] { 1.0 }, Vertices = L(0, 0, 1, 0, 1, 1) }
            }, 3);
            Check("inconsistent pieces are errors", 2, broken.Errors.Count);
            DimensionLayout();
        }

        /// <summary>
        /// Where each dimension goes: what Revit measures is the projection of PointA→PointB on Direction, so that projection must equal
        /// the planned value, and the dimension line must be as long as the value.
        /// </summary>
        private static void DimensionLayout()
        {
            var r = new Random(20261214);
            int wrongValue = 0, wrongLine = 0, wrongCount = 0, onPiece = 0, total = 0, missingText = 0;
            foreach (string style in new[] { "horizontal", "trapezoid", "fewest" })
                for (int n = 0; n < 100; n++)
                {
                    var outline = RandomOutline(r, 1 + r.Next(6));
                    var d = Split(Loops(n % 3 == 1 ? Turn(outline, 11 + n % 70) : outline), 1, style);
                    if (d.Error != null) continue;
                    var plan = AreaDimensionPlan.Plan(d.Pieces, 3);
                    var placed = AreaDimensionPlan.Layout(plan, d.Pieces, 5000, 2000);
                    if (placed.Count != plan.Items.Count) wrongCount++;
                    foreach (var p in placed)
                    {
                        total++;
                        if (p.TextAt == null) missingText++;
                        if (p.Item.IsRadius) continue;
                        double projected = Math.Abs((p.PointB[0] - p.PointA[0]) * p.Direction[0] + (p.PointB[1] - p.PointA[1]) * p.Direction[1]);
                        if (Math.Abs(projected - p.Item.ValueMm) > 0.01) wrongValue++;
                        double lineLen = Math.Sqrt(Math.Pow(p.LineEnd[0] - p.LineStart[0], 2) + Math.Pow(p.LineEnd[1] - p.LineStart[1], 2));
                        if (Math.Abs(lineLen - p.Item.ValueMm) > 0.01) wrongLine++;
                        if (p.Item.Kind == "edge" && PointInPolygon(p.TextAt, d.Pieces[p.Item.PieceIndexes[0]].Vertices)) onPiece++;
                    }
                }
            Check("layout: some dimensions were placed", true, total > 500);
            Check("layout: one placement per planned dimension", 0, wrongCount);
            Check("layout: measured projection equals the planned value", 0, wrongValue);
            Check("layout: dimension line is as long as its value", 0, wrongLine);
            Check("layout: every dimension has a text position", 0, missingText);
            Check("layout: an edge dimension's text never sits on its own piece", 0, onPiece);

            // Arcs: the rise is measured from a point on the arc to the chord, the radius gets no dimension line
            const double bow = 73.73979529168804;
            var arcPieces = AreaDecomposer.Decompose(B(Path(0, 0, 0, 6000, 0, 0, 6000, 4000, bow, 0, 4000, 0)), 1).Pieces;
            var arcPlaced = AreaDimensionPlan.Layout(AreaDimensionPlan.Plan(arcPieces, 3), arcPieces, 5000, 2000);
            Check("layout arc: 5 numbers, the chord is shared with the rectangle so 4 dimensions", 4, arcPlaced.Count);
            Check("layout arc: radius has no dimension line", true, arcPlaced.Where(p => p.Item.IsRadius).All(p => p.LineStart == null && p.TextAt != null));
            Check("layout arc: linear ones project to their value", 0,
                arcPlaced.Count(p => !p.Item.IsRadius && Math.Abs(Math.Abs((p.PointB[0] - p.PointA[0]) * p.Direction[0] + (p.PointB[1] - p.PointA[1]) * p.Direction[1]) - p.Item.ValueMm) > 0.01));

            // 4315 x 3200 rectangle with a 2000 mm offset: both dimension lines lie outside, the second one further out
            var rect = Split(Loops(L(0, 0, 4315, 0, 4315, 3200, 0, 3200)), 1, "horizontal").Pieces;
            var rp = AreaDimensionPlan.Layout(AreaDimensionPlan.Plan(rect, 3), rect, 2000, 1000);
            Check("layout rectangle: two dimensions", 2, rp.Count);
            foreach (var p in rp)
                Check("layout rectangle: line lies outside the rectangle", true,
                    p.LineStart[0] < 0 || p.LineStart[0] > 4315 || p.LineStart[1] < 0 || p.LineStart[1] > 3200);
        }

        private static bool PointInPolygon(double[] pt, List<double[]> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                if ((poly[i][1] > pt[1]) != (poly[j][1] > pt[1])
                    && pt[0] < (poly[j][0] - poly[i][0]) * (pt[1] - poly[i][1]) / (poly[j][1] - poly[i][1]) + poly[i][0])
                    inside = !inside;
            return inside;
        }

        // ---- Area line check (AreaLineCheck): gaps, dangling ends, stubs, overlaps, slight skews. Pure geometry. ----

        private static AreaLineCheck.Segment Seg(string id, double x0, double y0, double x1, double y1) =>
            new AreaLineCheck.Segment { Id = id, Start = new[] { x0, y0 }, End = new[] { x1, y1 } };

        private static List<AreaLineCheck.Segment> Ring(string prefix, List<double[]> points)
        {
            var pts = new List<double[]>();
            foreach (var p in points) if (pts.Count == 0 || Dist(pts[pts.Count - 1], p) > 1e-9) pts.Add(p);
            if (pts.Count > 1 && Dist(pts[0], pts[pts.Count - 1]) <= 1e-9) pts.RemoveAt(pts.Count - 1);
            return Enumerable.Range(0, pts.Count).Select(i => new AreaLineCheck.Segment { Id = prefix + (i + 1), Start = pts[i], End = pts[(i + 1) % pts.Count] }).ToList();
        }

        private static string LineCodes(List<AreaLineCheck.Segment> s) =>
            string.Join(",", AreaLineCheck.Check(s).Issues.GroupBy(i => i.Code).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}:{g.Count()}"));

        private static void LineChecks()
        {
            var box = L(0, 0, 10000, 0, 10000, 6000, 0, 6000);
            Check("lines: a closed rectangle is clean", "", LineCodes(Ring("R", box)));
            Check("lines: an L shape is clean", "", LineCodes(Ring("L", LShape)));

            // Gaps: two facing ends are one problem, not two
            Func<double, List<AreaLineCheck.Segment>> gapped = g => new List<AreaLineCheck.Segment>
            {
                Seg("R1", 0, 0, 10000, 0), Seg("R2", 10000, g, 10000, 6000), Seg("R3", 10000, 6000, 0, 6000), Seg("R4", 0, 6000, 0, 0)
            };
            var gap = AreaLineCheck.Check(gapped(12));
            Check("lines: 12 mm gap is one stop", "gap:1,True", $"{LineCodes(gapped(12))},{gap.HasStop}");
            Check("lines: gap size", "12.0", $"{gap.Issues[0].Measure:F1}");
            Check("lines: 150 mm is dangling, once per end", "dangling:2", LineCodes(gapped(150)));
            Check("lines: 0.5 mm counts as touching", "", LineCodes(gapped(0.5)));
            Check("lines: a T junction is connected", "", LineCodes(new List<AreaLineCheck.Segment>(Ring("R", box)) { Seg("P", 5000, 0, 5000, 6000) }));

            // Stubs: the line runs past the crossing
            Func<double, List<AreaLineCheck.Segment>> overshoot = e => new List<AreaLineCheck.Segment>
            {
                Seg("R1", 0, 0, 10000, 0), Seg("R2", 10000, 0, 10000, 6000), Seg("R3", 10000 + e, 6000, 0, 6000), Seg("R4", 0, 6000, 0, 0)
            };
            var stub = AreaLineCheck.Check(overshoot(20));
            Check("lines: 20 mm past the corner is a stub, not a stop", "stub:1,False,20.0", $"{LineCodes(overshoot(20))},{stub.HasStop},{stub.Issues[0].Measure:F1}");
            Check("lines: 150 mm past the corner is dangling", "dangling:1", LineCodes(overshoot(150)));

            // Overlaps and near-parallel lines
            var dup = new List<AreaLineCheck.Segment>(Ring("R", box)) { Seg("D", 0, 0, 10000, 0) };
            Check("lines: duplicate line", "overlap:1,10000.0", $"{LineCodes(dup)},{AreaLineCheck.Check(dup).Issues[0].Measure:F1}");
            var partial = new List<AreaLineCheck.Segment>(Ring("R", box)) { Seg("P", 8000, 0, 12000, 0) };
            Check("lines: partly overlapping line", "dangling:1,overlap:1", LineCodes(partial));
            Func<double, int> near = d => AreaLineCheck.Check(new List<AreaLineCheck.Segment> { Seg("A", 0, 0, 5000, 0), Seg("B", 0, d, 5000, d) }).Count("near-parallel");
            Check("lines: 30 mm apart is too close", 1, near(30));
            Check("lines: 60 mm apart is fine", 0, near(60));
            Check("lines: collinear and touching is not an overlap", "0,0",
                $"{AreaLineCheck.Check(new List<AreaLineCheck.Segment> { Seg("A", 0, 0, 5000, 0), Seg("B", 5000, 0, 9000, 0) }).Count("overlap")},{AreaLineCheck.Check(new List<AreaLineCheck.Segment> { Seg("A", 0, 0, 5000, 0), Seg("B", 5000, 0, 9000, 0) }).Count("gap")}");
            Check("lines: collinear with a 20 mm hole", 1, AreaLineCheck.Check(new List<AreaLineCheck.Segment> { Seg("A", 0, 0, 5000, 0), Seg("B", 5020, 0, 9000, 0) }).Count("gap"));

            // Slight skews: only a visible drift counts
            Func<double, List<AreaLineCheck.Segment>> skewed = lift => Ring("R", L(0, 0, 10000, 0, 10000, 6000 + lift, 0, 6000));
            var skew = AreaLineCheck.Check(skewed(40));
            Check("lines: a corner lifted 40 mm skews one wall", "skew:1", LineCodes(skewed(40)));
            Check("lines: skew size", "0.229,40.0", $"{skew.Issues[0].Measure:F3},{skew.Issues[0].DriftMm:F1}");
            Check("lines: 0.8 mm is inside the snap tolerance", "", LineCodes(skewed(0.8)));
            Check("lines: 45 mm lift on a turned building is still found", "skew:1", LineCodes(Ring("R", Turn(L(0, 0, 10000, 0, 10000, 6045, 0, 6000), 33))));
            Check("lines: a turned building is clean", "", LineCodes(Ring("R", Turn(box, 33))));
            Check("lines: a real diagonal wall is not a skew", "", LineCodes(Ring("C", Chamfered)));

            // One long outlier must not drag the reference: a 64 m line 0.096 deg off, among ~150 m of mutually parallel lines.
            // (Real case: 13 of 21 lines were reported "0.029 deg off" while only the long line was off.)
            Func<List<AreaLineCheck.Segment>> outlierSet = () =>
            {
                var set = new List<AreaLineCheck.Segment>();
                for (int i = 0; i < 7; i++) set.Add(Seg("H" + i, 0, i * 5000, 20000, i * 5000));
                for (int i = 0; i < 6; i++) set.Add(Seg("V" + i, 30000 + i * 3000, 0, 30000 + i * 3000, 2000));
                set.Add(Seg("LONG", -5000, 0, -5000 - 107.2, 64000));
                return set;
            };
            Func<List<AreaLineCheck.Segment>, AreaLineCheck.Options, string> skewIds = (set, opt) =>
                string.Join(",", AreaLineCheck.Check(set, opt).Issues.Where(i => i.Code == "skew").SelectMany(i => i.Ids));
            Check("lines: only the long outlier is a skew", "LONG", skewIds(outlierSet(), null));
            var outlier = AreaLineCheck.Check(outlierSet()).Issues.First(i => i.Code == "skew");
            Check("lines: outlier is measured against the others, not the mean", "0.096,107.2", $"{outlier.Measure:F3},{outlier.DriftMm:F1}");
            Check("lines: reference direction is reported", "0.000", $"{AreaLineCheck.Check(outlierSet()).SkewReferenceDeg:F3}");

            // A line tilted 0.1 deg: skew by itself, but not when a Grid runs the same way
            Func<List<AreaLineCheck.Segment>> tilted = () => new List<AreaLineCheck.Segment>
            {
                Seg("A", 0, 0, 20000, 0), Seg("B", 0, 5000, 20000, 5000), Seg("C", 0, 10000, 20000, 10000),
                Seg("T", 0, 15000, 20000, 15000 + 20000 * Math.Tan(0.1 * Math.PI / 180))
            };
            Check("lines: a tilted line is a skew without a Grid", "T", skewIds(tilted(), null));
            Check("lines: a Grid at the same angle makes it intended", "", skewIds(tilted(), new AreaLineCheck.Options { GridAnglesDeg = new[] { 0.1 } }));
            Check("lines: a Grid at the same angle, given as the cross axis", "", skewIds(tilted(), new AreaLineCheck.Options { GridAnglesDeg = new[] { 90.1 } }));
            Check("lines: an unrelated Grid changes nothing", "T", skewIds(tilted(), new AreaLineCheck.Options { GridAnglesDeg = new[] { 0.0 } }));

            // The same off angle repeated is a real angle: 3 lines are intended, 2 are still reported
            Func<int, List<AreaLineCheck.Segment>> repeated = n =>
            {
                var set = new List<AreaLineCheck.Segment>();
                for (int i = 0; i < 8; i++) set.Add(Seg("A" + i, 0, i * 5000, 20000, i * 5000));
                for (int i = 0; i < n; i++) set.Add(Seg("W" + i, 30000, i * 5000, 50000, i * 5000 + 20000 * Math.Tan(0.1 * Math.PI / 180)));
                return set;
            };
            Check("lines: an angle that appears 3 times is intended", "", skewIds(repeated(3), null));
            Check("lines: an angle that appears twice is still reported", "W0,W1", skewIds(repeated(2), null));

            // Slab direction: one long wall 0.096 deg off must not rotate the cuts (it used to give 3-13 mm slivers)
            var offWall = new List<List<double[]>> { L(0, 0, 20000, 0, 20000, 30000, 15000, 30000, 15000, 64000, -107.2, 64000) };
            Check("decompose: direction ignores one long off wall", "0.000", $"{AreaDecomposer.DominantAngle(offWall) * 180 / Math.PI:F3}");
            var offCut = AreaDecomposer.Decompose(offWall, 1.0, "trapezoid");
            Check("decompose: off wall gives two clean pieces", "null,0.0000,2", $"{offCut.Error ?? "null"},{offCut.RotationDeg:F4},{offCut.Pieces.Count}");
            Check("decompose: no sliver pieces", true, offCut.Pieces.All(p => p.NarrowMm > 1000));
            // Noise on every wall (a few hundredths of a degree) is still followed
            var turnedPlan = new List<List<double[]>> { Turn(L(0, 0, 10000, 0, 10000, 6000, 0, 6000), 0.05) };
            Check("decompose: a uniformly turned plan keeps its angle", "0.050", $"{AreaDecomposer.DominantAngle(turnedPlan) * 180 / Math.PI:F3}");

            // Kinks and corners, away from the dominant direction (a chain that is not square to the building)
            var frame = Ring("R", box);
            Func<double, double, double, List<AreaLineCheck.Segment>> chain = (a1, a2, len) =>
            {
                double[] j = { 30000 + len * Math.Cos(a1 * Math.PI / 180), len * Math.Sin(a1 * Math.PI / 180) };
                var s = new List<AreaLineCheck.Segment>(frame) { Seg("P", 30000, 0, j[0], j[1]), Seg("Q", j[0], j[1], j[0] + len * Math.Cos(a2 * Math.PI / 180), j[1] + len * Math.Sin(a2 * Math.PI / 180)) };
                return s;
            };
            Check("lines: 0.8 degree bend in a diagonal run", 1, AreaLineCheck.Check(chain(30, 30.8, 6000)).Count("kink"));
            Check("lines: a straight diagonal run has no kink", 0, AreaLineCheck.Check(chain(30, 30, 6000)).Count("kink"));
            Check("lines: 2.5 degree bend is a real bend", 0, AreaLineCheck.Check(chain(30, 32.5, 6000)).Count("kink"));
            Check("lines: corner 0.4 degree off square", 1, AreaLineCheck.Check(chain(15, 105.4, 6000)).Count("corner"));
            Check("lines: an exact corner is fine", 0, AreaLineCheck.Check(chain(15, 105, 6000)).Count("corner"));

            // Short lines
            Check("lines: short and zero length", 2, AreaLineCheck.Check(new List<AreaLineCheck.Segment> { Seg("S", 0, 0, 20, 0), Seg("Z", 100, 100, 100, 100) }).Count("short"));

            // Arcs take part in connections
            AreaLineCheck.Segment half = new AreaLineCheck.Segment { Id = "A", Start = new[] { 4000.0, 0 }, End = new[] { 0.0, 0 }, Center = new[] { 2000.0, 0 }, Sweep = Math.PI };
            Check("lines: half round end is closed", "", LineCodes(new List<AreaLineCheck.Segment> { half, Seg("L", 0, 0, 4000, 0) }));
            Check("lines: gap at an arc end", "gap:1", LineCodes(new List<AreaLineCheck.Segment> { half, Seg("L", 0, 0, 3990, 0) }));
            Check("lines: a lone line is dangling at both ends", "dangling:2,null", $"{LineCodes(new List<AreaLineCheck.Segment> { Seg("X", 0, 0, 1000, 0) })},{(AreaLineCheck.Check(new List<AreaLineCheck.Segment> { Seg("X", 0, 0, 1000, 0) }).Issues[0].Measure == null ? "null" : "value")}");

            // Random closed outlines, upright, turned and with 0.15 mm jitter: no false alarms
            var r = new Random(20261214);
            int noisy = 0;
            for (int n = 0; n < 200; n++)
            {
                var outline = RandomOutline(r, 1 + r.Next(6));
                if (n % 2 == 1) outline = Turn(outline, 7 + n % 80);
                var ring = Ring("R", outline);
                if (n % 3 == 0)
                    foreach (var s in ring)
                    {
                        s.Start = new[] { s.Start[0] + (r.NextDouble() - 0.5) * 0.3, s.Start[1] + (r.NextDouble() - 0.5) * 0.3 };
                        s.End = new[] { s.End[0] + (r.NextDouble() - 0.5) * 0.3, s.End[1] + (r.NextDouble() - 0.5) * 0.3 };
                    }
                if (AreaLineCheck.Check(ring).Issues.Count > 0) noisy++;
            }
            Check("lines: random clean outlines raise nothing", 0, noisy);

            // Random single defects are always found
            int missed = 0;
            for (int n = 0; n < 200; n++)
            {
                var ring = Ring("R", RandomOutline(r, 2 + r.Next(5)));
                int k = r.Next(ring.Count);
                double cut = 5 + r.Next(0, 90); // 5..95 mm: a gap, never a dangling end
                double[] a = ring[k].Start, b = ring[k].End;
                double len = Dist(a, b);
                ring[k].End = new[] { b[0] + (a[0] - b[0]) * cut / len, b[1] + (a[1] - b[1]) * cut / len }; // pull the end back
                var report = AreaLineCheck.Check(ring);
                if (!report.HasStop || report.Count("gap") != 1) missed++;
            }
            Check("lines: a pulled-back end is always one gap", 0, missed);
        }

        private static AreaLineFix.Plan Fixed(List<AreaLineCheck.Segment> s, double maxMove = 50) => AreaLineFix.Build(s, null, maxMove);

        private static void LineFixes()
        {
            // Rectangle 0..1000 x 0..600, one corner pulled apart
            Func<List<AreaLineCheck.Segment>> rect = () => new List<AreaLineCheck.Segment>
            {
                Seg("B", 0, 0, 1000, 0), Seg("R", 1000, 0, 1000, 600), Seg("T", 1000, 600, 0, 600), Seg("L", 0, 600, 0, 0)
            };

            Check("fix: clean outline needs nothing", 0, Fixed(rect()).Fixes.Count);
            Check("fix: clean outline, no plan id change", Fixed(rect()).PlanId, Fixed(rect()).PlanId);

            // Corner gap: the bottom line stops 12 mm short of the right wall and the right wall starts 9 mm above the corner
            var corner = rect();
            corner[0].End = new[] { 988.0, 0.0 };
            corner[1].Start = new[] { 1000.0, 9.0 };
            var cornerPlan = Fixed(corner);
            Check("fix: corner gap moves both ends", 2, cornerPlan.Fixes.Count);
            Check("fix: corner gap, nothing left", 0, cornerPlan.After.Issues.Count);
            var cornerAfter = AreaLineFix.Apply(corner, cornerPlan.Fixes);
            Check("fix: corner gap lands on the corner (bottom)", true, Dist(cornerAfter[0].End, new[] { 1000.0, 0.0 }) < 1e-6);
            Check("fix: corner gap lands on the corner (right)", true, Dist(cornerAfter[1].Start, new[] { 1000.0, 0.0 }) < 1e-6);
            Check("fix: apply leaves the input alone", 988.0, corner[0].End[0]);
            Check("fix: lines keep their direction", true, Math.Abs(cornerAfter[0].End[1]) < 1e-6 && Math.Abs(cornerAfter[1].Start[0] - 1000) < 1e-6);

            // T-junction gap: a partition stops 20 mm before a wall that runs past it
            var tee = new List<AreaLineCheck.Segment> { Seg("W", 0, 0, 1000, 0), Seg("P", 500, 300, 500, 20), Seg("X", 0, 300, 500, 300) };
            tee[0].Start = new[] { 0.0, 0.0 };
            var teePlan = Fixed(tee);
            var gapFix = teePlan.Fixes.Where(f => f.Id == "P").ToList();
            Check("fix: T gap extends the partition", 1, gapFix.Count);
            Check("fix: T gap lands on the wall", true, gapFix.Count == 1 && Dist(gapFix[0].To, new[] { 500.0, 0.0 }) < 1e-6);
            Check("fix: T gap, move size", 20.0, Math.Round(gapFix.Count == 1 ? gapFix[0].MoveMm : -1, 6));

            // Stub: the right wall runs 20 mm past the top line
            var stub = rect();
            stub[1].End = new[] { 1000.0, 620.0 };
            var stubPlan = Fixed(stub);
            Check("fix: stub is trimmed", "stub", stubPlan.Fixes.Count == 1 ? stubPlan.Fixes[0].Kind : "none");
            Check("fix: stub is trimmed to the crossing", true, stubPlan.Fixes.Count == 1 && Dist(stubPlan.Fixes[0].To, new[] { 1000.0, 600.0 }) < 1e-6);
            Check("fix: stub, nothing left", 0, stubPlan.After.Issues.Count);

            // Collinear hole: two lines on the same wall with a 20 mm hole
            var hole = new List<AreaLineCheck.Segment> { Seg("A", 0, 0, 480, 0), Seg("B", 500, 0, 1000, 0), Seg("R", 1000, 0, 1000, 600), Seg("T", 1000, 600, 0, 600), Seg("L", 0, 600, 0, 0) };
            var holePlan = Fixed(hole);
            Check("fix: collinear hole closes with one move", 1, holePlan.Fixes.Count);
            Check("fix: collinear hole, nothing left", 0, holePlan.After.Issues.Count);

            // Not fixed, and said why
            var far = rect();
            far[0].End = new[] { 700.0, 0.0 };
            var farPlan = Fixed(far);
            Check("fix: dangling end is only listed", 0, farPlan.Fixes.Count);
            Check("fix: dangling end is listed as skipped", true, farPlan.Skipped.Any(k => k.Code == "dangling" && !string.IsNullOrEmpty(k.Reason)));

            var wide = rect();
            wide[0].End = new[] { 920.0, 0.0 };
            Check("fix: 80 mm gap is over the 50 mm limit", 0, Fixed(wide, 50).Fixes.Count);
            Check("fix: 80 mm gap is skipped with the reason", true, Fixed(wide, 50).Skipped.Any(k => k.Code == "gap" && k.Reason.Contains("超過上限")));
            Check("fix: 80 mm gap is fixed when the limit is raised", 1, Fixed(wide, 100).Fixes.Count);

            var offset = new List<AreaLineCheck.Segment> { Seg("A", 0, 0, 480, 0), Seg("B", 500, 6, 1000, 6) };
            var offsetPlan = Fixed(offset);
            Check("fix: misaligned collinear lines are not joined", 0, offsetPlan.Fixes.Count);
            Check("fix: misaligned collinear lines say so", true, offsetPlan.Skipped.Any(k => k.Reason.Contains("沒有對齊")));

            // The facing end already joins a third line: do not break that join
            var busy = new List<AreaLineCheck.Segment> { Seg("S", 0, 0, 480, 0), Seg("T", 500, 20, 500, 400), Seg("U", 500, 20, 800, 20) };
            var busyPlan = Fixed(busy);
            Check("fix: an end that already joins another line is left alone", false, busyPlan.Fixes.Any(f => f.Id == "T"));

            // Arcs are never moved
            var arc = rect();
            arc.Add(new AreaLineCheck.Segment { Id = "C", Start = new[] { 1000.0, 600.0 }, End = new[] { 1200.0, 600.0 }, Center = new[] { 1100.0, 600.0 }, Sweep = -Math.PI });
            arc[1].End = new[] { 1000.0, 590.0 };
            Check("fix: lines touching arcs are not moved toward them", false, Fixed(arc).Fixes.Any(f => f.TargetId == "C"));

            // Plan id follows the fixes
            Check("fix: plan id changes with the fix", true, cornerPlan.PlanId != stubPlan.PlanId);
            Check("fix: same input gives the same plan id", Fixed(corner).PlanId, cornerPlan.PlanId);

            // Random pulled-back ends (5..45 mm) are restored exactly and leave nothing
            var r = new Random(20261213);
            int notRestored = 0, notClean = 0;
            for (int n = 0; n < 200; n++)
            {
                var ring = Ring("R", RandomOutline(r, 2 + r.Next(5)));
                var original = ring.Select(s => new { s.Id, Start = (double[])s.Start.Clone(), End = (double[])s.End.Clone() }).ToList();
                int k = r.Next(ring.Count);
                double cut = 5 + r.Next(0, 41);
                double[] a = ring[k].Start, b = ring[k].End;
                double len = Dist(a, b);
                ring[k].End = new[] { b[0] + (a[0] - b[0]) * cut / len, b[1] + (a[1] - b[1]) * cut / len };
                var plan = Fixed(ring);
                if (plan.After.Issues.Count > 0) notClean++;
                var fixedRing = AreaLineFix.Apply(ring, plan.Fixes);
                for (int i = 0; i < fixedRing.Count; i++)
                    if (Dist(fixedRing[i].Start, original[i].Start) > 0.01 || Dist(fixedRing[i].End, original[i].End) > 0.01) { notRestored++; break; }
            }
            Check("fix: random pulled-back ends leave no issue", 0, notClean);
            Check("fix: random pulled-back ends are restored exactly", 0, notRestored);
        }

        private static void Parsing()
        {
            Func<string, AreaDecomposer.ParsedFormula> parse = t => AreaDecomposer.ParseFormula(t, 3, 2);
            var own = AreaDecomposer.BuildFormula(Split(Loops(Chamfered)).Pieces, 3, 2);
            Check("round trip", own.TotalM2, parse(own.Text).RecomputedTotalM2);
            Check("round trip allowance", own.RoundingAllowanceM2, parse(own.Text).RoundingAllowanceM2);
            var wrong = parse("(2×3)+(1×1)=7.5");
            Check("wrong stated total: stated", 7.5m, wrong.StatedTotalM2);
            Check("wrong stated total: recomputed", 7m, wrong.RecomputedTotalM2);
            Check("ascii operators", 8m, parse("2x3 + (2*2/2) = 8.00 m2").RecomputedTotalM2);
            Check("blank", "empty", parse("  ").Status);
            Check("unknown term", "unparsable", parse("(2×3)+(π×1)=9.14").Status);
            Check("trapezoid term", 10m, parse("((2+3)×4÷2)=10").RecomputedTotalM2);
            Check("trapezoid without its outer brackets", "unparsable", parse("(2+3)×4÷2=10").Status);
            Check("no total", "unparsable", parse("(2×3)").Status);
        }
    }
}
