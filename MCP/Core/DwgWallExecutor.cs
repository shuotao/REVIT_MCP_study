using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Core
{
    public static class DwgWallExecutor
    {
        const double MmFt = 1.0 / 304.8;

        public static object CreateWallsFromDwg(Document doc, JObject parameters)
        {
            var layerName = parameters["layerName"]?.ToString();
            if (string.IsNullOrEmpty(layerName)) throw new Exception("layerName is required");

            var baseLevelName = parameters["baseLevel"]?.ToString();
            if (string.IsNullOrEmpty(baseLevelName)) throw new Exception("baseLevel is required");

            var wallTypeName = parameters["wallTypeName"]?.ToString();

            var vp = doc.ActiveView as ViewPlan;
            if (vp == null) throw new Exception("請在平面視圖中執行");

            Level baseLevel = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == baseLevelName);
            if (baseLevel == null) throw new Exception("找不到指定的底部樓層: " + baseLevelName);

            WallType wType = null;
            if (!string.IsNullOrEmpty(wallTypeName))
            {
                wType = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(w => w.Name == wallTypeName);
                if (wType == null) throw new Exception("找不到指定的牆壁類型: " + wallTypeName);
            }
            else
            {
                wType = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault();
            }

            var cads = new FilteredElementCollector(doc, vp.Id).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();
            if (cads.Count == 0) throw new Exception("視圖中找不到任何 CAD");

            List<Line> allLines = new List<Line>();
            var opts = new Options { ComputeReferences = true, View = vp };

            foreach (var cad in cads)
            {
                var ge = cad.get_Geometry(opts);
                if (ge == null) continue;
                foreach (var go in ge)
                {
                    var gi = go as GeometryInstance;
                    if (gi == null) continue;
                    var instGeom = gi.GetInstanceGeometry();
                    foreach (var igo in instGeom)
                    {
                        if (igo is Line line)
                        {
                            var gc = igo.GraphicsStyleId;
                            if (gc != ElementId.InvalidElementId)
                            {
                                var style = doc.GetElement(gc) as GraphicsStyle;
                                if (style != null && style.GraphicsStyleCategory.Name.Equals(layerName, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (line.Length > 0.5 * MmFt)
                                        allLines.Add(line);
                                }
                            }
                        }
                        else if (igo is PolyLine pl)
                        {
                            var gc = igo.GraphicsStyleId;
                            if (gc != ElementId.InvalidElementId)
                            {
                                var style = doc.GetElement(gc) as GraphicsStyle;
                                if (style != null && style.GraphicsStyleCategory.Name.Equals(layerName, StringComparison.OrdinalIgnoreCase))
                                {
                                    var pts = pl.GetCoordinates();
                                    for (int i = 0; i < pts.Count - 1; i++)
                                    {
                                        if (pts[i].DistanceTo(pts[i + 1]) > 0.5 * MmFt)
                                            allLines.Add(Line.CreateBound(pts[i], pts[i + 1]));
                                    }
                                }
                            }
                        }
                    }
                }
            }

            List<Curve> centerlines = new List<Curve>();
            HashSet<int> used = new HashSet<int>();

            for (int i = 0; i < allLines.Count; i++)
            {
                if (used.Contains(i)) continue;
                var l1 = allLines[i];
                var dir1 = l1.Direction.Normalize();

                int bestPair = -1;
                double minDist = double.MaxValue;

                for (int j = i + 1; j < allLines.Count; j++)
                {
                    if (used.Contains(j)) continue;
                    var l2 = allLines[j];
                    var dir2 = l2.Direction.Normalize();

                    if (Math.Abs(dir1.CrossProduct(dir2).GetLength()) < 0.05)
                    {
                        Line unboundL2 = Line.CreateUnbound(l2.GetEndPoint(0), dir2);
                        var projRes = unboundL2.Project(l1.GetEndPoint(0));
                        if (projRes != null)
                        {
                            double dist = projRes.Distance;
                            if (dist > 50 * MmFt && dist < 1000 * MmFt)
                            {
                                if (dist < minDist)
                                {
                                    minDist = dist;
                                    bestPair = j;
                                }
                            }
                        }
                    }
                }

                if (bestPair != -1)
                {
                    used.Add(i);
                    used.Add(bestPair);
                    var l2 = allLines[bestPair];

                    Line unboundL2 = Line.CreateUnbound(l2.GetEndPoint(0), l2.Direction);
                    XYZ pt1 = l1.GetEndPoint(0);
                    XYZ pt2 = l1.GetEndPoint(1);

                    var res1 = unboundL2.Project(pt1);
                    var res2 = unboundL2.Project(pt2);

                    if (res1 != null && res2 != null)
                    {
                        XYZ cp1 = (pt1 + res1.XYZPoint) / 2.0;
                        XYZ cp2 = (pt2 + res2.XYZPoint) / 2.0;

                        double z = baseLevel.ProjectElevation;
                        cp1 = new XYZ(cp1.X, cp1.Y, z);
                        cp2 = new XYZ(cp2.X, cp2.Y, z);

                        if (cp1.DistanceTo(cp2) > 0.5 * MmFt)
                        {
                            centerlines.Add(Line.CreateBound(cp1, cp2));
                        }
                    }
                }
            }

            double maxGap = 6500 * MmFt; // 6.5 meters gap tolerance
            List<Curve> mergedCenterlines = MergeCollinearLines(centerlines, maxGap);

            int created = 0;
            using (Transaction t = new Transaction(doc, "Create DWG Walls"))
            {
                t.Start();
                foreach (var curve in mergedCenterlines)
                {
                    try
                    {
                        var wall = Wall.Create(doc, curve, wType.Id, baseLevel.Id, 3000 * MmFt, 0, false, false);
                        if (wall != null) created++;
                    }
                    catch { }
                }
                t.Commit();
            }

            JObject result = new JObject();
            result["created"] = created;
            result["totalLinesFound"] = allLines.Count;
            result["pairedCenterlines"] = centerlines.Count;
            result["mergedCenterlines"] = mergedCenterlines.Count;
            result["layer"] = layerName;
            return result;
        }

        private static List<Curve> MergeCollinearLines(List<Curve> centerlines, double maxGap)
        {
            List<Curve> merged = new List<Curve>();
            if (centerlines.Count == 0) return merged;

            List<Line> lines = centerlines.OfType<Line>().ToList();
            bool[] used = new bool[lines.Count];

            for (int i = 0; i < lines.Count; i++)
            {
                if (used[i]) continue;
                Line currentL = lines[i];
                XYZ dir = currentL.Direction.Normalize();
                
                // Collect all collinear lines
                List<Line> group = new List<Line>();
                group.Add(currentL);
                used[i] = true;

                for (int j = i + 1; j < lines.Count; j++)
                {
                    if (used[j]) continue;
                    Line otherL = lines[j];
                    XYZ dir2 = otherL.Direction.Normalize();
                    
                    if (Math.Abs(dir.CrossProduct(dir2).GetLength()) < 0.05)
                    {
                        Line unbound = Line.CreateUnbound(currentL.GetEndPoint(0), dir);
                        var proj = unbound.Project(otherL.GetEndPoint(0));
                        if (proj != null && proj.Distance < 0.5 * MmFt) // Within 0.5mm distance to the infinite line
                        {
                            group.Add(otherL);
                            used[j] = true;
                        }
                    }
                }

                if (group.Count == 1)
                {
                    merged.Add(group[0]);
                    continue;
                }

                // Project all endpoints onto the unbound line to get 1D coordinates
                Line baseUnbound = Line.CreateUnbound(group[0].GetEndPoint(0), dir);
                
                List<Tuple<double, double>> segments = new List<Tuple<double, double>>();
                foreach (var l in group)
                {
                    var p1 = baseUnbound.Project(l.GetEndPoint(0));
                    var p2 = baseUnbound.Project(l.GetEndPoint(1));
                    if (p1 != null && p2 != null)
                    {
                        double t1 = p1.Parameter;
                        double t2 = p2.Parameter;
                        segments.Add(Tuple.Create(Math.Min(t1, t2), Math.Max(t1, t2)));
                    }
                }

                // Sort segments by start parameter
                segments = segments.OrderBy(s => s.Item1).ToList();

                // Merge overlapping or close segments
                List<Tuple<double, double>> mergedSegments = new List<Tuple<double, double>>();
                var currentSeg = segments[0];

                for (int k = 1; k < segments.Count; k++)
                {
                    var nextSeg = segments[k];
                    // If gap is smaller than maxGap, merge them
                    if (nextSeg.Item1 - currentSeg.Item2 <= maxGap)
                    {
                        currentSeg = Tuple.Create(currentSeg.Item1, Math.Max(currentSeg.Item2, nextSeg.Item2));
                    }
                    else
                    {
                        mergedSegments.Add(currentSeg);
                        currentSeg = nextSeg;
                    }
                }
                mergedSegments.Add(currentSeg);

                // Convert merged parameters back to Lines
                foreach (var seg in mergedSegments)
                {
                    XYZ start = baseUnbound.Evaluate(seg.Item1, false);
                    XYZ end = baseUnbound.Evaluate(seg.Item2, false);
                    if (start.DistanceTo(end) > 0.5 * MmFt)
                    {
                        merged.Add(Line.CreateBound(start, end));
                    }
                }
            }

            return merged;
        }
    }
}
