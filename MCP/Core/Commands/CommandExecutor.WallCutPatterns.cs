using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// set_wall_type_cut_patterns: give every Basic Wall type found in one floor plan view (and created in one
    /// phase) its own deterministic Drafting cut-foreground hatch, applied through duplicated materials on the
    /// type's principal body layer(s).
    ///
    /// Decisions (also documented in domain/revit-fill-pattern-conversion.md section 5):
    /// - Principal layers: every non-membrane Structure layer; if none, every non-membrane layer inside the core
    ///   boundary; if none, the thickest non-membrane layer(s). Finish/substrate/thermal layers keep their
    ///   original materials so the plan still reads as the source build-up.
    /// - Source materials are never edited. Each principal material is duplicated as
    ///   "{source}__WallCut_P{NN}" (Material.Duplicate keeps appearance/physical/thermal assets, identity,
    ///   shading and surface patterns); only cut foreground pattern/color change, and a solid-fill cut
    ///   background is cleared because it would hide the hatch. A &lt;By Category&gt; layer resolves to the Walls
    ///   category material first.
    /// - Type isolation: a type is edited in place only when every instance in the document is a target
    ///   wall and the document has no stacked wall types (their member types are not visible through the API).
    ///   Otherwise it is duplicated as "{type}__WallCut" and only the target walls are moved onto it.
    /// - Pattern indices are allocated lowest-unused across the whole document, in ordinal type-name order,
    ///   so reruns, other floors, and already-processed types keep their hatch and never collide.
    /// - Any blocker (grouped walls that would need a type change, stacked wall members, checkout conflicts,
    ///   name collisions, palette exhausted) stops the run before a transaction opens. Everything else runs in
    ///   one transaction that rolls back completely on any error.
    /// </summary>
    public partial class CommandExecutor
    {
        private const string WallCutTypeSuffix = "__WallCut";
        private const string WallCutMaterialMarker = "__WallCut_P";
        private static readonly Regex WallCutMaterialRegex =
            new Regex(@"__WallCut_P(\d{2})$", RegexOptions.CultureInvariant);
        private const double WallCutLengthTolFt = 1e-6;
        private const double WallCutMinPaperSpacingMm = 1.5;

        private sealed class WallCutHatchSpec
        {
            public int Index;
            public string Label;
            // each grid: { angleDeg, paperSpacingMm } or { angleDeg, paperSpacingMm, dashMm, gapMm }
            public double[][] Grids;
            public string PatternName { get { return "MCP_WallCut_P" + Index.ToString("00") + "_" + Label; } }
        }

        // Ordered for print legibility: the most mutually distinct FORMS come first.
        // Allocation skips any spec whose form (line angles + dashed/solid, spacing ignored) is already in use,
        // so spacing-only variants (e.g. Diag45_1.5mm vs Diag45_3.0mm) are never given to two different types.
        // Paper spacing never drops below 1.5 mm.
        private static readonly WallCutHatchSpec[] WallCutPalette =
        {
            WallCutSpec(1, "Diag45_1.5mm", new[] { 45.0, 1.5 }),
            WallCutSpec(2, "Diag135_1.5mm", new[] { 135.0, 1.5 }),
            WallCutSpec(3, "Cross45_2.0mm", new[] { 45.0, 2.0 }, new[] { 135.0, 2.0 }),
            WallCutSpec(13, "Grid_2.0mm", new[] { 0.0, 2.0 }, new[] { 90.0, 2.0 }),
            WallCutSpec(15, "Horiz_1.5mm", new[] { 0.0, 1.5 }),
            WallCutSpec(16, "Vert_1.5mm", new[] { 90.0, 1.5 }),
            WallCutSpec(14, "Tri_3.0mm", new[] { 0.0, 3.0 }, new[] { 60.0, 3.0 }, new[] { 120.0, 3.0 }),
            WallCutSpec(11, "Dash45_2.0mm", new[] { 45.0, 2.0, 1.5, 0.75 }),
            WallCutSpec(12, "Dash135_2.0mm", new[] { 135.0, 2.0, 1.5, 0.75 }),
            WallCutSpec(17, "Cross30_2.0mm", new[] { 30.0, 2.0 }, new[] { 120.0, 2.0 }),
            WallCutSpec(18, "Cross60_2.0mm", new[] { 60.0, 2.0 }, new[] { 150.0, 2.0 }),
            WallCutSpec(22, "TriRotated_3.0mm", new[] { 30.0, 3.0 }, new[] { 90.0, 3.0 }, new[] { 150.0, 3.0 }),
            WallCutSpec(19, "Dash30_2.0mm", new[] { 30.0, 2.0, 1.5, 0.75 }),
            WallCutSpec(20, "Dash60_2.0mm", new[] { 60.0, 2.0, 1.5, 0.75 }),
            WallCutSpec(7, "Diag30_2.0mm", new[] { 30.0, 2.0 }),
            WallCutSpec(8, "Diag60_2.0mm", new[] { 60.0, 2.0 }),
            WallCutSpec(9, "Diag120_2.0mm", new[] { 120.0, 2.0 }),
            WallCutSpec(10, "Diag150_2.0mm", new[] { 150.0, 2.0 }),
            WallCutSpec(4, "Diag45_3.0mm", new[] { 45.0, 3.0 }),
            WallCutSpec(5, "Diag135_3.0mm", new[] { 135.0, 3.0 }),
            WallCutSpec(6, "Cross45_3.5mm", new[] { 45.0, 3.5 }, new[] { 135.0, 3.5 }),
            WallCutSpec(21, "Grid_3.5mm", new[] { 0.0, 3.5 }, new[] { 90.0, 3.5 }),
            WallCutSpec(23, "Horiz_3.0mm", new[] { 0.0, 3.0 }),
            WallCutSpec(24, "Vert_3.0mm", new[] { 90.0, 3.0 }),
        };

        private static readonly WallCutHatchSpec WallCutConcrete =
            WallCutSpec(90, "Concrete", new[] { 0.0, 2.7, 0.45, 2.2 },
                new[] { 60.0, 3.1, 0.65, 2.6 }, new[] { 120.0, 2.3, 0.35, 2.6 });

        /// <summary>Hatch form key ignoring spacing/density/colour: sorted line angles (mod 180) with a dashed flag; solid fill = "Solid".</summary>
        internal static string WallCutFormKey(FillPattern fp)
        {
            if (fp == null) return null;
            if (fp.IsSolidFill) return "Solid";
            var parts = fp.GetFillGrids()
                .Select(g => WallCutAngleKey(g.Angle * 180.0 / Math.PI) + (g.GetSegments().Count > 0 ? "d" : ""))
                .Distinct().OrderBy(x => x, StringComparer.Ordinal);
            return string.Join("|", parts);
        }

        private static string WallCutFormKey(WallCutHatchSpec spec)
        {
            return string.Join("|", spec.Grids
                .Select(g => WallCutAngleKey(g[0]) + (g.Length >= 4 ? "d" : ""))
                .Distinct().OrderBy(x => x, StringComparer.Ordinal));
        }

        private static string WallCutAngleKey(double deg)
        {
            int a = (int)Math.Round(deg) % 180;
            if (a < 0) a += 180;
            return a.ToString("000");
        }

        private static WallCutHatchSpec GetWallCutSpec(int index)
        {
            return index == WallCutConcrete.Index ? WallCutConcrete : WallCutPalette.FirstOrDefault(s => s.Index == index);
        }

        private static WallCutHatchSpec WallCutSpec(int index, string label, params double[][] grids)
        {
            return new WallCutHatchSpec { Index = index, Label = label, Grids = grids };
        }

        private sealed class WallCutLayerPlan
        {
            public int Index;
            public bool Principal;
            public ElementId SourceMaterialId = ElementId.InvalidElementId; // as stored on the layer
            public Material SourceMaterial;                                  // resolved (by-category aware)
            public bool ByCategory;
            public string NewMaterialName;
            public Material ExistingNewMaterial;
            public ElementId ResultMaterialId = ElementId.InvalidElementId;
            public string MaterialAction;
        }

        private sealed class WallCutTypePlan
        {
            public WallType SourceType;
            public List<Wall> Walls = new List<Wall>();
            public string Mode;          // AlreadyApplied | InPlace | Isolate | ReuseIsolated | Blocked
            public string ModeReason;
            public int OutsideScopeInstances;
            public List<IdType> GroupedWallIds = new List<IdType>();
            public string PrincipalRule;
            public List<WallCutLayerPlan> Layers = new List<WallCutLayerPlan>();
            public int PatternIndex;
            public WallType TargetType;
            public string TargetTypeName;
            public ElementId PatternId = ElementId.InvalidElementId;
            public string PatternAction;
        }

        private object SetWallTypeCutPatterns(JObject parameters)
        {
            var uiDoc = _uiApp.ActiveUIDocument
                ?? throw new InvalidOperationException("No active Revit document.");
            Document doc = uiDoc.Document;
            if (doc.IsFamilyDocument)
                throw new InvalidOperationException("set_wall_type_cut_patterns requires a project document, not a family document.");

            // Custom mode has its own scope inputs (viewIds/wallIds/wallTypeIds, optional phase); see CommandExecutor.WallCustomCut.cs.
            JToken earlyMode = parameters["patternMode"];
            if (earlyMode != null && earlyMode.Type == JTokenType.String && earlyMode.Value<string>() == "Custom")
                return SetWallTypeCustomCutPatterns(doc, parameters);

            JToken viewToken = parameters["viewId"];
            if (viewToken == null || viewToken.Type != JTokenType.Integer || viewToken.Value<IdType>() <= 0)
                throw new ArgumentException("viewId is required and must be a positive integer floor plan view ID.");
            JToken phaseToken = parameters["phaseName"];
            if (phaseToken == null || phaseToken.Type != JTokenType.String || string.IsNullOrEmpty(phaseToken.Value<string>()))
                throw new ArgumentException("phaseName is required and must be the exact Phase Created name.");
            string phaseName = phaseToken.Value<string>();
            JToken dryToken = parameters["dryRun"];
            bool dryRun = dryToken == null || dryToken.Type == JTokenType.Null || dryToken.Value<bool>();
            JToken modeToken = parameters["patternMode"];
            string patternMode = modeToken == null || modeToken.Type == JTokenType.Null ? "Hatch" : modeToken.Type == JTokenType.String ? modeToken.Value<string>() : null;
            if (patternMode != "Hatch" && patternMode != "GraySolid" && patternMode != "Concrete")
                throw new ArgumentException("patternMode must be 'Hatch', 'GraySolid', 'Concrete', or 'Custom'.");
            bool concrete = patternMode == "Concrete";

            var view = doc.GetElement(viewToken.Value<IdType>().ToElementId()) as ViewPlan;
            if (view == null || view.IsTemplate || view.ViewType != ViewType.FloorPlan)
                throw new ArgumentException($"viewId {viewToken} is not a floor plan view.");

            Phase phase = doc.Phases.Cast<Phase>()
                .FirstOrDefault(p => string.Equals(p.Name, phaseName, StringComparison.Ordinal));
            if (phase == null)
            {
                string available = string.Join(", ", doc.Phases.Cast<Phase>().Select(p => "'" + p.Name + "'"));
                throw new ArgumentException($"No phase is named exactly '{phaseName}'. Available phases: {available}.");
            }

            if (patternMode == "GraySolid")
                return SetWallTypeGraySolid(doc, view, phase, dryRun);

            var blockers = new List<string>();
            var warnings = new List<string>();

            // ---------- Scope ----------
            List<Wall> wallsInView = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Wall)).Cast<Wall>().ToList();
            List<Wall> basicInView = wallsInView
                .Where(w => w.WallType != null && w.WallType.Kind == WallKind.Basic).ToList();
            List<Wall> scoped = basicInView.Where(w => w.CreatedPhaseId == phase.Id &&
                (!concrete || Regex.IsMatch(w.WallType.Name, @"^RC(?:[-\s]|牆|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))).ToList();
            List<Wall> stackedMembers = scoped.Where(w => w.IsStackedWallMember).ToList();
            List<Wall> targets = scoped.Where(w => !w.IsStackedWallMember).ToList();
            var targetIds = new HashSet<IdType>(targets.Select(w => w.Id.GetIdValue()));

            if (stackedMembers.Count > 0)
            {
                blockers.Add($"{stackedMembers.Count} scoped wall(s) are stacked wall members; their type is owned by the stacked wall type and cannot be changed per instance: "
                    + string.Join(", ", stackedMembers.Select(w => w.Id.GetIdValue())));
            }

            // ---------- Document-wide context ----------
            List<Wall> allWalls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();
            Dictionary<IdType, List<Wall>> usersByType = allWalls
                .GroupBy(w => w.GetTypeId().GetIdValue())
                .ToDictionary(g => g.Key, g => g.ToList());
            List<WallType> allWallTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().ToList();
            bool docHasStackedTypes = allWallTypes.Any(t => t.Kind == WallKind.Stacked);
            ILookup<string, WallType> wallTypesByName = allWallTypes.ToLookup(t => t.Name, StringComparer.Ordinal);
            List<Material> allMaterials = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
            ILookup<string, Material> materialsByName = allMaterials.ToLookup(m => m.Name, StringComparer.Ordinal);
            var usedIndices = new HashSet<int>();
            foreach (Material m in allMaterials)
            {
                Match match = WallCutMaterialRegex.Match(m.Name);
                if (match.Success) usedIndices.Add(int.Parse(match.Groups[1].Value));
            }
            Category wallsCategory = Category.GetCategory(doc, BuiltInCategory.OST_Walls);
            Material wallsCategoryMaterial = wallsCategory?.Material;
            FillPatternElement concretePattern = concrete
                ? new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                    .Where(p => p.GetFillPattern().Target == FillPatternTarget.Drafting)
                    .FirstOrDefault(p => new[] { "Concrete", "AR-CONC", "混凝土" }.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                : null;

            // ---------- Per-type plan ----------
            List<WallCutTypePlan> plans = targets
                .GroupBy(w => w.GetTypeId().GetIdValue())
                .Select(g => new WallCutTypePlan
                {
                    SourceType = (WallType)doc.GetElement(g.Key.ToElementId()),
                    Walls = g.OrderBy(w => w.Id.GetIdValue()).ToList()
                })
                .OrderBy(p => p.SourceType.Name, StringComparer.Ordinal)
                .ThenBy(p => p.SourceType.Id.GetIdValue())
                .ToList();

            foreach (WallCutTypePlan plan in plans)
            {
                WallType type = plan.SourceType;
                CompoundStructure cs = type.GetCompoundStructure();
                if (cs == null || cs.LayerCount == 0)
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}) has no compound structure.");
                    continue;
                }

                string rule;
                List<int> principal = SelectWallCutPrincipalLayers(cs, out rule);
                plan.PrincipalRule = rule;
                for (int i = 0; i < cs.LayerCount; i++)
                {
                    ElementId matId = cs.GetMaterialId(i);
                    bool byCategory = matId == ElementId.InvalidElementId;
                    plan.Layers.Add(new WallCutLayerPlan
                    {
                        Index = i,
                        Principal = principal.Contains(i),
                        SourceMaterialId = matId,
                        ByCategory = byCategory,
                        SourceMaterial = byCategory ? wallsCategoryMaterial : doc.GetElement(matId) as Material
                    });
                }
                if (principal.Count == 0)
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}) has no layer with thickness to hatch.");
                    continue;
                }

                int existingIndex;
                string stateProblem;
                if (TryGetWallCutState(plan.Layers, out existingIndex, out stateProblem) &&
                    (!concrete || existingIndex == WallCutConcrete.Index))
                {
                    plan.Mode = "AlreadyApplied";
                    plan.ModeReason = "Principal layers already use generated cut-hatch materials; nothing to change.";
                    plan.PatternIndex = existingIndex;
                    plan.TargetType = type;
                    plan.TargetTypeName = type.Name;
                    continue;
                }
                if (stateProblem != null)
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}): {stateProblem}");
                    continue;
                }

                List<Wall> users;
                usersByType.TryGetValue(type.Id.GetIdValue(), out users);
                plan.OutsideScopeInstances = (users ?? new List<Wall>()).Count(w => !targetIds.Contains(w.Id.GetIdValue()));

                string isolatedName = type.Name + (concrete ? "__WallRC" : WallCutTypeSuffix);
                List<WallType> nameHits = wallTypesByName[isolatedName].ToList();
                if (nameHits.Count > 0)
                {
                    WallType candidate = nameHits.FirstOrDefault(t => t.Kind == WallKind.Basic);
                    CompoundStructure candidateCs = candidate?.GetCompoundStructure();
                    int candidateIndex = 0;
                    string candidateProblem = null;
                    bool candidateOk = candidate != null && candidateCs != null
                        && WallCutSameSkeleton(cs, candidateCs)
                        && TryGetWallCutState(BuildLayerPlans(doc, candidateCs, principal, wallsCategoryMaterial), out candidateIndex, out candidateProblem)
                        && (!concrete || candidateIndex == WallCutConcrete.Index);
                    if (!candidateOk)
                    {
                        plan.Mode = "Blocked";
                        blockers.Add($"A wall type named '{isolatedName}' already exists but is not a valid cut-hatch copy of '{type.Name}' (different layer thickness/function, or principal materials not generated). Rename or delete it first.");
                        continue;
                    }
                    plan.Mode = "ReuseIsolated";
                    plan.ModeReason = $"'{isolatedName}' already exists from an earlier run; target walls move onto it so the same source type keeps the same hatch.";
                    plan.TargetType = candidate;
                    plan.TargetTypeName = candidate.Name;
                    plan.PatternIndex = candidateIndex;
                }
                else if (plan.OutsideScopeInstances == 0 && !docHasStackedTypes)
                {
                    plan.Mode = "InPlace";
                    plan.ModeReason = "Every instance of this type in the document is a target wall, so the type itself is edited.";
                    plan.TargetType = type;
                    plan.TargetTypeName = type.Name;
                }
                else
                {
                    plan.Mode = "Isolate";
                    plan.ModeReason = plan.OutsideScopeInstances > 0
                        ? $"{plan.OutsideScopeInstances} instance(s) outside the target scope use this type; a copy is made and only target walls move to it."
                        : "The document has stacked wall types whose member types cannot be inspected through the API; a copy is made so they cannot be affected.";
                    plan.TargetTypeName = isolatedName;
                }

                if (plan.Mode == "Isolate" || plan.Mode == "ReuseIsolated")
                {
                    plan.GroupedWallIds = plan.Walls
                        .Where(w => w.GroupId != ElementId.InvalidElementId)
                        .Select(w => w.Id.GetIdValue()).ToList();
                    if (plan.GroupedWallIds.Count > 0)
                    {
                        blockers.Add($"Wall type '{type.Name}': {plan.GroupedWallIds.Count} target wall(s) are inside groups and would need a type change, which would break group consistency: "
                            + string.Join(", ", plan.GroupedWallIds));
                    }
                }

                if (doc.IsWorkshared)
                {
                    IEnumerable<Element> mustEdit = plan.Mode == "InPlace"
                        ? new Element[] { type }
                        : plan.Walls.Cast<Element>();
                    List<IdType> locked = mustEdit
                        .Where(e => WorksharingUtils.GetCheckoutStatus(doc, e.Id) == CheckoutStatus.OwnedByOtherUser)
                        .Select(e => e.Id.GetIdValue()).ToList();
                    if (locked.Count > 0)
                        blockers.Add($"Wall type '{type.Name}': element(s) owned by another user: {string.Join(", ", locked)}");
                }
            }

            // ---------- Pattern index allocation (deterministic, document-wide distinct) ----------
            foreach (WallCutTypePlan plan in plans.Where(p => p.Mode == "InPlace" || p.Mode == "Isolate"))
            {
                // Distinct FORM, not just distinct index: a spacing-only variant of a used hatch counts as used.
                var usedForms = new HashSet<string>(usedIndices.Select(GetWallCutSpec).Where(x => x != null).Select(x => WallCutFormKey(x)), StringComparer.Ordinal);
                WallCutHatchSpec spec = concrete ? WallCutConcrete : WallCutPalette.FirstOrDefault(s => !usedIndices.Contains(s.Index) && !usedForms.Contains(WallCutFormKey(s)));
                if (spec == null)
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{plan.SourceType.Name}': all {WallCutPalette.Length} print-legible hatch forms are already used in this document (spacing-only variants count as the same form).");
                    continue;
                }
                usedIndices.Add(spec.Index);
                plan.PatternIndex = spec.Index;
            }

            // ---------- Pattern and material plans ----------
            // Already-applied and reused types keep whatever pattern their generated materials carry.
            foreach (WallCutTypePlan plan in plans.Where(p => p.Mode == "AlreadyApplied" || p.Mode == "ReuseIsolated"))
            {
                CompoundStructure targetCs = plan.TargetType?.GetCompoundStructure();
                WallCutLayerPlan firstPrincipal = plan.Layers.FirstOrDefault(l => l.Principal);
                Material generated = targetCs != null && firstPrincipal != null
                    ? doc.GetElement(targetCs.GetMaterialId(firstPrincipal.Index)) as Material
                    : null;
                if (generated != null) plan.PatternId = generated.CutForegroundPatternId;
                plan.PatternAction = "Existing";
            }
            foreach (WallCutTypePlan plan in plans.Where(p => (p.Mode == "InPlace" || p.Mode == "Isolate") && p.PatternIndex > 0))
            {
                WallCutHatchSpec spec = GetWallCutSpec(plan.PatternIndex);
                FillPatternElement drafting = concretePattern ?? FillPatternElement.GetFillPatternElementByName(doc, FillPatternTarget.Drafting, spec.PatternName);
                if (drafting != null)
                {
                    plan.PatternId = drafting.Id;
                    plan.PatternAction = "Reuse";
                }
                else if (FillPatternElement.GetFillPatternElementByName(doc, FillPatternTarget.Model, spec.PatternName) != null)
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"A Model fill pattern is named '{spec.PatternName}'; the Drafting hatch cannot reuse that name.");
                }
                else
                {
                    plan.PatternAction = "Create";
                }

                if (plan.Mode != "InPlace" && plan.Mode != "Isolate") continue;
                foreach (WallCutLayerPlan layer in plan.Layers.Where(l => l.Principal))
                {
                    string baseName = layer.SourceMaterial?.Name ?? "Walls_ByCategory";
                    layer.NewMaterialName = baseName + WallCutMaterialMarker + plan.PatternIndex.ToString("00");
                    layer.ExistingNewMaterial = materialsByName[layer.NewMaterialName].FirstOrDefault();
                    layer.MaterialAction = layer.ExistingNewMaterial != null ? "Reuse"
                        : layer.SourceMaterial != null ? "Duplicate" : "CreateBlank";
                    if (layer.ByCategory)
                    {
                        warnings.Add(layer.SourceMaterial != null
                            ? $"Wall type '{plan.SourceType.Name}' layer {layer.Index} is <By Category>; resolved to Walls category material '{layer.SourceMaterial.Name}'."
                            : $"Wall type '{plan.SourceType.Name}' layer {layer.Index} is <By Category> and the Walls category has no material; a new material with default settings is created.");
                    }
                }
            }

            // ---------- View-level legibility checks ----------
            int scale = view.Scale > 0 ? view.Scale : 100;
            if (view.DetailLevel == ViewDetailLevel.Coarse)
                warnings.Add("The view is at Coarse detail level; Revit shows the type's Coarse Scale Fill Pattern there, not material cut patterns. Use Medium or Fine to see the hatches.");
            if (view.AreGraphicsOverridesAllowed())
            {
                OverrideGraphicSettings catOverride = view.GetCategoryOverrides(new ElementId(BuiltInCategory.OST_Walls));
                if (catOverride.CutForegroundPatternId != ElementId.InvalidElementId)
                    warnings.Add("The view overrides the Walls category cut foreground pattern; the new material hatches will be hidden by it.");
                foreach (ElementId filterId in view.GetFilters())
                {
                    if (view.GetFilterOverrides(filterId).CutForegroundPatternId != ElementId.InvalidElementId)
                        warnings.Add($"View filter '{doc.GetElement(filterId)?.Name}' overrides cut foreground patterns and may hide the hatches on walls it matches.");
                }
            }
            foreach (WallCutTypePlan plan in plans.Where(p => p.PatternIndex > 0 && p.Layers.Any(l => l.Principal)))
            {
                CompoundStructure cs = plan.SourceType.GetCompoundStructure();
                double thinnestMm = plan.Layers.Where(l => l.Principal).Min(l => cs.GetLayerWidth(l.Index)) * 304.8;
                double paperMm = thinnestMm / scale;
                if (paperMm < 2 * WallCutMinPaperSpacingMm)
                    warnings.Add($"Wall type '{plan.SourceType.Name}': principal layer is {paperMm:0.##} mm on paper at 1:{scale}; fewer than two hatch lines may show.");
            }

            int wallsToChange = plans.Where(p => p.Mode == "Isolate" || p.Mode == "ReuseIsolated").Sum(p => p.Walls.Count);
            int wallsViaInPlace = plans.Where(p => p.Mode == "InPlace").Sum(p => p.Walls.Count);
            bool nothingToDo = plans.All(p => p.Mode == "AlreadyApplied");

            if (blockers.Count > 0 || dryRun || nothingToDo)
            {
                return BuildWallCutResult(doc, view, phase, dryRun, applied: false, blockers, warnings, plans,
                    wallsInView.Count, basicInView.Count, scoped.Count, stackedMembers.Count, wallsToChange, wallsViaInPlace, null,
                    blockers.Count > 0 ? "Blocked: nothing was changed. Resolve the blockers and run again."
                    : nothingToDo ? "Every target wall type already carries its cut hatch; nothing to change."
                    : "Dry run: nothing was changed. Run again with dryRun=false to apply.");
            }

            // ---------- Apply: one transaction, all-or-nothing ----------
            var failures = new WallCutStrictFailures();
            using (Transaction t = new Transaction(doc, "Set wall type cut patterns"))
            {
                FailureHandlingOptions options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(failures);
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                try
                {
                    var patternByIndex = new Dictionary<int, ElementId>();
                    foreach (WallCutTypePlan plan in plans.Where(p => p.Mode == "InPlace" || p.Mode == "Isolate"))
                    {
                        if (!patternByIndex.ContainsKey(plan.PatternIndex))
                        {
                            WallCutHatchSpec spec = GetWallCutSpec(plan.PatternIndex);
                            FillPatternElement fpe = concretePattern ?? FillPatternElement.GetFillPatternElementByName(doc, FillPatternTarget.Drafting, spec.PatternName)
                                ?? FillPatternElement.Create(doc, BuildWallCutFillPattern(spec));
                            patternByIndex[plan.PatternIndex] = fpe.Id;
                        }
                        plan.PatternId = patternByIndex[plan.PatternIndex];
                    }

                    var materialByName = new Dictionary<string, Material>(StringComparer.Ordinal);
                    foreach (WallCutTypePlan plan in plans.Where(p => p.Mode == "InPlace" || p.Mode == "Isolate"))
                    {
                        foreach (WallCutLayerPlan layer in plan.Layers.Where(l => l.Principal))
                        {
                            Material mat;
                            if (!materialByName.TryGetValue(layer.NewMaterialName, out mat))
                            {
                                mat = layer.ExistingNewMaterial
                                    ?? (layer.SourceMaterial != null
                                        ? layer.SourceMaterial.Duplicate(layer.NewMaterialName)
                                        : doc.GetElement(Material.Create(doc, layer.NewMaterialName)) as Material);
                                if (mat == null)
                                    throw new InvalidOperationException($"Could not create material '{layer.NewMaterialName}'.");
                                ApplyWallCutGraphics(doc, mat, plan.PatternId);
                                materialByName[layer.NewMaterialName] = mat;
                            }
                            layer.ResultMaterialId = mat.Id;
                        }

                        CompoundStructure sourceCs = plan.SourceType.GetCompoundStructure();
                        WallType target = plan.Mode == "InPlace"
                            ? plan.SourceType
                            : plan.SourceType.Duplicate(plan.TargetTypeName) as WallType;
                        if (target == null)
                            throw new InvalidOperationException($"Could not duplicate wall type '{plan.SourceType.Name}'.");
                        CompoundStructure cs = target.GetCompoundStructure();
                        foreach (WallCutLayerPlan layer in plan.Layers.Where(l => l.Principal))
                            cs.SetMaterialId(layer.Index, layer.ResultMaterialId);
                        target.SetCompoundStructure(cs);
                        if (!WallCutSameSkeleton(sourceCs, target.GetCompoundStructure()))
                            throw new InvalidOperationException($"Layer thickness/function of '{target.Name}' changed unexpectedly; rolled back.");
                        plan.TargetType = target;
                    }

                    foreach (WallCutTypePlan plan in plans.Where(p => p.Mode == "Isolate" || p.Mode == "ReuseIsolated"))
                    {
                        foreach (Wall wall in plan.Walls)
                            wall.WallType = plan.TargetType;
                    }

                    doc.Regenerate();

                    TransactionStatus status = t.Commit();
                    if (status != TransactionStatus.Committed)
                        throw new InvalidOperationException($"Transaction did not commit (status {status}); every change was rolled back. Revit errors: "
                            + (failures.Errors.Count > 0 ? string.Join(" | ", failures.Errors) : "none reported"));
                }
                catch
                {
                    if (t.HasStarted() && !t.HasEnded()) t.RollBack();
                    throw;
                }
            }

            // ---------- Post-commit verification ----------
            int verified = 0;
            var verifyFailures = new List<string>();
            foreach (WallCutTypePlan plan in plans.Where(p => p.TargetType != null))
            {
                foreach (Wall wall in plan.Walls)
                {
                    WallType current = wall.WallType;
                    CompoundStructure cs = current?.GetCompoundStructure();
                    bool ok = current != null && current.Id == plan.TargetType.Id && cs != null
                        && plan.Layers.Where(l => l.Principal).All(l =>
                        {
                            Material m = doc.GetElement(cs.GetMaterialId(l.Index)) as Material;
                            return m != null && WallCutMaterialRegex.IsMatch(m.Name)
                                && ((plan.Mode != "InPlace" && plan.Mode != "Isolate") || m.CutForegroundPatternId == plan.PatternId);
                        });
                    if (ok) verified++;
                    else verifyFailures.Add($"Wall {wall.Id.GetIdValue()} ({plan.SourceType.Name})");
                }
            }

            return BuildWallCutResult(doc, view, phase, dryRun: false, applied: true, blockers, warnings, plans,
                wallsInView.Count, basicInView.Count, scoped.Count, stackedMembers.Count, wallsToChange, wallsViaInPlace,
                new { VerifiedWalls = verified, TargetWalls = plans.Sum(p => p.Walls.Count), Failures = verifyFailures },
                verifyFailures.Count == 0 ? "Applied and verified." : "Applied, but some walls failed verification; see Verification.Failures.");
        }

        /// <summary>Warnings are dropped; any error rolls the whole transaction back instead of letting Revit auto-resolve it.</summary>
        private sealed class WallCutStrictFailures : IFailuresPreprocessor
        {
            public readonly List<string> Errors = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                bool hasError = false;
                foreach (FailureMessageAccessor msg in accessor.GetFailureMessages())
                {
                    if (msg.GetSeverity() == FailureSeverity.Warning)
                    {
                        accessor.DeleteWarning(msg);
                    }
                    else
                    {
                        hasError = true;
                        Errors.Add(msg.GetDescriptionText());
                    }
                }
                return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        /// <summary>Principal body layers: Structure → core boundary → thickest. Membranes and zero-width layers never qualify.</summary>
        private static List<int> SelectWallCutPrincipalLayers(CompoundStructure cs, out string rule)
        {
            var solid = Enumerable.Range(0, cs.LayerCount)
                .Where(i => cs.GetLayerWidth(i) > WallCutLengthTolFt && cs.GetLayerFunction(i) != MaterialFunctionAssignment.Membrane)
                .ToList();
            List<int> structure = solid.Where(i => cs.GetLayerFunction(i) == MaterialFunctionAssignment.Structure).ToList();
            if (structure.Count > 0)
            {
                rule = "Structure layers";
                return structure;
            }
            int first = cs.GetFirstCoreLayerIndex();
            int last = cs.GetLastCoreLayerIndex();
            List<int> core = first >= 0 && last >= first ? solid.Where(i => i >= first && i <= last).ToList() : new List<int>();
            if (core.Count > 0)
            {
                rule = "No Structure layer; layers inside the core boundary";
                return core;
            }
            if (solid.Count == 0)
            {
                rule = "No layer with thickness";
                return new List<int>();
            }
            double max = solid.Max(i => cs.GetLayerWidth(i));
            rule = "No Structure or core layer; thickest layer(s)";
            return solid.Where(i => Math.Abs(cs.GetLayerWidth(i) - max) <= WallCutLengthTolFt).ToList();
        }

        private static List<WallCutLayerPlan> BuildLayerPlans(Document doc, CompoundStructure cs, List<int> principal, Material categoryMaterial)
        {
            return Enumerable.Range(0, cs.LayerCount).Select(i =>
            {
                ElementId id = cs.GetMaterialId(i);
                return new WallCutLayerPlan
                {
                    Index = i,
                    Principal = principal.Contains(i),
                    SourceMaterialId = id,
                    ByCategory = id == ElementId.InvalidElementId,
                    SourceMaterial = id == ElementId.InvalidElementId ? categoryMaterial : doc.GetElement(id) as Material
                };
            }).ToList();
        }

        /// <summary>
        /// True when every principal layer already uses a generated material with one shared palette index.
        /// stateProblem is set when the type is half-processed (some generated, some not, or mixed indices).
        /// </summary>
        private static bool TryGetWallCutState(List<WallCutLayerPlan> layers, out int index, out string stateProblem)
        {
            index = 0;
            stateProblem = null;
            var principal = layers.Where(l => l.Principal).ToList();
            var indices = principal
                .Select(l => l.ByCategory || l.SourceMaterial == null ? null : WallCutMaterialRegex.Match(l.SourceMaterial.Name))
                .Select(m => m != null && m.Success ? int.Parse(m.Groups[1].Value) : 0)
                .ToList();
            int generated = indices.Count(i => i > 0);
            if (generated == 0) return false;
            if (generated == principal.Count && indices.Distinct().Count() == 1)
            {
                index = indices[0];
                return true;
            }
            stateProblem = "principal layers are only partly on generated cut-hatch materials or use different hatches; fix the type manually before rerunning.";
            return false;
        }

        private static bool WallCutSameSkeleton(CompoundStructure a, CompoundStructure b)
        {
            if (a == null || b == null || a.LayerCount != b.LayerCount) return false;
            if (a.GetFirstCoreLayerIndex() != b.GetFirstCoreLayerIndex() || a.GetLastCoreLayerIndex() != b.GetLastCoreLayerIndex()) return false;
            for (int i = 0; i < a.LayerCount; i++)
            {
                if (a.GetLayerFunction(i) != b.GetLayerFunction(i)) return false;
                if (Math.Abs(a.GetLayerWidth(i) - b.GetLayerWidth(i)) > WallCutLengthTolFt) return false;
            }
            return true;
        }

        private static FillPattern BuildWallCutFillPattern(WallCutHatchSpec spec)
        {
            // Drafting patterns are defined in paper space; 1 = ToView host orientation (see FillPatterns.cs).
            var fp = new FillPattern(spec.PatternName, FillPatternTarget.Drafting, (FillPatternHostOrientation)1);
            var grids = new List<FillGrid>();
            foreach (double[] g in spec.Grids)
            {
                var grid = new FillGrid
                {
                    Angle = g[0] * Math.PI / 180.0,
                    Origin = new UV(0, 0),
                    Offset = g[1] / 304.8,
                    Shift = 0
                };
                if (g.Length >= 4)
                {
                    grid.SetSegments(new List<double> { g[2] / 304.8, g[3] / 304.8 });
                    grid.Shift = (g[2] + g[3]) / 2.0 / 304.8;
                }
                grids.Add(grid);
            }
            fp.SetFillGrids(grids);
            return fp;
        }

        /// <summary>Only the cut graphics change; a solid cut background is cleared because it would hide the hatch.</summary>
        private static void ApplyWallCutGraphics(Document doc, Material mat, ElementId patternId)
        {
            mat.CutForegroundPatternId = patternId;
            mat.CutForegroundPatternColor = new Color(0, 0, 0);
            FillPatternElement background = doc.GetElement(mat.CutBackgroundPatternId) as FillPatternElement;
            if (background != null && background.GetFillPattern().IsSolidFill)
                mat.CutBackgroundPatternId = ElementId.InvalidElementId;
        }

        private object BuildWallCutResult(Document doc, ViewPlan view, Phase phase, bool dryRun, bool applied,
            List<string> blockers, List<string> warnings, List<WallCutTypePlan> plans,
            int wallsInView, int basicInView, int scoped, int stackedMembers, int wallsToChange, int wallsViaInPlace,
            object verification, string message)
        {
            return new
            {
                Success = blockers.Count == 0,
                DryRun = dryRun,
                Applied = applied,
                Message = message,
                View = new { Id = view.Id.GetIdValue(), view.Name, view.Scale, DetailLevel = view.DetailLevel.ToString() },
                Phase = new { Id = phase.Id.GetIdValue(), phase.Name },
                Counts = new
                {
                    WallsInView = wallsInView,
                    BasicWallsInView = basicInView,
                    BasicWallsInPhase = scoped,
                    StackedMembersExcluded = stackedMembers,
                    TargetWalls = plans.Sum(p => p.Walls.Count),
                    SourceTypes = plans.Count,
                    TypesAlreadyApplied = plans.Count(p => p.Mode == "AlreadyApplied"),
                    TypesInPlace = plans.Count(p => p.Mode == "InPlace"),
                    TypesIsolated = plans.Count(p => p.Mode == "Isolate"),
                    TypesReusedIsolated = plans.Count(p => p.Mode == "ReuseIsolated"),
                    TypesBlocked = plans.Count(p => p.Mode == "Blocked"),
                    WallsChangingType = wallsToChange,
                    WallsUpdatedThroughTypeEdit = wallsViaInPlace,
                    WallsAlreadyApplied = plans.Where(p => p.Mode == "AlreadyApplied").Sum(p => p.Walls.Count),
                    PatternsToCreate = plans.Where(p => p.PatternAction == "Create").Select(p => p.PatternIndex).Distinct().Count(),
                    MaterialsToDuplicate = plans.SelectMany(p => p.Layers).Where(l => l.MaterialAction == "Duplicate" || l.MaterialAction == "CreateBlank")
                        .Select(l => l.NewMaterialName).Distinct().Count(),
                },
                Mappings = plans.Select(p =>
                {
                    WallCutHatchSpec spec = GetWallCutSpec(p.PatternIndex);
                    CompoundStructure cs = p.SourceType.GetCompoundStructure();
                    return new
                    {
                        SourceTypeId = p.SourceType.Id.GetIdValue(),
                        SourceTypeName = p.SourceType.Name,
                        p.Mode,
                        p.ModeReason,
                        TargetTypeId = p.TargetType?.Id.GetIdValue(),
                        p.TargetTypeName,
                        WallCount = p.Walls.Count,
                        WallIds = p.Walls.Select(w => w.Id.GetIdValue()).ToList(),
                        OutsideScopeInstanceCount = p.OutsideScopeInstances,
                        p.GroupedWallIds,
                        PatternIndex = p.PatternIndex > 0 ? (int?)p.PatternIndex : null,
                        PatternName = (doc.GetElement(p.PatternId) as FillPatternElement)?.Name ?? spec?.PatternName,
                        PatternId = p.PatternId != ElementId.InvalidElementId ? (IdType?)p.PatternId.GetIdValue() : null,
                        p.PatternAction,
                        p.PrincipalRule,
                        Layers = cs == null ? null : p.Layers.Select(l => new
                        {
                            l.Index,
                            Function = cs.GetLayerFunction(l.Index).ToString(),
                            WidthMm = Math.Round(cs.GetLayerWidth(l.Index) * 304.8, 2),
                            l.Principal,
                            SourceMaterialId = l.SourceMaterialId != ElementId.InvalidElementId ? (IdType?)l.SourceMaterialId.GetIdValue() : null,
                            SourceMaterialName = l.SourceMaterial?.Name,
                            l.ByCategory,
                            l.NewMaterialName,
                            NewMaterialId = l.ResultMaterialId != ElementId.InvalidElementId ? (IdType?)l.ResultMaterialId.GetIdValue()
                                : l.ExistingNewMaterial != null ? (IdType?)l.ExistingNewMaterial.Id.GetIdValue() : null,
                            l.MaterialAction
                        }).ToList()
                    };
                }).ToList(),
                Blockers = blockers,
                Warnings = warnings.Distinct().ToList(),
                Verification = verification
            };
        }
    }
}
