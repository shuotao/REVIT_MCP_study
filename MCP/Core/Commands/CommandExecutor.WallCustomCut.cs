using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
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
    /// set_wall_type_cut_patterns, patternMode = "Custom": the generic Edit Type &gt; Structure &gt; Material &gt;
    /// Graphics &gt; Cut Pattern workflow. Sets, preserves, or clears the cut foreground and cut background
    /// drafting pattern (by exact name, element ID, or built-in Solid Fill) and optional RGB on the materials of
    /// selected compound-structure layers of Basic Wall types.
    ///
    /// Decisions (also documented in domain/revit-fill-pattern-conversion.md section 8):
    /// - Scope is the union of: walls visible in each viewIds floor plan, explicit wallIds, and every instance
    ///   of each wallTypeIds Basic Wall type (a requested type with no instances is still edited). The optional
    ///   exact phaseName (Phase Created) and type-name filters apply to the whole union. The union is resolved
    ///   before any planning, so a type reached from two views is planned once.
    /// - Layers: Structure | Core | Primary (Hatch-mode principal rule) | All, or explicit zero-based indices.
    ///   Named selectors take non-membrane layers with thickness and never fall back; an empty selection blocks.
    /// - Materials: source materials are never edited. A layer whose resolved material already shows the
    ///   requested cut graphics is left alone. Otherwise its material is duplicated as
    ///   "{source}__WallCustom_{hash}" (hash of the final cut-graphics state); Material.Duplicate keeps assets,
    ///   identity, shading, surface patterns and every cut channel that is not explicitly changed.
    /// - Types: edited in place only when every document instance is in scope (and, for view/wall scope, the
    ///   document has no stacked wall types). Otherwise copied as "{type}__WallCustom_{hash}" and only the target
    ///   walls move. Grouped walls or stacked members that would need a type change, checkout or central-update
    ///   conflicts, ambiguous patterns and name collisions block the whole run before a transaction opens.
    /// - Fill patterns are only referenced, never created or edited.
    /// - One strict transaction; post-commit readback of types, materials, untouched channels, source materials,
    ///   and out-of-scope instances.
    /// </summary>
    public partial class CommandExecutor
    {
        private const string WallCustomMarker = "__WallCustom_";
        private static readonly Regex WallCustomSuffixRegex =
            new Regex(@"__WallCustom_[0-9A-F]{8}$", RegexOptions.CultureInvariant);

        private sealed class WallCustomChannelSpec
        {
            public string Name;                 // Foreground | Background
            public string Action = "preserve";  // preserve | set | clear
            public bool SetPattern;
            public ElementId PatternId = ElementId.InvalidElementId;
            public string PatternName;
            public string PatternRequest;
            public Color Color;                 // null = keep
            public string Describe()
            {
                if (Action == "preserve") return "preserve";
                if (Action == "clear") return "clear";
                return "set(" + (SetPattern ? "pattern=" + PatternId.GetIdValue() : "pattern=keep")
                    + (Color != null ? ",rgb=" + Color.Red + "," + Color.Green + "," + Color.Blue : ",rgb=keep") + ")";
            }
        }

        private sealed class WallCustomGraphics
        {
            public ElementId FgPattern = ElementId.InvalidElementId;
            public Color FgColor;
            public ElementId BgPattern = ElementId.InvalidElementId;
            public Color BgColor;
            public ElementId SurfaceFgPattern = ElementId.InvalidElementId;
            public Color SurfaceFgColor;
            public ElementId SurfaceBgPattern = ElementId.InvalidElementId;
            public Color SurfaceBgColor;

            public static WallCustomGraphics Of(Material m)
            {
                if (m == null) return null;
                return new WallCustomGraphics
                {
                    FgPattern = m.CutForegroundPatternId,
                    FgColor = m.CutForegroundPatternColor,
                    BgPattern = m.CutBackgroundPatternId,
                    BgColor = m.CutBackgroundPatternColor,
                    SurfaceFgPattern = m.SurfaceForegroundPatternId,
                    SurfaceFgColor = m.SurfaceForegroundPatternColor,
                    SurfaceBgPattern = m.SurfaceBackgroundPatternId,
                    SurfaceBgColor = m.SurfaceBackgroundPatternColor
                };
            }

            public string Key()
            {
                return "fg=" + FgPattern.GetIdValue() + "/" + ColorKey(FgColor) + ";bg=" + BgPattern.GetIdValue() + "/" + ColorKey(BgColor);
            }

            public string SurfaceKey()
            {
                return "fg=" + SurfaceFgPattern.GetIdValue() + "/" + ColorKey(SurfaceFgColor)
                    + ";bg=" + SurfaceBgPattern.GetIdValue() + "/" + ColorKey(SurfaceBgColor);
            }
        }

        private sealed class WallCustomLayerPlan
        {
            public int Index;
            public bool Target;
            public ElementId SourceMaterialId = ElementId.InvalidElementId;
            public Material SourceMaterial;
            public bool ByCategory;
            public WallCustomGraphics Current;
            public WallCustomGraphics Desired;
            public string MaterialAction;       // NoChange | Reuse | Duplicate | CreateBlank | Blocked
            public string NewMaterialName;
            public Material ExistingNewMaterial;
            public ElementId ResultMaterialId = ElementId.InvalidElementId;
        }

        private sealed class WallCustomTypePlan
        {
            public WallType SourceType;
            public CompoundStructure SourceSnapshot;
            public bool ExplicitType;
            public List<Wall> Walls = new List<Wall>();
            public List<IdType> OutsideScopeWallIds = new List<IdType>();
            public string Mode;                 // AlreadyApplied | InPlace | Isolate | ReuseIsolated | Blocked
            public string ModeReason;
            public List<IdType> GroupedWallIds = new List<IdType>();
            public List<IdType> StackedMemberWallIds = new List<IdType>();
            public List<WallCustomLayerPlan> Layers = new List<WallCustomLayerPlan>();
            public string LayerRule;
            public WallType TargetType;
            public string TargetTypeName;
        }

        private object SetWallTypeCustomCutPatterns(Document doc, JObject parameters)
        {
            var blockers = new List<string>();
            var warnings = new List<string>();
            var excluded = new List<object>();
            var notes = new List<string>();

            // ---------- Inputs ----------
            List<IdType> viewIds = ReadWallCustomIdList(parameters, "viewIds");
            JToken legacyView = parameters["viewId"];
            if (legacyView != null && legacyView.Type != JTokenType.Null)
            {
                if (legacyView.Type != JTokenType.Integer || legacyView.Value<IdType>() <= 0)
                    throw new ArgumentException("viewId must be a positive integer floor plan view ID.");
                if (!viewIds.Contains(legacyView.Value<IdType>())) viewIds.Insert(0, legacyView.Value<IdType>());
            }
            List<IdType> wallIds = ReadWallCustomIdList(parameters, "wallIds");
            List<IdType> wallTypeIds = ReadWallCustomIdList(parameters, "wallTypeIds");
            if (viewIds.Count == 0 && wallIds.Count == 0 && wallTypeIds.Count == 0)
                throw new ArgumentException("Custom mode needs at least one of viewIds (or viewId), wallIds, or wallTypeIds.");

            JToken dryToken = parameters["dryRun"];
            bool dryRun = dryToken == null || dryToken.Type == JTokenType.Null || dryToken.Value<bool>();

            Phase phase = null;
            JToken phaseToken = parameters["phaseName"];
            if (phaseToken != null && phaseToken.Type != JTokenType.Null)
            {
                if (phaseToken.Type != JTokenType.String || string.IsNullOrEmpty(phaseToken.Value<string>()))
                    throw new ArgumentException("phaseName, when given, must be the exact Phase Created name.");
                string phaseName = phaseToken.Value<string>();
                phase = doc.Phases.Cast<Phase>().FirstOrDefault(p => string.Equals(p.Name, phaseName, StringComparison.Ordinal));
                if (phase == null)
                {
                    string available = string.Join(", ", doc.Phases.Cast<Phase>().Select(p => "'" + p.Name + "'"));
                    throw new ArgumentException($"No phase is named exactly '{phaseName}'. Available phases: {available}.");
                }
            }

            var typeNames = new HashSet<string>(StringComparer.Ordinal);
            JToken typeNamesToken = parameters["typeNames"];
            if (typeNamesToken != null && typeNamesToken.Type != JTokenType.Null)
            {
                if (typeNamesToken.Type != JTokenType.Array || typeNamesToken.Any(t => t.Type != JTokenType.String || string.IsNullOrEmpty(t.Value<string>())))
                    throw new ArgumentException("typeNames must be an array of exact, non-empty wall type names.");
                foreach (JToken t in typeNamesToken) typeNames.Add(t.Value<string>());
            }
            Regex typeRegex = null;
            JToken regexToken = parameters["typeNameRegex"];
            if (regexToken != null && regexToken.Type != JTokenType.Null)
            {
                if (regexToken.Type != JTokenType.String || string.IsNullOrEmpty(regexToken.Value<string>()))
                    throw new ArgumentException("typeNameRegex must be a non-empty string.");
                try { typeRegex = new Regex(regexToken.Value<string>(), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); }
                catch (ArgumentException ex) { throw new ArgumentException("typeNameRegex is not a valid regular expression: " + ex.Message); }
            }
            Func<string, bool> typeAllowed = name => (typeNames.Count == 0 || typeNames.Contains(name)) && (typeRegex == null || typeRegex.IsMatch(name));

            string layerSelector = null;
            List<int> layerIndices = null;
            JToken layersToken = parameters["layers"];
            JToken indicesToken = parameters["layerIndices"];
            bool hasIndices = indicesToken != null && indicesToken.Type != JTokenType.Null;
            if (layersToken != null && layersToken.Type != JTokenType.Null)
            {
                if (hasIndices) throw new ArgumentException("Give either layers or layerIndices, not both.");
                layerSelector = layersToken.Type == JTokenType.String ? layersToken.Value<string>() : null;
                if (layerSelector != "Structure" && layerSelector != "Core" && layerSelector != "Primary" && layerSelector != "All")
                    throw new ArgumentException("layers must be 'Structure', 'Core', 'Primary', or 'All'.");
            }
            else if (hasIndices)
            {
                if (indicesToken.Type != JTokenType.Array || !indicesToken.Any() || indicesToken.Any(t => t.Type != JTokenType.Integer || t.Value<int>() < 0))
                    throw new ArgumentException("layerIndices must be a non-empty array of zero-based layer indices.");
                layerIndices = indicesToken.Select(t => t.Value<int>()).Distinct().OrderBy(i => i).ToList();
            }
            else
            {
                layerSelector = "Primary";
            }

            // ---------- Pattern specs (resolved before any scope work) ----------
            List<FillPatternElement> allPatterns = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>().ToList();
            WallCustomChannelSpec fg = ParseWallCustomChannel(doc, parameters["cutForeground"], "Foreground", allPatterns, blockers);
            WallCustomChannelSpec bg = ParseWallCustomChannel(doc, parameters["cutBackground"], "Background", allPatterns, blockers);
            bool copyToSurface = parameters["copyCutForegroundToSurface"]?.Value<bool>() ?? false;
            bool clearSurfaceBackground = parameters["clearSurfaceBackground"]?.Value<bool>() ?? false;
            bool changeSurface = copyToSurface || clearSurfaceBackground;
            if (fg.Action == "preserve" && bg.Action == "preserve" && !changeSurface)
                throw new ArgumentException("Specify at least one cut or surface graphics change.");
            string specKey = "fg:" + fg.Describe() + "|bg:" + bg.Describe();
            if (changeSurface) specKey += "|surface-copy:" + copyToSurface + "|surface-clear:" + clearSurfaceBackground;

            // ---------- Scope: union across every source, filters applied after ----------
            var candidates = new Dictionary<IdType, Wall>();
            var origin = new Dictionary<IdType, List<string>>();
            Action<Wall, string> addCandidate = (w, src) =>
            {
                IdType id = w.Id.GetIdValue();
                candidates[id] = w;
                List<string> list;
                if (!origin.TryGetValue(id, out list)) origin[id] = list = new List<string>();
                if (!list.Contains(src)) list.Add(src);
            };

            var viewInfos = new List<object>();
            var views = new List<ViewPlan>();
            foreach (IdType vid in viewIds)
            {
                var view = doc.GetElement(vid.ToElementId()) as ViewPlan;
                if (view == null || view.IsTemplate || view.ViewType != ViewType.FloorPlan)
                {
                    blockers.Add($"viewIds: {vid} is not a floor plan view.");
                    continue;
                }
                views.Add(view);
                List<Wall> inView = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>().ToList();
                int basic = 0;
                foreach (Wall w in inView)
                {
                    if (w.WallType == null || w.WallType.Kind != WallKind.Basic) continue;
                    basic++;
                    addCandidate(w, "view:" + vid);
                }
                viewInfos.Add(new { Id = vid, view.Name, view.Scale, DetailLevel = view.DetailLevel.ToString(), WallsInView = inView.Count, BasicWallsInView = basic });
            }

            foreach (IdType wid in wallIds)
            {
                var w = doc.GetElement(wid.ToElementId()) as Wall;
                if (w == null) { blockers.Add($"wallIds: {wid} is not a wall."); continue; }
                if (w.WallType == null || w.WallType.Kind != WallKind.Basic) { blockers.Add($"wallIds: {wid} is not a Basic Wall (kind {w.WallType?.Kind})."); continue; }
                addCandidate(w, "wallId");
            }

            List<Wall> allWalls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();
            Dictionary<IdType, List<Wall>> usersByType = allWalls
                .GroupBy(w => w.GetTypeId().GetIdValue())
                .ToDictionary(g => g.Key, g => g.ToList());

            var explicitTypes = new Dictionary<IdType, WallType>();
            foreach (IdType tid in wallTypeIds)
            {
                var t = doc.GetElement(tid.ToElementId()) as WallType;
                if (t == null) { blockers.Add($"wallTypeIds: {tid} is not a wall type."); continue; }
                if (t.Kind != WallKind.Basic) { blockers.Add($"wallTypeIds: '{t.Name}' ({tid}) is a {t.Kind} wall type, not a Basic Wall type."); continue; }
                if (!typeAllowed(t.Name))
                {
                    excluded.Add(new { TypeId = tid, TypeName = t.Name, Reason = "type name filter" });
                    continue;
                }
                explicitTypes[tid] = t;
                List<Wall> users;
                if (usersByType.TryGetValue(tid, out users))
                    foreach (Wall w in users) addCandidate(w, "wallTypeId:" + tid);
            }

            var targets = new List<Wall>();
            foreach (Wall w in candidates.Values.OrderBy(c => c.Id.GetIdValue()))
            {
                IdType id = w.Id.GetIdValue();
                string typeName = w.WallType.Name;
                if (!typeAllowed(typeName))
                {
                    excluded.Add(new { WallId = id, TypeName = typeName, Reason = "type name filter", Sources = origin[id] });
                    continue;
                }
                if (phase != null)
                {
                    ElementId created = w.CreatedPhaseId;
                    if (created == ElementId.InvalidElementId || !(doc.GetElement(created) is Phase))
                    {
                        excluded.Add(new { WallId = id, TypeName = typeName, Reason = "Phase Created is invalid or unknown", Sources = origin[id] });
                        continue;
                    }
                    if (created != phase.Id)
                    {
                        excluded.Add(new { WallId = id, TypeName = typeName, Reason = "Phase Created is '" + doc.GetElement(created).Name + "'", Sources = origin[id] });
                        continue;
                    }
                }
                targets.Add(w);
            }
            var targetIds = new HashSet<IdType>(targets.Select(w => w.Id.GetIdValue()));

            // ---------- Document-wide context ----------
            List<WallType> allWallTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().ToList();
            bool docHasStackedTypes = allWallTypes.Any(t => t.Kind == WallKind.Stacked);
            ILookup<string, WallType> wallTypesByName = allWallTypes.ToLookup(t => t.Name, StringComparer.Ordinal);
            ILookup<string, Material> materialsByName = new FilteredElementCollector(doc).OfClass(typeof(Material))
                .Cast<Material>().ToLookup(m => m.Name, StringComparer.Ordinal);
            Material wallsCategoryMaterial = Category.GetCategory(doc, BuiltInCategory.OST_Walls)?.Material;

            // ---------- Per-type plan ----------
            var planByType = new Dictionary<IdType, WallCustomTypePlan>();
            foreach (Wall w in targets)
            {
                IdType tid = w.GetTypeId().GetIdValue();
                WallCustomTypePlan p;
                if (!planByType.TryGetValue(tid, out p))
                    planByType[tid] = p = new WallCustomTypePlan { SourceType = w.WallType };
                p.Walls.Add(w);
            }
            foreach (KeyValuePair<IdType, WallType> kv in explicitTypes)
            {
                if (!planByType.ContainsKey(kv.Key))
                    planByType[kv.Key] = new WallCustomTypePlan { SourceType = kv.Value };
                planByType[kv.Key].ExplicitType = true;
            }
            List<WallCustomTypePlan> plans = planByType.Values
                .OrderBy(p => p.SourceType.Name, StringComparer.Ordinal)
                .ThenBy(p => p.SourceType.Id.GetIdValue())
                .ToList();

            var plannedMaterialNames = new Dictionary<string, string>(StringComparer.Ordinal); // name -> desired key
            foreach (WallCustomTypePlan plan in plans)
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

                string rule;
                List<int> selected = SelectWallCustomLayers(cs, layerSelector, layerIndices, out rule);
                plan.LayerRule = rule;
                if (layerIndices != null)
                {
                    List<int> outOfRange = layerIndices.Where(i => i >= cs.LayerCount).ToList();
                    if (outOfRange.Count > 0)
                    {
                        plan.Mode = "Blocked";
                        blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}) has {cs.LayerCount} layer(s); layerIndices {string.Join(", ", outOfRange)} do not exist.");
                        continue;
                    }
                    foreach (int i in layerIndices.Where(x => cs.GetLayerWidth(x) <= WallCutLengthTolFt))
                        warnings.Add($"Wall type '{type.Name}' layer {i} has zero thickness ({cs.GetLayerFunction(i)}); its cut pattern is not visible.");
                }
                if (selected.Count == 0)
                {
                    plan.Mode = "Blocked";
                    blockers.Add($"Wall type '{type.Name}' ({type.Id.GetIdValue()}): no layer matches the '{layerSelector}' selector.");
                    continue;
                }

                for (int i = 0; i < cs.LayerCount; i++)
                {
                    ElementId matId = cs.GetMaterialId(i);
                    bool byCategory = matId == ElementId.InvalidElementId;
                    Material src = byCategory ? wallsCategoryMaterial : doc.GetElement(matId) as Material;
                    var layer = new WallCustomLayerPlan
                    {
                        Index = i,
                        Target = selected.Contains(i),
                        SourceMaterialId = matId,
                        ByCategory = byCategory,
                        SourceMaterial = src,
                        Current = WallCustomGraphics.Of(src)
                    };
                    plan.Layers.Add(layer);
                    if (!layer.Target) continue;

                    WallCustomGraphics baseline = layer.Current ?? new WallCustomGraphics();
                    layer.Desired = new WallCustomGraphics
                    {
                        FgPattern = fg.Action == "clear" ? ElementId.InvalidElementId : fg.SetPattern ? fg.PatternId : baseline.FgPattern,
                        FgColor = fg.Color ?? baseline.FgColor,
                        BgPattern = bg.Action == "clear" ? ElementId.InvalidElementId : bg.SetPattern ? bg.PatternId : baseline.BgPattern,
                        BgColor = bg.Color ?? baseline.BgColor,
                        SurfaceFgPattern = baseline.SurfaceFgPattern,
                        SurfaceFgColor = baseline.SurfaceFgColor,
                        SurfaceBgPattern = clearSurfaceBackground ? ElementId.InvalidElementId : baseline.SurfaceBgPattern,
                        SurfaceBgColor = baseline.SurfaceBgColor
                    };
                    if (copyToSurface)
                    {
                        layer.Desired.SurfaceFgPattern = layer.Desired.FgPattern;
                        if (layer.Desired.FgPattern != ElementId.InvalidElementId)
                            layer.Desired.SurfaceFgColor = layer.Desired.FgColor;
                    }
                    if (WallCustomGraphicsEqual(layer.Current, layer.Desired, fg, bg))
                    {
                        layer.MaterialAction = "NoChange";
                        continue;
                    }

                    string baseName = src != null ? WallCustomSuffixRegex.Replace(src.Name, "") : "Walls_ByCategory";
                    string desiredKey = layer.Desired.Key();
                    if (changeSurface) desiredKey += "|" + layer.Desired.SurfaceKey();
                    layer.NewMaterialName = baseName + WallCustomMarker + WallCustomHash((src?.Id.GetIdValue().ToString(CultureInfo.InvariantCulture) ?? "cat") + "|" + desiredKey);
                    string previousKey;
                    if (plannedMaterialNames.TryGetValue(layer.NewMaterialName, out previousKey) && previousKey != desiredKey)
                    {
                        layer.MaterialAction = "Blocked";
                        blockers.Add($"Material name '{layer.NewMaterialName}' would be needed for two different cut-graphics states.");
                        continue;
                    }
                    plannedMaterialNames[layer.NewMaterialName] = desiredKey;
                    List<Material> hits = materialsByName[layer.NewMaterialName].ToList();
                    if (hits.Count > 0)
                    {
                        layer.ExistingNewMaterial = hits[0];
                        if (hits.Count > 1 || !WallCustomGraphicsEqual(WallCustomGraphics.Of(hits[0]), layer.Desired, fg, bg))
                        {
                            layer.MaterialAction = "Blocked";
                            blockers.Add($"Material '{layer.NewMaterialName}' already exists but its cut graphics differ from the request (edited by hand?). Rename or delete it first.");
                            continue;
                        }
                        layer.MaterialAction = "Reuse";
                    }
                    else
                    {
                        layer.MaterialAction = src != null ? "Duplicate" : "CreateBlank";
                    }
                    if (byCategory)
                    {
                        warnings.Add(src != null
                            ? $"Wall type '{type.Name}' layer {i} is <By Category>; resolved to Walls category material '{src.Name}'."
                            : $"Wall type '{type.Name}' layer {i} is <By Category> and the Walls category has no material; a new material with default settings is created.");
                    }
                }
                if (plan.Mode == "Blocked" || plan.Layers.Any(l => l.MaterialAction == "Blocked"))
                {
                    plan.Mode = "Blocked";
                    continue;
                }

                if (plan.Layers.Where(l => l.Target).All(l => l.MaterialAction == "NoChange"))
                {
                    plan.Mode = "AlreadyApplied";
                    plan.ModeReason = "Every selected layer already shows the requested cut graphics; nothing to change.";
                    plan.TargetType = type;
                    plan.TargetTypeName = type.Name;
                    continue;
                }

                List<Wall> users;
                usersByType.TryGetValue(type.Id.GetIdValue(), out users);
                plan.OutsideScopeWallIds = (users ?? new List<Wall>())
                    .Where(w => !targetIds.Contains(w.Id.GetIdValue()))
                    .Select(w => w.Id.GetIdValue()).OrderBy(id => id).ToList();

                string typeKey = "layers=" + string.Join(",", selected) + ";" + specKey;
                string isolatedName = WallCustomSuffixRegex.Replace(type.Name, "") + WallCustomMarker + WallCustomHash(type.Id.GetIdValue().ToString(CultureInfo.InvariantCulture) + "|" + typeKey);
                List<WallType> nameHits = wallTypesByName[isolatedName].ToList();
                if (nameHits.Count > 0)
                {
                    WallType candidate = nameHits.Count == 1 ? nameHits[0] : null;
                    CompoundStructure candidateCs = candidate != null && candidate.Kind == WallKind.Basic ? candidate.GetCompoundStructure() : null;
                    string diff;
                    bool ok = candidateCs != null && WallGraySameAttributes(cs, candidateCs, out diff)
                        && plan.Layers.All(l => !l.Target || l.MaterialAction == "NoChange"
                            ? candidateCs.GetMaterialId(l.Index) == l.SourceMaterialId
                            : l.ExistingNewMaterial != null && candidateCs.GetMaterialId(l.Index) == l.ExistingNewMaterial.Id);
                    if (!ok)
                    {
                        plan.Mode = "Blocked";
                        blockers.Add($"A wall type named '{isolatedName}' already exists but is not a matching copy of '{type.Name}' for this request (different layers or layer materials). Rename or delete it first.");
                        continue;
                    }
                    plan.Mode = "ReuseIsolated";
                    plan.ModeReason = $"'{isolatedName}' already exists from an earlier identical request; target walls move onto it.";
                    plan.TargetType = candidate;
                    plan.TargetTypeName = candidate.Name;
                }
                else if (plan.OutsideScopeWallIds.Count == 0 && (plan.ExplicitType || !docHasStackedTypes))
                {
                    plan.Mode = "InPlace";
                    plan.ModeReason = plan.ExplicitType
                        ? "Type requested through wallTypeIds and every document instance is in scope, so the type itself is edited."
                        : "Every instance of this type in the document is a target wall, so the type itself is edited.";
                    plan.TargetType = type;
                    plan.TargetTypeName = type.Name;
                    if (plan.ExplicitType && docHasStackedTypes)
                        warnings.Add($"Wall type '{type.Name}' is edited in place; stacked wall types in the document that use it as a member (not visible through the API) also change.");
                }
                else
                {
                    plan.Mode = "Isolate";
                    plan.ModeReason = plan.OutsideScopeWallIds.Count > 0
                        ? $"{plan.OutsideScopeWallIds.Count} instance(s) outside the scope use this type; a copy is made and only target walls move to it."
                        : "The document has stacked wall types whose member types cannot be inspected through the API; a copy is made so they cannot be affected (pass wallTypeIds to edit the type in place).";
                    plan.TargetTypeName = isolatedName;
                }

                if (plan.Mode == "Isolate" || plan.Mode == "ReuseIsolated")
                {
                    if (plan.Walls.Count == 0)
                    {
                        plan.Mode = "Blocked";
                        blockers.Add($"Wall type '{type.Name}': requested through wallTypeIds but every instance is excluded by the filters, and other instances exist; nothing in scope to isolate.");
                        continue;
                    }
                    plan.GroupedWallIds = plan.Walls.Where(w => w.GroupId != ElementId.InvalidElementId).Select(w => w.Id.GetIdValue()).ToList();
                    if (plan.GroupedWallIds.Count > 0)
                        blockers.Add($"Wall type '{type.Name}': {plan.GroupedWallIds.Count} target wall(s) are inside groups and would need a type change, which would break group consistency: {string.Join(", ", plan.GroupedWallIds)}");
                    plan.StackedMemberWallIds = plan.Walls.Where(w => w.IsStackedWallMember).Select(w => w.Id.GetIdValue()).ToList();
                    if (plan.StackedMemberWallIds.Count > 0)
                        blockers.Add($"Wall type '{type.Name}': {plan.StackedMemberWallIds.Count} target wall(s) are stacked wall members whose type cannot be changed per instance: {string.Join(", ", plan.StackedMemberWallIds)}");
                }

                if (doc.IsWorkshared)
                {
                    var mustEdit = new List<Element>();
                    if (plan.Mode == "InPlace") mustEdit.Add(type);
                    if (plan.Mode == "Isolate" || plan.Mode == "ReuseIsolated") mustEdit.AddRange(plan.Walls);
                    var problems = new List<string>();
                    foreach (Element e in mustEdit)
                    {
                        if (WorksharingUtils.GetCheckoutStatus(doc, e.Id) == CheckoutStatus.OwnedByOtherUser)
                            problems.Add(e.Id.GetIdValue() + " (owned by another user)");
                        else
                        {
                            ModelUpdatesStatus us = WorksharingUtils.GetModelUpdatesStatus(doc, e.Id);
                            if (us == ModelUpdatesStatus.UpdatedInCentral || us == ModelUpdatesStatus.DeletedInCentral)
                                problems.Add(e.Id.GetIdValue() + $" ({us}; reload latest first)");
                        }
                    }
                    if (problems.Count > 0)
                        blockers.Add($"Wall type '{type.Name}': worksharing conflicts: {string.Join(", ", problems)}");
                }
            }

            // ---------- View-level visibility checks ----------
            foreach (ViewPlan view in views)
            {
                if (view.DetailLevel == ViewDetailLevel.Coarse)
                    warnings.Add($"View '{view.Name}' is at Coarse detail level; Revit shows the type's Coarse Scale Fill Pattern there, not material cut patterns.");
                if (!view.AreGraphicsOverridesAllowed()) continue;
                OverrideGraphicSettings cat = view.GetCategoryOverrides(new ElementId(BuiltInCategory.OST_Walls));
                if (cat.CutForegroundPatternId != ElementId.InvalidElementId || cat.CutBackgroundPatternId != ElementId.InvalidElementId
                    || !cat.IsCutForegroundPatternVisible || !cat.IsCutBackgroundPatternVisible)
                    warnings.Add($"View '{view.Name}' overrides the Walls category cut patterns; they replace the material cut patterns.");
                foreach (ElementId filterId in view.GetFilters())
                {
                    OverrideGraphicSettings fo = view.GetFilterOverrides(filterId);
                    if (fo.CutForegroundPatternId != ElementId.InvalidElementId || fo.CutBackgroundPatternId != ElementId.InvalidElementId)
                        warnings.Add($"View '{view.Name}': filter '{doc.GetElement(filterId)?.Name}' overrides cut patterns on walls it matches.");
                }
            }

            int wallsToChange = plans.Where(p => p.Mode == "Isolate" || p.Mode == "ReuseIsolated").Sum(p => p.Walls.Count);
            int wallsViaInPlace = plans.Where(p => p.Mode == "InPlace").Sum(p => p.Walls.Count);
            bool nothingToDo = plans.All(p => p.Mode == "AlreadyApplied");
            var scope = new
            {
                Views = viewInfos,
                RequestedWallIds = wallIds.Count,
                RequestedWallTypeIds = wallTypeIds.Count,
                PhaseFilter = phase == null ? null : new { Id = phase.Id.GetIdValue(), phase.Name },
                TypeNameFilter = typeNames.Count == 0 && typeRegex == null ? null : new { Names = typeNames.OrderBy(n => n, StringComparer.Ordinal).ToList(), Regex = typeRegex?.ToString() },
                CandidateWalls = candidates.Count,
                TargetWalls = targets.Count,
                Excluded = excluded
            };
            var layerSpec = new { Selector = layerSelector, Indices = layerIndices };
            var patternSpec = new
            {
                Foreground = DescribeWallCustomChannel(doc, fg),
                Background = DescribeWallCustomChannel(doc, bg),
                CopyCutForegroundToSurface = copyToSurface,
                ClearSurfaceBackground = clearSurfaceBackground
            };

            if (blockers.Count > 0 || dryRun || nothingToDo)
            {
                return BuildWallCustomResult(doc, dryRun, applied: false, blockers, warnings, notes, plans, scope, layerSpec, patternSpec,
                    wallsToChange, wallsViaInPlace, null,
                    blockers.Count > 0 ? "Blocked: nothing was changed. Resolve the blockers and run again."
                    : plans.Count == 0 ? "No target walls or wall types in scope; nothing to change."
                    : nothingToDo ? "Every target layer already shows the requested cut graphics; nothing to change."
                    : "Dry run: nothing was changed. Run again with dryRun=false to apply.");
            }

            // Snapshots for the no-unintended-change readback.
            var sourceMaterialSnapshot = plans.SelectMany(p => p.Layers).Where(l => l.SourceMaterial != null)
                .GroupBy(l => l.SourceMaterial.Id.GetIdValue())
                .ToDictionary(g => g.Key, g => WallCustomGraphics.Of(g.First().SourceMaterial));
            var sourceTypeMaterials = plans.Where(p => p.Mode == "Isolate" || p.Mode == "ReuseIsolated")
                .ToDictionary(p => p.SourceType.Id.GetIdValue(), p => Enumerable.Range(0, p.SourceSnapshot.LayerCount).Select(i => p.SourceSnapshot.GetMaterialId(i)).ToList());

            // ---------- Apply: one transaction, all-or-nothing ----------
            var failures = new WallCutStrictFailures();
            using (Transaction t = new Transaction(doc, "Set wall type cut patterns (custom)"))
            {
                FailureHandlingOptions options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(failures);
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                try
                {
                    var materialByName = new Dictionary<string, Material>(StringComparer.Ordinal);
                    foreach (WallCustomTypePlan plan in plans.Where(p => p.Mode == "InPlace" || p.Mode == "Isolate"))
                    {
                        foreach (WallCustomLayerPlan layer in plan.Layers.Where(l => l.Target))
                        {
                            if (layer.MaterialAction == "NoChange")
                            {
                                layer.ResultMaterialId = layer.SourceMaterialId;
                                continue;
                            }
                            Material mat;
                            if (!materialByName.TryGetValue(layer.NewMaterialName, out mat))
                            {
                                if (layer.ExistingNewMaterial != null) mat = layer.ExistingNewMaterial;
                                else
                                {
                                    mat = layer.SourceMaterial != null
                                        ? layer.SourceMaterial.Duplicate(layer.NewMaterialName)
                                        : doc.GetElement(Material.Create(doc, layer.NewMaterialName)) as Material;
                                    if (mat == null)
                                        throw new InvalidOperationException($"Could not create material '{layer.NewMaterialName}'.");
                                    ApplyWallCustomChannel(mat, fg, foreground: true);
                                    ApplyWallCustomChannel(mat, bg, foreground: false);
                                    if (copyToSurface)
                                    {
                                        mat.SurfaceForegroundPatternId = layer.Desired.SurfaceFgPattern;
                                        if (layer.Desired.SurfaceFgColor?.IsValid == true)
                                            mat.SurfaceForegroundPatternColor = layer.Desired.SurfaceFgColor;
                                    }
                                    if (clearSurfaceBackground)
                                        mat.SurfaceBackgroundPatternId = ElementId.InvalidElementId;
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
                        foreach (WallCustomLayerPlan layer in plan.Layers.Where(l => l.Target && l.MaterialAction != "NoChange"))
                            cs.SetMaterialId(layer.Index, layer.ResultMaterialId);
                        target.SetCompoundStructure(cs);

                        string diff;
                        if (!WallGraySameAttributes(plan.SourceSnapshot, target.GetCompoundStructure(), out diff))
                            throw new InvalidOperationException($"Layer attributes of '{target.Name}' changed unexpectedly ({diff}); rolled back.");
                        plan.TargetType = target;
                    }

                    foreach (WallCustomTypePlan plan in plans.Where(p => p.Mode == "Isolate" || p.Mode == "ReuseIsolated"))
                        foreach (Wall wall in plan.Walls)
                            wall.WallType = plan.TargetType;

                    doc.Regenerate();
                    List<string> preCommit = VerifyWallCustom(doc, plans, fg, bg, sourceMaterialSnapshot, sourceTypeMaterials, notes);
                    if (preCommit.Count > 0)
                        throw new InvalidOperationException("Pre-commit check failed; every change was rolled back: " + string.Join(" | ", preCommit));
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
            List<string> verifyFailures = VerifyWallCustom(doc, plans, fg, bg, sourceMaterialSnapshot, sourceTypeMaterials, notes);
            List<WallCustomTypePlan> changed = plans.Where(p => p.Mode == "InPlace" || p.Mode == "Isolate" || p.Mode == "ReuseIsolated").ToList();
            int verifiedWalls = changed.Sum(p => p.Walls.Count(w => w.GetTypeId() == p.TargetType.Id));

            return BuildWallCustomResult(doc, dryRun: false, applied: true, blockers, warnings, notes, plans, scope, layerSpec, patternSpec,
                wallsToChange, wallsViaInPlace,
                new { CheckedTypes = changed.Count, VerifiedWalls = verifiedWalls, TargetWalls = changed.Sum(p => p.Walls.Count), Failures = verifyFailures },
                verifyFailures.Count == 0 ? "Applied and verified." : "Applied, but readback found differences; see Verification.Failures.");
        }

        /// <summary>
        /// Readback used both before commit (any finding rolls back) and after commit (reported).
        /// Checks target types, layer materials, untouched cut channels, non-cut material properties,
        /// source types/materials, and that out-of-scope instances stayed on their source type.
        /// </summary>
        private static List<string> VerifyWallCustom(Document doc, List<WallCustomTypePlan> plans,
            WallCustomChannelSpec fg, WallCustomChannelSpec bg,
            Dictionary<IdType, WallCustomGraphics> sourceMaterialSnapshot,
            Dictionary<IdType, List<ElementId>> sourceTypeMaterials, List<string> notes)
        {
            var failures = new List<string>();
            foreach (WallCustomTypePlan plan in plans.Where(p => p.Mode == "InPlace" || p.Mode == "Isolate" || p.Mode == "ReuseIsolated"))
            {
                if (plan.TargetType == null) { failures.Add($"Type '{plan.SourceType.Name}': no target type."); continue; }
                CompoundStructure cs = plan.TargetType.GetCompoundStructure();
                string diff;
                if (cs == null || !WallGraySameAttributes(plan.SourceSnapshot, cs, out diff))
                {
                    failures.Add($"Type '{plan.TargetType.Name}': layer attributes differ from the source type.");
                    continue;
                }
                foreach (WallCustomLayerPlan l in plan.Layers)
                {
                    ElementId actual = cs.GetMaterialId(l.Index);
                    if (!l.Target || l.MaterialAction == "NoChange")
                    {
                        if (actual != l.SourceMaterialId)
                            failures.Add($"Type '{plan.TargetType.Name}' layer {l.Index}: material changed although it was not selected or needed no change.");
                        continue;
                    }
                    Material m = doc.GetElement(actual) as Material;
                    WallCustomGraphics g = WallCustomGraphics.Of(m);
                    bool ok = l.SourceMaterial != null
                        ? g != null && g.Key() == l.Desired.Key() && g.SurfaceKey() == l.Desired.SurfaceKey()
                        : WallCustomGraphicsEqual(g, l.Desired, fg, bg);
                    if (!ok)
                    {
                        failures.Add($"Type '{plan.TargetType.Name}' layer {l.Index}: material graphics of '{m?.Name}' differ from the request.");
                        continue;
                    }
                    if (l.SourceMaterial == null) continue;
                    string nonCut = WallCustomNonCutDiff(l.SourceMaterial, m);
                    if (nonCut != null)
                        failures.Add($"Type '{plan.TargetType.Name}' layer {l.Index}: '{m.Name}' differs from source '{l.SourceMaterial.Name}' in {nonCut}.");
                    foreach (string asset in WallCustomAssetDiff(l.SourceMaterial, m))
                        notes.Add($"'{m.Name}' references its own {asset} element (not the source's); Material.Duplicate copied its values from '{l.SourceMaterial.Name}'.");
                }
                foreach (Wall wall in plan.Walls)
                    if (wall.GetTypeId() != plan.TargetType.Id)
                        failures.Add($"Wall {wall.Id.GetIdValue()} is not on '{plan.TargetType.Name}'.");
                if (plan.Mode == "InPlace") continue;
                foreach (IdType id in plan.OutsideScopeWallIds)
                {
                    Element e = doc.GetElement(id.ToElementId());
                    if (e == null || e.GetTypeId() != plan.SourceType.Id)
                        failures.Add($"Out-of-scope wall {id} is no longer on '{plan.SourceType.Name}'.");
                }
                List<ElementId> before;
                CompoundStructure srcNow = plan.SourceType.GetCompoundStructure();
                if (sourceTypeMaterials.TryGetValue(plan.SourceType.Id.GetIdValue(), out before)
                    && (srcNow == null || srcNow.LayerCount != before.Count || Enumerable.Range(0, srcNow.LayerCount).Any(i => srcNow.GetMaterialId(i) != before[i])))
                    failures.Add($"Source type '{plan.SourceType.Name}' layer materials changed.");
            }
            foreach (KeyValuePair<IdType, WallCustomGraphics> kv in sourceMaterialSnapshot)
            {
                Material m = doc.GetElement(kv.Key.ToElementId()) as Material;
                WallCustomGraphics actual = WallCustomGraphics.Of(m);
                if (actual == null || actual.Key() != kv.Value.Key() || actual.SurfaceKey() != kv.Value.SurfaceKey())
                    failures.Add($"Source material {kv.Key} graphics changed.");
            }
            return failures.Distinct().ToList();
        }

        private static List<IdType> ReadWallCustomIdList(JObject parameters, string key)
        {
            JToken token = parameters[key];
            if (token == null || token.Type == JTokenType.Null) return new List<IdType>();
            if (token.Type != JTokenType.Array || token.Any(t => t.Type != JTokenType.Integer || t.Value<IdType>() <= 0))
                throw new ArgumentException($"{key} must be an array of positive integer element IDs.");
            return token.Select(t => t.Value<IdType>()).Distinct().ToList();
        }

        private static WallCustomChannelSpec ParseWallCustomChannel(Document doc, JToken token, string name,
            List<FillPatternElement> allPatterns, List<string> blockers)
        {
            var spec = new WallCustomChannelSpec { Name = name };
            string key = name == "Foreground" ? "cutForeground" : "cutBackground";
            if (token == null || token.Type == JTokenType.Null) return spec;
            if (token.Type != JTokenType.Object) throw new ArgumentException($"{key} must be an object.");
            JObject o = (JObject)token;
            string action = o["action"]?.Type == JTokenType.String ? o["action"].Value<string>() : null;
            if (action != "set" && action != "preserve" && action != "clear")
                throw new ArgumentException($"{key}.action must be 'set', 'preserve', or 'clear'.");
            spec.Action = action;

            JToken idTok = o["patternId"], nameTok = o["patternName"], solidTok = o["solidFill"], colorTok = o["color"];
            bool hasId = idTok != null && idTok.Type != JTokenType.Null;
            bool hasName = nameTok != null && nameTok.Type != JTokenType.Null;
            bool solid = solidTok != null && solidTok.Type == JTokenType.Boolean && solidTok.Value<bool>();
            bool hasColor = colorTok != null && colorTok.Type != JTokenType.Null;
            int selectors = (hasId ? 1 : 0) + (hasName ? 1 : 0) + (solid ? 1 : 0);

            if (action != "set")
            {
                if (selectors > 0 || hasColor)
                    throw new ArgumentException($"{key}: patternId/patternName/solidFill/color are only allowed with action 'set'.");
                return spec;
            }
            if (selectors > 1) throw new ArgumentException($"{key}: give only one of patternId, patternName, or solidFill.");
            if (selectors == 0 && !hasColor) throw new ArgumentException($"{key}: action 'set' needs a pattern (patternId, patternName, or solidFill) and/or color.");
            if (hasColor) spec.Color = ParseWallCustomColor(colorTok, key);
            if (selectors == 0) return spec;

            spec.SetPattern = true;
            List<FillPatternElement> drafting = allPatterns.Where(p => p.GetFillPattern()?.Target == FillPatternTarget.Drafting).ToList();
            List<FillPatternElement> hits;
            if (hasId)
            {
                if (idTok.Type != JTokenType.Integer || idTok.Value<IdType>() <= 0) throw new ArgumentException($"{key}.patternId must be a positive integer.");
                spec.PatternRequest = "id " + idTok.Value<IdType>();
                var fpe = doc.GetElement(idTok.Value<IdType>().ToElementId()) as FillPatternElement;
                if (fpe == null) { blockers.Add($"{key}: element {idTok} is not a fill pattern."); return spec; }
                if (fpe.GetFillPattern()?.Target != FillPatternTarget.Drafting) { blockers.Add($"{key}: fill pattern '{fpe.Name}' ({idTok}) is a Model pattern; only Drafting patterns are accepted."); return spec; }
                hits = new List<FillPatternElement> { fpe };
            }
            else if (solid)
            {
                spec.PatternRequest = "built-in Solid Fill";
                hits = drafting.Where(p => p.GetFillPattern().IsSolidFill).ToList();
            }
            else
            {
                if (nameTok.Type != JTokenType.String || string.IsNullOrEmpty(nameTok.Value<string>())) throw new ArgumentException($"{key}.patternName must be a non-empty string.");
                string n = nameTok.Value<string>();
                spec.PatternRequest = "name '" + n + "'";
                hits = drafting.Where(p => string.Equals(p.Name, n, StringComparison.Ordinal)).ToList();
                if (hits.Count == 0)
                {
                    bool model = allPatterns.Any(p => string.Equals(p.Name, n, StringComparison.Ordinal));
                    List<string> near = drafting.Where(p => string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase) || p.Name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)
                        .Select(p => $"'{p.Name}' ({p.Id.GetIdValue()})").Take(10).ToList();
                    blockers.Add(model
                        ? $"{key}: '{n}' exists only as a Model fill pattern; only Drafting patterns are accepted."
                        : $"{key}: no Drafting fill pattern is named exactly '{n}'." + (near.Count > 0 ? " Close matches: " + string.Join(", ", near) : ""));
                    return spec;
                }
            }
            if (hits.Count != 1)
            {
                blockers.Add($"{key}: {spec.PatternRequest} is ambiguous ({hits.Count} Drafting patterns: {string.Join(", ", hits.Select(p => $"'{p.Name}' ({p.Id.GetIdValue()})"))}); pass patternId.");
                return spec;
            }
            spec.PatternId = hits[0].Id;
            spec.PatternName = hits[0].Name;
            return spec;
        }

        private static Color ParseWallCustomColor(JToken token, string key)
        {
            int[] rgb = null;
            if (token.Type == JTokenType.Array && token.Count() == 3 && token.All(t => t.Type == JTokenType.Integer))
                rgb = token.Select(t => t.Value<int>()).ToArray();
            else if (token.Type == JTokenType.Object && new[] { "r", "g", "b" }.All(k => token[k]?.Type == JTokenType.Integer))
                rgb = new[] { token["r"].Value<int>(), token["g"].Value<int>(), token["b"].Value<int>() };
            if (rgb == null || rgb.Any(v => v < 0 || v > 255))
                throw new ArgumentException($"{key}.color must be [r,g,b] or {{r,g,b}} with integers 0-255.");
            return new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
        }

        private static List<int> SelectWallCustomLayers(CompoundStructure cs, string selector, List<int> indices, out string rule)
        {
            if (indices != null)
            {
                rule = "Explicit layer indices";
                return indices.Where(i => i < cs.LayerCount).ToList();
            }
            if (selector == "Primary") return SelectWallCutPrincipalLayers(cs, out rule);
            List<int> solid = Enumerable.Range(0, cs.LayerCount)
                .Where(i => cs.GetLayerWidth(i) > WallCutLengthTolFt && cs.GetLayerFunction(i) != MaterialFunctionAssignment.Membrane)
                .ToList();
            if (selector == "Structure")
            {
                rule = "Structure layers (no fallback)";
                return solid.Where(i => cs.GetLayerFunction(i) == MaterialFunctionAssignment.Structure).ToList();
            }
            if (selector == "Core")
            {
                rule = "Layers inside the core boundary (no fallback)";
                int first = cs.GetFirstCoreLayerIndex(), last = cs.GetLastCoreLayerIndex();
                return first >= 0 && last >= first ? solid.Where(i => i >= first && i <= last).ToList() : new List<int>();
            }
            rule = "All non-membrane layers with thickness";
            return solid;
        }

        private static void ApplyWallCustomChannel(Material mat, WallCustomChannelSpec spec, bool foreground)
        {
            if (spec.Action == "preserve") return;
            if (spec.Action == "clear")
            {
                if (foreground) mat.CutForegroundPatternId = ElementId.InvalidElementId;
                else mat.CutBackgroundPatternId = ElementId.InvalidElementId;
                return;
            }
            if (spec.SetPattern)
            {
                if (foreground) mat.CutForegroundPatternId = spec.PatternId;
                else mat.CutBackgroundPatternId = spec.PatternId;
            }
            if (spec.Color != null)
            {
                if (foreground) mat.CutForegroundPatternColor = spec.Color;
                else mat.CutBackgroundPatternColor = spec.Color;
            }
        }

        /// <summary>Compares the channels the request controls; a cleared pattern ignores color (Revit keeps it but it has no effect).</summary>
        private static bool WallCustomGraphicsEqual(WallCustomGraphics a, WallCustomGraphics b, WallCustomChannelSpec fg, WallCustomChannelSpec bg)
        {
            if (a == null || b == null) return false;
            if (a.FgPattern != b.FgPattern || a.BgPattern != b.BgPattern) return false;
            if (fg.Color != null && ColorKey(a.FgColor) != ColorKey(b.FgColor)) return false;
            if (bg.Color != null && ColorKey(a.BgColor) != ColorKey(b.BgColor)) return false;
            if (a.SurfaceFgPattern != b.SurfaceFgPattern || a.SurfaceBgPattern != b.SurfaceBgPattern) return false;
            if (b.SurfaceFgColor?.IsValid == true && ColorKey(a.SurfaceFgColor) != ColorKey(b.SurfaceFgColor)) return false;
            if (b.SurfaceBgColor?.IsValid == true && ColorKey(a.SurfaceBgColor) != ColorKey(b.SurfaceBgColor)) return false;
            return true;
        }

        /// <summary>Non-cut properties a Material.Duplicate copy must share with its source. Null when equal.</summary>
        private static string WallCustomNonCutDiff(Material a, Material b)
        {
            if (ColorKey(a.Color) != ColorKey(b.Color) || a.Transparency != b.Transparency
                || a.Shininess != b.Shininess || a.Smoothness != b.Smoothness || a.UseRenderAppearanceForShading != b.UseRenderAppearanceForShading) return "shading";
            if (!string.Equals(a.MaterialClass, b.MaterialClass, StringComparison.Ordinal) || !string.Equals(a.MaterialCategory, b.MaterialCategory, StringComparison.Ordinal)) return "identity class/category";
            return null;
        }

        /// <summary>Asset slots where the copy references a different element than its source (one assigned, the other not, is reported too).</summary>
        private static IEnumerable<string> WallCustomAssetDiff(Material a, Material b)
        {
            if (a.AppearanceAssetId != b.AppearanceAssetId) yield return "appearance asset";
            if (a.StructuralAssetId != b.StructuralAssetId) yield return "physical asset";
            if (a.ThermalAssetId != b.ThermalAssetId) yield return "thermal asset";
        }

        private static string ColorKey(Color c)
        {
            return c == null || !c.IsValid ? "none" : c.Red + "," + c.Green + "," + c.Blue;
        }

        private static string WallCustomHash(string s)
        {
            uint h = 2166136261;
            foreach (byte b in Encoding.UTF8.GetBytes(s)) { h ^= b; h *= 16777619; }
            return h.ToString("X8", CultureInfo.InvariantCulture);
        }

        private static object DescribeWallCustomChannel(Document doc, WallCustomChannelSpec s)
        {
            return new
            {
                Action = s.Action,
                Request = s.PatternRequest,
                PatternId = s.PatternId != ElementId.InvalidElementId ? (IdType?)s.PatternId.GetIdValue() : null,
                s.PatternName,
                Rgb = s.Color == null ? null : new[] { (int)s.Color.Red, s.Color.Green, s.Color.Blue }
            };
        }

        private static object DescribeWallCustomGraphics(Document doc, WallCustomGraphics g)
        {
            if (g == null) return null;
            Func<ElementId, object> pat = id => id == ElementId.InvalidElementId ? null
                : new { Id = id.GetIdValue(), Name = doc.GetElement(id)?.Name };
            Func<Color, int[]> rgb = c => c == null || !c.IsValid ? null : new[] { (int)c.Red, c.Green, c.Blue };
            return new { ForegroundPattern = pat(g.FgPattern), ForegroundRgb = rgb(g.FgColor), BackgroundPattern = pat(g.BgPattern), BackgroundRgb = rgb(g.BgColor) };
        }

        private object BuildWallCustomResult(Document doc, bool dryRun, bool applied, List<string> blockers, List<string> warnings,
            List<string> notes, List<WallCustomTypePlan> plans, object scope, object layerSpec, object patternSpec,
            int wallsToChange, int wallsViaInPlace, object verification, string message)
        {
            return new
            {
                Success = blockers.Count == 0,
                PatternMode = "Custom",
                DryRun = dryRun,
                Applied = applied,
                Message = message,
                Scope = scope,
                LayerSelection = layerSpec,
                CutPatterns = patternSpec,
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
                    MaterialsToCreate = plans.SelectMany(p => p.Layers).Where(l => l.MaterialAction == "Duplicate" || l.MaterialAction == "CreateBlank")
                        .Select(l => l.NewMaterialName).Distinct().Count(),
                    MaterialsReused = plans.SelectMany(p => p.Layers).Where(l => l.MaterialAction == "Reuse")
                        .Select(l => l.NewMaterialName).Distinct().Count(),
                },
                Mappings = plans.Select(p =>
                {
                    CompoundStructure cs = p.SourceSnapshot;
                    return new
                    {
                        SourceTypeId = p.SourceType.Id.GetIdValue(),
                        SourceTypeName = p.SourceType.Name,
                        RequestedByTypeId = p.ExplicitType,
                        p.Mode,
                        p.ModeReason,
                        TargetTypeId = p.TargetType?.Id.GetIdValue(),
                        p.TargetTypeName,
                        WallCount = p.Walls.Count,
                        WallIds = p.Walls.Select(w => w.Id.GetIdValue()).ToList(),
                        OutsideScopeInstanceCount = p.OutsideScopeWallIds.Count,
                        p.GroupedWallIds,
                        p.StackedMemberWallIds,
                        p.LayerRule,
                        Layers = cs == null ? null : p.Layers.Select(l => new
                        {
                            l.Index,
                            Function = cs.GetLayerFunction(l.Index).ToString(),
                            WidthMm = Math.Round(cs.GetLayerWidth(l.Index) * 304.8, 2),
                            Selected = l.Target,
                            SourceMaterialId = l.SourceMaterialId != ElementId.InvalidElementId ? (IdType?)l.SourceMaterialId.GetIdValue() : null,
                            SourceMaterialName = l.SourceMaterial?.Name,
                            l.ByCategory,
                            Current = l.Target ? DescribeWallCustomGraphics(doc, l.Current) : null,
                            Desired = l.Target ? DescribeWallCustomGraphics(doc, l.Desired) : null,
                            l.MaterialAction,
                            l.NewMaterialName,
                            NewMaterialId = l.ResultMaterialId != ElementId.InvalidElementId && l.MaterialAction != "NoChange" ? (IdType?)l.ResultMaterialId.GetIdValue()
                                : l.ExistingNewMaterial != null ? (IdType?)l.ExistingNewMaterial.Id.GetIdValue() : null
                        }).ToList()
                    };
                }).ToList(),
                Blockers = blockers,
                Warnings = warnings.Distinct().ToList(),
                Notes = notes.Distinct().ToList(),
                Verification = verification
            };
        }
    }
}
