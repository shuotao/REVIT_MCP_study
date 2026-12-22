using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        /// <summary>
        /// Create four exterior elevations (one marker per side) around the rectangle bounded by
        /// two pairs of grids, each looking inward, cropped to the rectangle plus margins,
        /// with optional view template and phase.
        /// </summary>
        private object CreateGridRangeElevations(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            JArray gridToken = parameters["gridNames"] as JArray;
            string typeName = parameters["viewFamilyTypeName"]?.Value<string>();
            int scale = parameters["scale"]?.Value<int>() ?? 100;
            double markerOffsetMm = parameters["markerOffsetMm"]?.Value<double>() ?? 3000.0;
            double sideMarginMm = parameters["sideMarginMm"]?.Value<double>() ?? 1500.0;
            double depthMarginMm = parameters["depthMarginMm"]?.Value<double>() ?? 1500.0;
            double verticalMarginMm = parameters["verticalMarginMm"]?.Value<double>() ?? 1000.0;
            double? bottomZmm = parameters["bottomZmm"]?.Value<double?>();
            double? topZmm = parameters["topZmm"]?.Value<double?>();
            string namePrefix = parameters["namePrefix"]?.Value<string>();
            string phaseName = parameters["phaseName"]?.Value<string>();
            string templateName = parameters["viewTemplateName"]?.Value<string>();
            IdType templateIdValue = parameters["viewTemplateId"]?.Value<IdType>() ?? 0;
            IdType planViewIdValue = parameters["planViewId"]?.Value<IdType>() ?? 0;

            if (gridToken == null || gridToken.Count != 4)
                throw new Exception("gridNames must list exactly 4 grid names: two parallel to X and two parallel to Y, e.g. [\"H\",\"M\",\"16\",\"17\"].");

            Func<double, double> toFt = v => UnitUtils.ConvertToInternalUnits(v, UnitTypeId.Millimeters);
            Func<double, double> mm = v => Math.Round(UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.Millimeters), 1);

            // --- Resolve grids and the rectangle ---
            var allGrids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().ToList();
            var xs = new List<double>(); // positions of grids running along Y (constant X)
            var ys = new List<double>(); // positions of grids running along X (constant Y)
            var xNames = new List<string>();
            var yNames = new List<string>();
            foreach (string name in gridToken.Select(t => t.Value<string>()))
            {
                Grid g = allGrids.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (g == null)
                    throw new Exception($"Grid '{name}' not found.");
                Line line = g.Curve as Line;
                if (line == null)
                    throw new Exception($"Grid '{name}' is not straight.");
                XYZ d = line.Direction;
                if (Math.Abs(d.X) < 1e-3)
                { xs.Add(line.Origin.X); xNames.Add(g.Name); }
                else if (Math.Abs(d.Y) < 1e-3)
                { ys.Add(line.Origin.Y); yNames.Add(g.Name); }
                else
                    throw new Exception($"Grid '{name}' is not orthogonal to the project axes.");
            }
            if (xs.Count != 2 || ys.Count != 2)
                throw new Exception("gridNames must contain two vertical (constant X) and two horizontal (constant Y) grids.");

            double minX = xs.Min(), maxX = xs.Max(), minY = ys.Min(), maxY = ys.Max();
            double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
            var corners = new[]
            {
                new XYZ(minX, minY, 0), new XYZ(maxX, minY, 0),
                new XYZ(maxX, maxY, 0), new XYZ(minX, maxY, 0)
            };

            // --- Vertical extent ---
            double zBottom, zTop;
            string zSource;
            if (bottomZmm.HasValue && topZmm.HasValue)
            {
                zBottom = toFt(bottomZmm.Value);
                zTop = toFt(topZmm.Value);
                zSource = "explicit";
            }
            else
            {
                var cats = new List<BuiltInCategory>
                {
                    BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs,
                    BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns,
                    BuiltInCategory.OST_StructuralFraming
                };
                var boxes = new FilteredElementCollector(doc)
                    .WherePasses(new ElementMulticategoryFilter(cats))
                    .WhereElementIsNotElementType()
                    .Select(e => e.get_BoundingBox(null))
                    .Where(b => b != null && b.Min.X < maxX && b.Max.X > minX && b.Min.Y < maxY && b.Max.Y > minY)
                    .ToList();
                if (boxes.Count == 0)
                    throw new Exception("No walls/floors/roofs/columns found inside the grid rectangle; pass bottomZmm and topZmm.");
                zBottom = bottomZmm.HasValue ? toFt(bottomZmm.Value) : boxes.Min(b => b.Min.Z);
                zTop = topZmm.HasValue ? toFt(topZmm.Value) : boxes.Max(b => b.Max.Z);
                zSource = $"model elements ({boxes.Count}) inside rectangle";
            }
            double vMargin = toFt(verticalMarginMm);

            // --- Elevation ViewFamilyType ---
            var elevTypes = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .Where(t => t.ViewFamily == ViewFamily.Elevation).ToList();
            ViewFamilyType vft = string.IsNullOrWhiteSpace(typeName)
                ? elevTypes.FirstOrDefault(t => t.Name.IndexOf("Interior", StringComparison.OrdinalIgnoreCase) < 0) ?? elevTypes.FirstOrDefault()
                : elevTypes.FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase));
            if (vft == null)
                throw new Exception($"Elevation ViewFamilyType '{typeName}' not found. Available: {string.Join(", ", elevTypes.Select(t => t.Name))}");

            // --- View template ---
            View template = null;
            if (templateIdValue != 0)
                template = doc.GetElement(templateIdValue.ToElementId()) as View;
            else if (!string.IsNullOrWhiteSpace(templateName))
                template = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                    .FirstOrDefault(v => v.IsTemplate && string.Equals(v.Name, templateName, StringComparison.Ordinal));
            if ((templateIdValue != 0 || !string.IsNullOrWhiteSpace(templateName)) && (template == null || !template.IsTemplate))
                throw new Exception("View template not found.");

            // --- Phase ---
            Phase phase = null;
            if (!string.IsNullOrWhiteSpace(phaseName))
            {
                phase = doc.Phases.Cast<Phase>().FirstOrDefault(p => string.Equals(p.Name, phaseName, StringComparison.Ordinal));
                if (phase == null)
                    throw new Exception($"Phase '{phaseName}' not found. Available: {string.Join(", ", doc.Phases.Cast<Phase>().Select(p => p.Name))}");
            }

            // --- Host floor plan ---
            ViewPlan plan = null;
            if (planViewIdValue != 0)
                plan = doc.GetElement(planViewIdValue.ToElementId()) as ViewPlan;
            if (plan == null)
                plan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null)
                    .OrderBy(v => Math.Abs(v.GenLevel.Elevation - zBottom))
                    .ThenBy(v => v.Id.GetIdValue())
                    .FirstOrDefault();
            if (plan == null || plan.ViewType != ViewType.FloorPlan)
                throw new Exception("No floor plan available to host the elevation markers; pass planViewId.");
            double markerZ = plan.GenLevel?.Elevation ?? zBottom;

            // --- Four sides: facade name, marker position, look direction ---
            if (string.IsNullOrWhiteSpace(namePrefix))
                namePrefix = $"{string.Join("-", yNames)}_{string.Join("-", xNames)}_";
            double off = toFt(markerOffsetMm);
            var sides = new[]
            {
                new { Facade = "北向立面", Point = new XYZ(cx, maxY + off, markerZ), Look = new XYZ(0, -1, 0) },
                new { Facade = "南向立面", Point = new XYZ(cx, minY - off, markerZ), Look = new XYZ(0, 1, 0) },
                new { Facade = "東向立面", Point = new XYZ(maxX + off, cy, markerZ), Look = new XYZ(-1, 0, 0) },
                new { Facade = "西向立面", Point = new XYZ(minX - off, cy, markerZ), Look = new XYZ(1, 0, 0) },
            };

            var existingNames = new HashSet<string>(
                new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name),
                StringComparer.OrdinalIgnoreCase);
            var names = sides.Select(s => namePrefix + s.Facade).ToList();
            var conflicts = names.Where(existingNames.Contains).ToList();

            var summary = new
            {
                Grids = new { X = xNames, Y = yNames },
                RectangleMm = new { MinX = mm(minX), MaxX = mm(maxX), MinY = mm(minY), MaxY = mm(maxY), WidthX = mm(maxX - minX), DepthY = mm(maxY - minY) },
                ZRangeMm = new { Bottom = mm(zBottom - vMargin), Top = mm(zTop + vMargin), Source = zSource },
                HostPlan = new { Id = plan.Id.GetIdValue(), plan.Name },
                ViewFamilyType = vft.Name,
                ViewTemplate = template?.Name,
                Phase = phase?.Name,
                Scale = scale,
                PlannedNames = names,
                NameConflicts = conflicts
            };

            if (dryRun)
                return new { DryRun = true, Plan = summary };
            if (conflicts.Count > 0)
                throw new Exception("View names already exist: " + string.Join(", ", conflicts));

            var created = new List<object>();
            using (Transaction tx = TransactionHelper.Begin(doc, "Create grid range elevations"))
            {
                tx.Start();
                for (int s = 0; s < sides.Length; s++)
                {
                    var side = sides[s];
                    ElevationMarker marker = ElevationMarker.CreateElevationMarker(doc, vft.Id, side.Point, scale);
                    ViewSection view = marker.CreateElevation(doc, plan.Id, 0);
                    doc.Regenerate();

                    // ViewDirection points toward the viewer, i.e. opposite the look direction.
                    XYZ wanted = side.Look.Negate();
                    XYZ current = FlattenElevationDirection(view.ViewDirection);
                    double angle = Math.Atan2(current.X * wanted.Y - current.Y * wanted.X,
                                              current.X * wanted.X + current.Y * wanted.Y);
                    if (Math.Abs(angle) > 1e-9)
                    {
                        ElementTransformUtils.RotateElement(doc, marker.Id,
                            Line.CreateBound(side.Point, side.Point + XYZ.BasisZ), angle);
                        doc.Regenerate();
                    }

                    view.Name = names[s];
                    var notes = new List<string>();
                    if (template != null)
                        view.ViewTemplateId = template.Id;
                    else
                        view.Scale = scale;

                    if (phase != null)
                    {
                        Parameter p = view.get_Parameter(BuiltInParameter.VIEW_PHASE);
                        if (p != null && !p.IsReadOnly) p.Set(phase.Id);
                        else notes.Add("Phase is controlled by the view template; not changed.");
                    }
                    doc.Regenerate();

                    BoundingBoxXYZ crop = view.CropBox;
                    Transform inv = crop.Transform.Inverse;
                    var local = corners.Select(c => inv.OfPoint(new XYZ(c.X, c.Y, side.Point.Z))).ToList();
                    double side_ = toFt(sideMarginMm);
                    double lMinX = local.Min(p => p.X) - side_;
                    double lMaxX = local.Max(p => p.X) + side_;
                    double lMinY = inv.OfPoint(new XYZ(side.Point.X, side.Point.Y, zBottom)).Y - vMargin;
                    double lMaxY = inv.OfPoint(new XYZ(side.Point.X, side.Point.Y, zTop)).Y + vMargin;
                    double depth = local.Max(p => -p.Z) + toFt(depthMarginMm);

                    view.CropBoxActive = true;
                    view.CropBoxVisible = true;
                    view.CropBox = new BoundingBoxXYZ
                    {
                        Transform = crop.Transform,
                        Min = new XYZ(lMinX, lMinY, crop.Min.Z),
                        Max = new XYZ(lMaxX, lMaxY, crop.Max.Z)
                    };

                    try
                    {
                        Parameter clip = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
                        if (clip != null && !clip.IsReadOnly) clip.Set(2);
                        Parameter far = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                        if (far != null && !far.IsReadOnly) far.Set(depth);
                        else notes.Add("Far clip offset is read-only (likely controlled by view template).");
                    }
                    catch (Exception ex) { notes.Add(ex.Message); }

                    ElementId phaseNow = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;
                    XYZ dir = view.ViewDirection;
                    created.Add(new
                    {
                        ViewId = view.Id.GetIdValue(),
                        ViewName = view.Name,
                        MarkerId = marker.Id.GetIdValue(),
                        LooksTowardX = Math.Round(-dir.X, 3),
                        LooksTowardY = Math.Round(-dir.Y, 3),
                        CropWidthMm = mm(lMaxX - lMinX),
                        CropHeightMm = mm(lMaxY - lMinY),
                        FarClipMm = mm(depth),
                        Scale = view.Scale,
                        Phase = (doc.GetElement(phaseNow) as Phase)?.Name,
                        Notes = notes
                    });
                }
                tx.Commit();
            }

            return new { DryRun = false, Plan = summary, CreatedCount = created.Count, Created = created };
        }
    }
}
