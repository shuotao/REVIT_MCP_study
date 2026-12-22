using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// set_wall_type_cut_patterns, patternMode = "GraySolid": show every Basic Wall in one floor plan whose
    /// valid Phase Created differs from phaseName as RGB 160 gray solid at every detail level.
    ///
    /// Decisions (also documented in domain/revit-fill-pattern-conversion.md section 6):
    /// - Scope: visible Basic Walls in the view whose Phase Created resolves to a real Phase other than phaseName.
    ///   Walls whose Phase Created is missing, does not resolve to a Phase, or disagrees with the PHASE_CREATED
    ///   parameter are never touched; they are listed in InvalidPhaseWalls.
    /// - Layers: every non-membrane layer with thickness gets a gray material, so Medium/Fine show only solid gray.
    ///   Membranes and zero-width layers keep their material. Layer thickness, function, core boundary, wrapping,
    ///   caps, structural/variable layer, sweeps/reveals and vertical regions are compared before and after.
    /// - Materials: source materials are never edited. One copy per source material, "{source}__WallGray",
    ///   made with Material.Duplicate; only Cut Foreground (built-in Solid Fill, RGB 160) changes and the Cut
    ///   Background pattern is cleared. A &lt;By Category&gt; layer resolves to the Walls category material.
    /// - Coarse: the target type's Coarse Scale Fill Pattern / Color are set to Solid Fill / RGB 160, because a
    ///   Coarse view shows those instead of layer materials.
    /// - The built-in Solid Fill FillPatternElement is only referenced, never edited.
    /// - Type isolation, blockers, single strict transaction and post-commit readback follow the Hatch mode;
    ///   copies are named "{type}__WallGray".
    /// </summary>
    public partial class CommandExecutor
    {
        private const string WallGraySuffix = "__WallGray";
        private const byte WallGrayLevel = 160;

        private sealed class WallGrayLayerPlan
        {
            public int Index;
            public bool Target;                                              // non-membrane with thickness
            public ElementId SourceMaterialId = ElementId.InvalidElementId; // as stored on the layer
            public Material SourceMaterial;                                  // resolved (by-category aware)
            public bool ByCategory;
            public string NewMaterialName;
            public Material ExistingNewMaterial;
            public string MaterialAction;                                    // Reuse | Repair | Duplicate | CreateBlank
            public ElementId ResultMaterialId = ElementId.InvalidElementId;
        }

        private sealed class WallGrayTypePlan
        {
            public WallType SourceType;
            public CompoundStructure SourceSnapshot;
            public List<Wall> Walls = new List<Wall>();
            public string Mode;          // AlreadyApplied | InPlace | Isolate | ReuseIsolated | Blocked
            public string ModeReason;
            public int OutsideScopeInstances;
            public List<IdType> GroupedWallIds = new List<IdType>();
            public List<WallGrayLayerPlan> Layers = new List<WallGrayLayerPlan>();
            public WallType TargetType;
            public string TargetTypeName;
            public string CoarseAction;  // Set | AlreadySet
        }

        private object SetWallTypeGraySolid(Document doc, ViewPlan view, Phase phase, bool dryRun)
        {
            var blockers = new List<string>();
            var warnings = new List<string>();
            Color gray = new Color(WallGrayLevel, WallGrayLevel, WallGrayLevel);
            int grayInt = WallGrayLevel + (WallGrayLevel << 8) + (WallGrayLevel << 16); // Revit color int: R + G*256 + B*65536

            // ---------- Built-in Solid Fill (referenced only, never edited) ----------
            FillPatternElement solid = new FilteredElementCollector(doc)
                .OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .Where(f =>
                {
                    FillPattern fp = f.GetFillPattern();
                    return fp != null && fp.IsSolidFill && fp.Target == FillPatternTarget.Drafting;
                })
                .OrderBy(f => f.Id.GetIdValue())
                .FirstOrDefault();
            ElementId solidId = solid?.Id ?? ElementId.InvalidElementId;
            if (solid == null)
                blockers.Add("The document has no built-in Drafting Solid Fill pattern.");

            // ---------- Scope ----------
            List<Wall> wallsInView = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Wall)).Cast<Wall>().ToList();
            List<Wall> basicInView = wallsInView
                .Where(w => w.WallType != null && w.WallType.Kind == WallKind.Basic).ToList();

            var invalidPhase = new List<object>();
            var samePhase = new List<Wall>();
            var scoped = new List<Wall>();
            var phaseOf = new Dictionary<IdType, Phase>();
            foreach (Wall w in basicInView.OrderBy(w => w.Id.GetIdValue()))
            {
                ElementId createdId = w.CreatedPhaseId;
                Phase created = createdId != ElementId.InvalidElementId ? doc.GetElement(createdId) as Phase : null;
                Parameter p = w.get_Parameter(BuiltInParameter.PHASE_CREATED);
                ElementId paramId = p != null && p.HasValue && p.StorageType == StorageType.ElementId ? p.AsElementId() : ElementId.InvalidElementId;
                string reason = created == null
                    ? (createdId == ElementId.InvalidElementId ? "CreatedPhaseId is invalid" : "CreatedPhaseId does not resolve to a Phase")
                    : paramId != createdId ? "Phase Created parameter is empty or disagrees with CreatedPhaseId"
                    : null;
                if (reason != null)
                {
                    invalidPhase.Add(new
                    {
                        WallId = w.Id.GetIdValue(),
                        TypeName = w.WallType?.Name,
                        CreatedPhaseId = createdId.GetIdValue(),
                        PhaseCreatedParameter = p?.AsValueString(),
                        Reason = reason
                    });
                    continue;
                }
                phaseOf[w.Id.GetIdValue()] = created;
                if (createdId == phase.Id) samePhase.Add(w);
                else scoped.Add(w);
            }
            if (invalidPhase.Count > 0)
                warnings.Add($"{invalidPhase.Count} Basic Wall(s) in the view have an unknown or invalid Phase Created and are excluded; see InvalidPhaseWalls.");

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
            ILookup<string, Material> materialsByName = new FilteredElementCollector(doc).OfClass(typeof(Material))
                .Cast<Material>().ToLookup(m => m.Name, StringComparer.Ordinal);
            Material wallsCategoryMaterial = Category.GetCategory(doc, BuiltInCategory.OST_Walls)?.Material;

            Func<Material, bool> materialIsGray = m => m != null
                && m.Name.EndsWith(WallGraySuffix, StringComparison.Ordinal)
                && WallGrayMaterialGraphicsOk(m, solidId);
            Func<WallType, bool> coarseIsGray = t =>
            {
                Parameter pid = t.get_Parameter(BuiltInParameter.COARSE_SCALE_FILL_PATTERN_ID_PARAM);
                Parameter pcol = t.get_Parameter(BuiltInParameter.COARSE_SCALE_FILL_PATTERN_COLOR);
                return pid != null && pcol != null && pid.AsElementId() == solidId
                    && pcol.StorageType == StorageType.Integer && pcol.AsInteger() == grayInt;
            };

            // ---------- Per-type plan ----------
            List<WallGrayTypePlan> plans = targets
                .GroupBy(w => w.GetTypeId().GetIdValue())
                .Select(g => new WallGrayTypePlan
                {
                    SourceType = (WallType)doc.GetElement(g.Key.ToElementId()),
                    Walls = g.OrderBy(w => w.Id.GetIdValue()).ToList()
                })
                .OrderBy(p => p.SourceType.Name, StringComparer.Ordinal)
                .ThenBy(p => p.SourceType.Id.GetIdValue())
                .ToList();

            foreach (WallGrayTypePlan plan in plans)
            {
                WallType type = plan.SourceType;
                CompoundStructure cs = type.GetCompoundStructure();
                plan.SourceSnapshot = cs;
                if (cs == null || cs.LayerCount == 0)
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}) has no compound structure.");
                    continue;
                }
                plan.Layers = BuildWallGrayLayerPlans(doc, cs, wallsCategoryMaterial);
                if (!plan.Layers.Any(l => l.Target))
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}) has no non-membrane layer with thickness.");
                    continue;
                }

                Parameter coarseId = type.get_Parameter(BuiltInParameter.COARSE_SCALE_FILL_PATTERN_ID_PARAM);
                Parameter coarseColor = type.get_Parameter(BuiltInParameter.COARSE_SCALE_FILL_PATTERN_COLOR);
                if (coarseId == null || coarseColor == null || coarseId.IsReadOnly || coarseColor.IsReadOnly
                    || coarseColor.StorageType != StorageType.Integer)
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}): Coarse Scale Fill Pattern/Color is missing or read-only.");
                    continue;
                }

                // State: fresh (no gray layer), applied (every target layer gray + coarse gray), or partial.
                List<WallGrayLayerPlan> targetLayers = plan.Layers.Where(l => l.Target).ToList();
                int grayNamed = targetLayers.Count(l => !l.ByCategory && l.SourceMaterial != null
                    && l.SourceMaterial.Name.EndsWith(WallGraySuffix, StringComparison.Ordinal));
                if (grayNamed > 0)
                {
                    if (grayNamed == targetLayers.Count && targetLayers.All(l => materialIsGray(l.SourceMaterial)) && coarseIsGray(type))
                    {
                        plan.Mode = "AlreadyApplied";
                        plan.ModeReason = "Every non-membrane layer already uses a gray solid material and Coarse fill is gray solid; nothing to change.";
                        plan.TargetType = type;
                        plan.TargetTypeName = type.Name;
                        plan.CoarseAction = "AlreadySet";
                        continue;
                    }
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}): only partly on '{WallGraySuffix}' materials, a gray material lost its solid gray cut graphics, or Coarse fill is not gray solid; fix the type manually before rerunning.");
                    continue;
                }
                if (targetLayers.Any(l => l.SourceMaterial != null && WallCutMaterialRegex.IsMatch(l.SourceMaterial.Name)))
                    warnings.Add($"Wall type '{type.Name}' carries Hatch-mode '__WallCut_P' materials; GraySolid copies them as '...{WallGraySuffix}'.");

                List<Wall> users;
                usersByType.TryGetValue(type.Id.GetIdValue(), out users);
                plan.OutsideScopeInstances = (users ?? new List<Wall>()).Count(w => !targetIds.Contains(w.Id.GetIdValue()));

                string isolatedName = type.Name + WallGraySuffix;
                List<WallType> nameHits = wallTypesByName[isolatedName].ToList();
                if (nameHits.Count > 0)
                {
                    WallType candidate = nameHits.FirstOrDefault(t => t.Kind == WallKind.Basic);
                    CompoundStructure candidateCs = candidate?.GetCompoundStructure();
                    string diff;
                    bool candidateOk = candidate != null && candidateCs != null
                        && WallGraySameAttributes(cs, candidateCs, out diff)
                        && BuildWallGrayLayerPlans(doc, candidateCs, wallsCategoryMaterial).Where(l => l.Target).All(l => !l.ByCategory && materialIsGray(l.SourceMaterial))
                        && plan.Layers.Where(l => !l.Target).All(l => candidateCs.GetMaterialId(l.Index) == l.SourceMaterialId)
                        && coarseIsGray(candidate);
                    if (!candidateOk)
                    {
                        plan.Mode = "Blocked";
                        blockers.Add($"A wall type named '{isolatedName}' already exists but is not a valid gray solid copy of '{type.Name}' (different layer structure, non-gray layer material, or Coarse fill not gray). Rename or delete it first.");
                        continue;
                    }
                    plan.Mode = "ReuseIsolated";
                    plan.ModeReason = $"'{isolatedName}' already exists from an earlier run; target walls move onto it.";
                    plan.TargetType = candidate;
                    plan.TargetTypeName = candidate.Name;
                    plan.CoarseAction = "AlreadySet";
                }
                else if (plan.OutsideScopeInstances == 0 && !docHasStackedTypes)
                {
                    plan.Mode = "InPlace";
                    plan.ModeReason = "Every instance of this type in the document is a target wall, so the type itself is edited.";
                    plan.TargetType = type;
                    plan.TargetTypeName = type.Name;
                    plan.CoarseAction = "Set";
                }
                else
                {
                    plan.Mode = "Isolate";
                    plan.ModeReason = plan.OutsideScopeInstances > 0
                        ? $"{plan.OutsideScopeInstances} instance(s) outside the target scope use this type; a copy is made and only target walls move to it."
                        : "The document has stacked wall types whose member types cannot be inspected through the API; a copy is made so they cannot be affected.";
                    plan.TargetTypeName = isolatedName;
                    plan.CoarseAction = "Set";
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

                if (plan.Mode == "InPlace" || plan.Mode == "Isolate")
                {
                    foreach (WallGrayLayerPlan layer in plan.Layers.Where(l => l.Target))
                    {
                        string baseName = layer.SourceMaterial?.Name ?? "Walls_ByCategory";
                        layer.NewMaterialName = baseName + WallGraySuffix;
                        layer.ExistingNewMaterial = materialsByName[layer.NewMaterialName].FirstOrDefault();
                        layer.MaterialAction = layer.ExistingNewMaterial != null
                            ? (WallGrayMaterialGraphicsOk(layer.ExistingNewMaterial, solidId) ? "Reuse" : "Repair")
                            : layer.SourceMaterial != null ? "Duplicate" : "CreateBlank";
                        if (layer.MaterialAction == "Repair")
                            warnings.Add($"Material '{layer.NewMaterialName}' exists but its cut graphics are not gray solid; only its Cut Foreground/Background are reset.");
                        if (layer.ByCategory)
                        {
                            warnings.Add(layer.SourceMaterial != null
                                ? $"Wall type '{type.Name}' layer {layer.Index} is <By Category>; resolved to Walls category material '{layer.SourceMaterial.Name}'."
                                : $"Wall type '{type.Name}' layer {layer.Index} is <By Category> and the Walls category has no material; a new material with default settings is created.");
                        }
                    }
                }

                if (doc.IsWorkshared)
                {
                    var mustEdit = new List<Element>();
                    if (plan.Mode == "InPlace") mustEdit.Add(type);
                    if (plan.Mode == "Isolate" || plan.Mode == "ReuseIsolated") mustEdit.AddRange(plan.Walls);
                    mustEdit.AddRange(plan.Layers.Where(l => l.MaterialAction == "Repair").Select(l => (Element)l.ExistingNewMaterial));
                    List<IdType> locked = mustEdit
                        .Where(e => WorksharingUtils.GetCheckoutStatus(doc, e.Id) == CheckoutStatus.OwnedByOtherUser)
                        .Select(e => e.Id.GetIdValue()).Distinct().ToList();
                    if (locked.Count > 0)
                        blockers.Add($"Wall type '{type.Name}': element(s) owned by another user: {string.Join(", ", locked)}");
                }
            }

            // ---------- View-level visibility checks ----------
            var notes = new List<string>();
            if (view.DetailLevel == ViewDetailLevel.Coarse)
                notes.Add("The view is at Coarse detail level; walls show the type's Coarse Scale Fill Pattern, which this mode sets to Solid Fill RGB 160.");
            if (view.AreGraphicsOverridesAllowed())
            {
                OverrideGraphicSettings catOverride = view.GetCategoryOverrides(new ElementId(BuiltInCategory.OST_Walls));
                if (catOverride.CutForegroundPatternId != ElementId.InvalidElementId || !catOverride.IsCutForegroundPatternVisible)
                    warnings.Add("The view overrides the Walls category cut foreground pattern; it replaces the gray solid fill.");
                foreach (ElementId filterId in view.GetFilters())
                {
                    OverrideGraphicSettings fo = view.GetFilterOverrides(filterId);
                    if (fo.CutForegroundPatternId != ElementId.InvalidElementId || !fo.IsCutForegroundPatternVisible)
                        warnings.Add($"View filter '{doc.GetElement(filterId)?.Name}' overrides cut foreground patterns and may replace the gray solid fill on walls it matches.");
                }
                List<IdType> elementOverridden = targets
                    .Where(w =>
                    {
                        OverrideGraphicSettings eo = view.GetElementOverrides(w.Id);
                        return eo.CutForegroundPatternId != ElementId.InvalidElementId || !eo.IsCutForegroundPatternVisible;
                    })
                    .Select(w => w.Id.GetIdValue()).ToList();
                if (elementOverridden.Count > 0)
                    warnings.Add($"{elementOverridden.Count} target wall(s) have per-element cut pattern overrides in this view: {string.Join(", ", elementOverridden)}");
            }
            var phaseStatusCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                ElementId viewPhaseId = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;
                PhaseFilter phaseFilter = doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId() ?? ElementId.InvalidElementId) as PhaseFilter;
                if (viewPhaseId != ElementId.InvalidElementId)
                {
                    foreach (IGrouping<ElementOnPhaseStatus, Wall> g in targets.GroupBy(w => w.GetPhaseStatus(viewPhaseId)))
                    {
                        phaseStatusCounts[g.Key.ToString()] = g.Count();
                        if (phaseFilter != null && phaseFilter.GetPhaseStatusPresentation(g.Key) == PhaseStatusPresentation.ShowOverriden)
                            warnings.Add($"Phase filter '{phaseFilter.Name}' shows '{g.Key}' elements ({g.Count()} target wall(s)) with phase graphic overrides (Manage > Phases > Graphic Overrides). If that override defines a cut pattern it replaces the gray solid; the API cannot read those override values.");
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add("Could not evaluate the view's phase filter: " + ex.Message);
            }

            int wallsToChange = plans.Where(p => p.Mode == "Isolate" || p.Mode == "ReuseIsolated").Sum(p => p.Walls.Count);
            int wallsViaInPlace = plans.Where(p => p.Mode == "InPlace").Sum(p => p.Walls.Count);
            bool nothingToDo = plans.All(p => p.Mode == "AlreadyApplied");
            var scope = new
            {
                WallsInView = wallsInView.Count,
                BasicWallsInView = basicInView.Count,
                BasicWallsInRequestedPhaseExcluded = samePhase.Count,
                BasicWallsInvalidPhaseExcluded = invalidPhase.Count,
                BasicWallsOtherPhase = scoped.Count,
                StackedMembersExcluded = stackedMembers.Count,
                TargetWallsByPhaseCreated = targets
                    .GroupBy(w => phaseOf[w.Id.GetIdValue()].Name)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new { Phase = g.Key, Walls = g.Count() }).ToList(),
                TargetWallsByViewPhaseStatus = phaseStatusCounts
            };

            if (blockers.Count > 0 || dryRun || nothingToDo)
            {
                return BuildWallGrayResult(view, phase, solid, dryRun, applied: false, blockers, warnings, notes, plans, scope, invalidPhase,
                    wallsToChange, wallsViaInPlace, null,
                    blockers.Count > 0 ? "Blocked: nothing was changed. Resolve the blockers and run again."
                    : plans.Count == 0 ? "No target walls in scope; nothing to change."
                    : nothingToDo ? "Every target wall type is already gray solid; nothing to change."
                    : "Dry run: nothing was changed. Run again with dryRun=false to apply.");
            }

            // ---------- Apply: one transaction, all-or-nothing ----------
            var failures = new WallCutStrictFailures();
            using (Transaction t = new Transaction(doc, "Set wall types to gray solid cut"))
            {
                FailureHandlingOptions options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(failures);
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                try
                {
                    var materialByName = new Dictionary<string, Material>(StringComparer.Ordinal);
                    foreach (WallGrayTypePlan plan in plans.Where(p => p.Mode == "InPlace" || p.Mode == "Isolate"))
                    {
                        foreach (WallGrayLayerPlan layer in plan.Layers.Where(l => l.Target))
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
                                if (!WallGrayMaterialGraphicsOk(mat, solidId))
                                {
                                    mat.CutForegroundPatternId = solidId;
                                    mat.CutForegroundPatternColor = gray;
                                    mat.CutBackgroundPatternId = ElementId.InvalidElementId;
                                }
                                materialByName[layer.NewMaterialName] = mat;
                            }
                            layer.ResultMaterialId = mat.Id;
                        }

                        WallType target = plan.Mode == "InPlace"
                            ? plan.SourceType
                            : plan.SourceType.Duplicate(plan.TargetTypeName) as WallType;
                        if (target == null)
                            throw new InvalidOperationException($"Could not duplicate wall type '{plan.SourceType.Name}'.");
                        CompoundStructure cs = target.GetCompoundStructure();
                        foreach (WallGrayLayerPlan layer in plan.Layers.Where(l => l.Target))
                            cs.SetMaterialId(layer.Index, layer.ResultMaterialId);
                        target.SetCompoundStructure(cs);

                        if (!target.get_Parameter(BuiltInParameter.COARSE_SCALE_FILL_PATTERN_ID_PARAM).Set(solidId)
                            || !target.get_Parameter(BuiltInParameter.COARSE_SCALE_FILL_PATTERN_COLOR).Set(grayInt))
                            throw new InvalidOperationException($"Could not set Coarse Scale Fill Pattern/Color on '{target.Name}'.");

                        string diff;
                        if (!WallGraySameAttributes(plan.SourceSnapshot, target.GetCompoundStructure(), out diff))
                            throw new InvalidOperationException($"Layer attributes of '{target.Name}' changed unexpectedly ({diff}); rolled back.");
                        plan.TargetType = target;
                    }

                    foreach (WallGrayTypePlan plan in plans.Where(p => p.Mode == "Isolate" || p.Mode == "ReuseIsolated"))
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

            // ---------- Post-commit readback ----------
            int verified = 0;
            var verifyFailures = new List<string>();
            foreach (WallGrayTypePlan plan in plans.Where(p => p.TargetType != null))
            {
                foreach (Wall wall in plan.Walls)
                {
                    WallType current = wall.WallType;
                    CompoundStructure cs = current?.GetCompoundStructure();
                    string problem = null;
                    string diff;
                    if (current == null || current.Id != plan.TargetType.Id) problem = "wall is not on the target type";
                    else if (cs == null || !WallGraySameAttributes(plan.SourceSnapshot, cs, out diff)) problem = "layer attributes differ from the source type";
                    else if (!coarseIsGray(current)) problem = "Coarse fill is not Solid Fill RGB 160";
                    else
                    {
                        foreach (WallGrayLayerPlan l in plan.Layers)
                        {
                            Material m = doc.GetElement(cs.GetMaterialId(l.Index)) as Material;
                            if (l.Target && !materialIsGray(m)) { problem = $"layer {l.Index} material is not gray solid"; break; }
                            if (!l.Target && cs.GetMaterialId(l.Index) != plan.SourceSnapshot.GetMaterialId(l.Index)) { problem = $"membrane/zero-width layer {l.Index} material changed"; break; }
                        }
                    }
                    if (problem == null) verified++;
                    else verifyFailures.Add($"Wall {wall.Id.GetIdValue()} ({plan.SourceType.Name}): {problem}");
                }
            }

            return BuildWallGrayResult(view, phase, solid, dryRun: false, applied: true, blockers, warnings, notes, plans, scope, invalidPhase,
                wallsToChange, wallsViaInPlace,
                new { VerifiedWalls = verified, TargetWalls = plans.Sum(p => p.Walls.Count), Failures = verifyFailures },
                verifyFailures.Count == 0 ? "Applied and verified." : "Applied, but some walls failed verification; see Verification.Failures.");
        }

        /// <summary>Targets are non-membrane layers with thickness; everything else keeps its material.</summary>
        private static List<WallGrayLayerPlan> BuildWallGrayLayerPlans(Document doc, CompoundStructure cs, Material categoryMaterial)
        {
            return Enumerable.Range(0, cs.LayerCount).Select(i =>
            {
                ElementId id = cs.GetMaterialId(i);
                bool byCategory = id == ElementId.InvalidElementId;
                return new WallGrayLayerPlan
                {
                    Index = i,
                    Target = cs.GetLayerWidth(i) > WallCutLengthTolFt && cs.GetLayerFunction(i) != MaterialFunctionAssignment.Membrane,
                    SourceMaterialId = id,
                    ByCategory = byCategory,
                    SourceMaterial = byCategory ? categoryMaterial : doc.GetElement(id) as Material
                };
            }).ToList();
        }

        private static bool WallGrayMaterialGraphicsOk(Material m, ElementId solidId)
        {
            if (m == null || solidId == ElementId.InvalidElementId) return false;
            Color c = m.CutForegroundPatternColor;
            return m.CutForegroundPatternId == solidId
                && c != null && c.IsValid && c.Red == WallGrayLevel && c.Green == WallGrayLevel && c.Blue == WallGrayLevel
                && m.CutBackgroundPatternId == ElementId.InvalidElementId;
        }

        /// <summary>Everything about the compound structure except layer materials must match.</summary>
        private static bool WallGraySameAttributes(CompoundStructure a, CompoundStructure b, out string diff)
        {
            diff = null;
            if (!WallCutSameSkeleton(a, b)) { diff = "layer count, width, function or core boundary"; return false; }
            if (a.StructuralMaterialIndex != b.StructuralMaterialIndex) { diff = "structural material layer"; return false; }
            if (a.VariableLayerIndex != b.VariableLayerIndex) { diff = "variable layer"; return false; }
            if (a.EndCap != b.EndCap || a.OpeningWrapping != b.OpeningWrapping) { diff = "wrapping at ends/inserts"; return false; }
            if (a.IsVerticallyCompound != b.IsVerticallyCompound || a.GetRegionIds().Count != b.GetRegionIds().Count) { diff = "vertical regions"; return false; }
            if (a.GetWallSweepsInfo(WallSweepType.Sweep).Count != b.GetWallSweepsInfo(WallSweepType.Sweep).Count
                || a.GetWallSweepsInfo(WallSweepType.Reveal).Count != b.GetWallSweepsInfo(WallSweepType.Reveal).Count) { diff = "sweeps/reveals"; return false; }
            IList<CompoundStructureLayer> la = a.GetLayers();
            IList<CompoundStructureLayer> lb = b.GetLayers();
            for (int i = 0; i < a.LayerCount; i++)
            {
                if (a.ParticipatesInWrapping(i) != b.ParticipatesInWrapping(i)) { diff = $"layer {i} wrapping"; return false; }
                if (la[i].LayerCapFlag != lb[i].LayerCapFlag) { diff = $"layer {i} cap flag"; return false; }
                if (la[i].DeckEmbeddingType != lb[i].DeckEmbeddingType || la[i].DeckProfileId != lb[i].DeckProfileId) { diff = $"layer {i} deck"; return false; }
            }
            return true;
        }

        private object BuildWallGrayResult(ViewPlan view, Phase phase, FillPatternElement solid, bool dryRun, bool applied,
            List<string> blockers, List<string> warnings, List<string> notes, List<WallGrayTypePlan> plans, object scope,
            List<object> invalidPhase, int wallsToChange, int wallsViaInPlace, object verification, string message)
        {
            return new
            {
                Success = blockers.Count == 0,
                PatternMode = "GraySolid",
                DryRun = dryRun,
                Applied = applied,
                Message = message,
                View = new { Id = view.Id.GetIdValue(), view.Name, view.Scale, DetailLevel = view.DetailLevel.ToString() },
                Phase = new { Id = phase.Id.GetIdValue(), phase.Name, Rule = "Phase Created is valid and differs from this phase" },
                SolidFill = solid == null ? null : new { Id = solid.Id.GetIdValue(), solid.Name, Edited = false },
                GrayRgb = new[] { (int)WallGrayLevel, WallGrayLevel, WallGrayLevel },
                Scope = scope,
                Counts = new
                {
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
                    MaterialsToCreate = plans.SelectMany(p => p.Layers).Where(l => l.MaterialAction == "Duplicate" || l.MaterialAction == "CreateBlank")
                        .Select(l => l.NewMaterialName).Distinct().Count(),
                    MaterialsToRepair = plans.SelectMany(p => p.Layers).Where(l => l.MaterialAction == "Repair")
                        .Select(l => l.NewMaterialName).Distinct().Count(),
                },
                Mappings = plans.Select(p =>
                {
                    CompoundStructure cs = p.SourceSnapshot;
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
                        p.CoarseAction,
                        Layers = cs == null ? null : p.Layers.Select(l => new
                        {
                            l.Index,
                            Function = cs.GetLayerFunction(l.Index).ToString(),
                            WidthMm = Math.Round(cs.GetLayerWidth(l.Index) * 304.8, 2),
                            Gray = l.Target,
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
                InvalidPhaseWalls = invalidPhase,
                Blockers = blockers,
                Warnings = warnings.Distinct().ToList(),
                Notes = notes,
                Verification = verification
            };
        }
    }
}
