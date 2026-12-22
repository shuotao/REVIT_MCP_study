using System;
using System.Collections.Generic;
using System.IO;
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
    /// <summary>
    /// load_family: the canonical "load a .rfa from disk into an open project" command.
    ///
    /// Merged from two fork contributions (harvest wave H5):
    ///  - 7alexhuang-ux: load_family with typeNames (LoadFamilySymbol), non-failing already-loaded handling.
    ///  - CWLIN: load_family_from_path with targetProject selection, status values, per-type length parameters,
    ///    placement-type guidance and optional activation of the target project.
    ///
    /// The .rfa path is always supplied by the caller (absolute path); nothing is hardcoded. Replacing an existing family
    /// is explicit: overwrite=true reloads from the file, and overwriteParameterValues=true additionally replaces the
    /// type parameter values already in the project (only meaningful with overwrite=true).
    /// </summary>
    public partial class CommandExecutor
    {
        #region load_family

        private const double LoadFamilyMmPerFt = 304.8;

        /// <summary>IFamilyLoadOptions: replace an existing family only when the caller asked for it.</summary>
        private class LoadFamilyOptions : IFamilyLoadOptions
        {
            private readonly bool _overwrite;
            private readonly bool _overwriteParameterValues;

            public LoadFamilyOptions(bool overwrite, bool overwriteParameterValues)
            {
                _overwrite = overwrite;
                _overwriteParameterValues = overwrite && overwriteParameterValues;
            }

            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = _overwriteParameterValues;
                return _overwrite;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Family;
                overwriteParameterValues = _overwriteParameterValues;
                return _overwrite;
            }
        }

        /// <summary>
        /// Parameters: familyPath (absolute .rfa; filePath accepted as alias), typeNames (only these types),
        /// overwrite (default false), overwriteParameterValues (default false), targetProject (title or full path; default
        /// active project, else the only open project), activateProject (default false).
        /// </summary>
        private object LoadFamily(JObject parameters)
        {
            string familyPath = (parameters["familyPath"] ?? parameters["filePath"])?.Value<string>()?.Trim().Trim('"');
            bool overwrite = parameters["overwrite"]?.Value<bool>() ?? false;
            bool overwriteValues = parameters["overwriteParameterValues"]?.Value<bool>() ?? false;
            bool activate = parameters["activateProject"]?.Value<bool>() ?? false;
            string target = parameters["targetProject"]?.Value<string>()?.Trim();
            var typeNames = (parameters["typeNames"] as JArray)?
                .Select(t => t?.Value<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .Distinct()
                .ToList() ?? new List<string>();
            var warnings = new List<string>();

            if (string.IsNullOrWhiteSpace(familyPath))
                throw new ArgumentException("familyPath is required (absolute path of a .rfa file).");
            if (!Path.IsPathRooted(familyPath))
                throw new ArgumentException($"familyPath must be an absolute path: {familyPath}");
            if (!string.Equals(Path.GetExtension(familyPath), ".rfa", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"familyPath must be a .rfa file: {familyPath}");
            if (!File.Exists(familyPath))
                throw new FileNotFoundException($"Family file not found: {familyPath}");
            if (overwriteValues && !overwrite)
                warnings.Add("overwriteParameterValues has no effect without overwrite=true.");

            Document active = _uiApp.ActiveUIDocument?.Document;
            Document project = ResolveLoadFamilyTarget(active, target);
            if (project.IsReadOnly)
                throw new InvalidOperationException($"Project \"{project.Title}\" is read-only.");
            if (project.IsModifiable)
                throw new InvalidOperationException($"Project \"{project.Title}\" has an open transaction; finish or cancel the current edit in Revit first.");

            // Revit names a family loaded from a file after the file
            string familyName = Path.GetFileNameWithoutExtension(familyPath);
            Family existing = LoadFamilyFindFamily(project, familyName);
            bool alreadyLoaded = existing != null;
            IdType? previousFamilyId = existing?.Id.GetIdValue();
            Family family = existing;
            string status;
            List<string> loadedTypeNames = null;
            List<string> missingTypeNames = null;

            if (alreadyLoaded && !overwrite && typeNames.Count == 0)
            {
                status = "already_loaded";
                warnings.Add($"A family named \"{existing.Name}\" is already in the project and was used as is (overwrite=false). Its types may differ from the file.");
            }
            else
            {
                var options = new LoadFamilyOptions(overwrite, overwriteValues);
                bool changed = false;
                using (var trans = new Transaction(project, "MCP: Load family"))
                {
                    trans.Start();
                    try
                    {
                        if (typeNames.Count == 0)
                        {
                            // LoadFamily returns false when nothing changed (same family already there)
                            if (project.LoadFamily(familyPath, options, out Family loaded) && loaded != null)
                            {
                                family = loaded;
                                changed = true;
                            }
                        }
                        else
                        {
                            loadedTypeNames = new List<string>();
                            missingTypeNames = new List<string>();
                            foreach (string typeName in typeNames)
                            {
                                if (!overwrite && family != null && LoadFamilyFindSymbol(project, family, typeName) != null)
                                    continue; // type already in the project and no overwrite requested

                                FamilySymbol symbol;
                                bool ok = overwrite
                                    ? project.LoadFamilySymbol(familyPath, typeName, options, out symbol)
                                    : project.LoadFamilySymbol(familyPath, typeName, out symbol);

                                if (symbol == null && family == null)
                                    family = LoadFamilyFindFamily(project, familyName);
                                if (symbol == null && family != null)
                                    symbol = LoadFamilyFindSymbol(project, family, typeName);

                                if (symbol != null)
                                {
                                    family = symbol.Family;
                                    if (ok)
                                    {
                                        loadedTypeNames.Add(typeName);
                                        changed = true;
                                    }
                                }
                                else
                                {
                                    missingTypeNames.Add(typeName);
                                }
                            }
                        }

                        if (family == null)
                            family = LoadFamilyFindFamily(project, familyName);

                        if (family == null)
                        {
                            trans.RollBack();
                            string reason = missingTypeNames != null && missingTypeNames.Count > 0
                                ? $"Type(s) not found in the family file: {string.Join(", ", missingTypeNames)}"
                                : "LoadFamily returned false and no such family exists in the project.";
                            throw new InvalidOperationException(reason);
                        }

                        trans.Commit();
                    }
                    catch (InvalidOperationException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (trans.HasStarted() && !trans.HasEnded())
                            trans.RollBack();
                        throw new InvalidOperationException(
                            $"LoadFamily failed for {familyPath} ({ex.GetType().Name}: {ex.Message}). A family saved in a newer Revit version, or a category that cannot be loaded into a project, are the usual causes.");
                    }
                }

                if (changed)
                {
                    status = alreadyLoaded ? "reloaded" : "loaded";
                }
                else
                {
                    status = alreadyLoaded ? "unchanged" : "loaded";
                    if (alreadyLoaded)
                        warnings.Add("LoadFamily reported that nothing changed (same family already in the project); the existing family is returned.");
                }
            }

            // ---- describe the family ----
            string categoryName = null, builtInCategory = null;
            try
            {
                Category cat = family.FamilyCategory;
                categoryName = cat?.Name;
                if (cat != null)
                {
                    string bic = Enum.ToObject(typeof(BuiltInCategory), cat.Id.GetIdValue()).ToString();
                    if (bic.StartsWith("OST_", StringComparison.Ordinal)) builtInCategory = bic;
                }
            }
            catch { }

            string hosting = null;
            try { hosting = family.get_Parameter(BuiltInParameter.FAMILY_HOSTING_BEHAVIOR)?.AsValueString(); } catch { }

            FamilyPlacementType placementType = family.FamilyPlacementType;
            string placementNote;
            switch (placementType)
            {
                case FamilyPlacementType.OneLevelBased:
                    placementNote = "level-based: place_family_instances without hostId (levelName + z)"; break;
                case FamilyPlacementType.OneLevelBasedHosted:
                    placementNote = "hosted: place_family_instances needs hostId (wall, ceiling, floor ... per hostingBehavior)"; break;
                case FamilyPlacementType.WorkPlaneBased:
                    placementNote = "work-plane / face based: place_family_instances with hostId places it on the host face"; break;
                default:
                    placementNote = $"{placementType}: not supported by place_family_instances"; break;
            }

            var symbols = family.GetFamilySymbolIds()
                .Select(id => project.GetElement(id) as FamilySymbol)
                .Where(s => s != null)
                .OrderBy(s => s.Name)
                .Select(s => new
                {
                    ElementId = s.Id.GetIdValue(),
                    Name = s.Name,
                    Category = s.Category?.Name ?? family.FamilyCategory?.Name,
                    IsActive = s.IsActive,
                    LengthParams = LoadFamilyLengthParams(s)
                })
                .ToList();

            // ---- optional activation of the target project (placement tools act on the active document) ----
            bool activated = false;
            bool isActive = active != null && project.Equals(active);
            if (!isActive && activate)
            {
                string projPath = null;
                try { projPath = project.PathName; } catch { }
                if (string.IsNullOrEmpty(projPath))
                {
                    warnings.Add($"Project \"{project.Title}\" was never saved, so it cannot be activated by path; switch to it in Revit before placing.");
                }
                else
                {
                    try { _uiApp.OpenAndActivateDocument(projPath); activated = true; }
                    catch (Exception ex) { warnings.Add($"Family loaded, but switching to \"{project.Title}\" failed ({ex.GetType().Name}: {ex.Message}). Switch in Revit before placing."); }
                }
            }
            else if (!isActive)
            {
                warnings.Add("The target project is not the active document; placement tools act on the active document (set activateProject=true to switch).");
            }

            return new
            {
                Success = true,
                Status = status,
                AlreadyLoaded = alreadyLoaded,
                FamilyPath = familyPath,
                FamilyId = family.Id.GetIdValue(),
                PreviousFamilyId = previousFamilyId,
                FamilyName = family.Name,
                Category = categoryName,
                BuiltInCategory = builtInCategory,
                PlacementType = placementType.ToString(),
                HostingBehavior = hosting,
                PlacementNote = placementNote,
                TargetProject = project.Title,
                Activated = activated,
                SymbolCount = symbols.Count,
                Symbols = symbols,
                LoadedTypeNames = loadedTypeNames,
                MissingTypeNames = missingTypeNames,
                Warnings = warnings
            };
        }

        /// <summary>Open, non-family, non-link project documents.</summary>
        private List<Document> LoadFamilyOpenProjects()
        {
            var list = new List<Document>();
            foreach (Document d in _uiApp.Application.Documents)
            {
                if (d == null || d.IsFamilyDocument || d.IsLinked) continue;
                list.Add(d);
            }

            return list;
        }

        private Document ResolveLoadFamilyTarget(Document active, string target)
        {
            List<Document> projects = LoadFamilyOpenProjects();
            string projectList = projects.Count == 0
                ? "(no project is open)"
                : string.Join(", ", projects.Select(d => $"\"{d.Title}\""));

            if (!string.IsNullOrEmpty(target))
            {
                string targetNoExt = LoadFamilyStripRvt(target);
                var matches = projects.Where(d =>
                {
                    string title = d.Title ?? string.Empty;
                    string path = null;
                    try { path = d.PathName; } catch { }
                    return string.Equals(title, target, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(LoadFamilyStripRvt(title), targetNoExt, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrEmpty(path) && Path.IsPathRooted(target)
                            && string.Equals(Path.GetFullPath(path), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase));
                }).ToList();
                if (matches.Count != 1)
                    throw new InvalidOperationException($"targetProject \"{target}\" matched {matches.Count} open projects. Open projects: {projectList}");
                return matches[0];
            }

            if (active != null && !active.IsFamilyDocument)
                return active;

            if (projects.Count != 1)
                throw new InvalidOperationException($"The active document is a family or missing, and {projects.Count} projects are open; give targetProject. Open projects: {projectList}");
            return projects[0];
        }

        private static string LoadFamilyStripRvt(string name)
        {
            return name != null && name.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - 4)
                : name;
        }

        /// <summary>Type-level length parameters (mm) so a follow-up duplicate-and-resize flow knows what can be adjusted.</summary>
        private static SortedDictionary<string, object> LoadFamilyLengthParams(FamilySymbol symbol)
        {
            var lengths = new SortedDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (Parameter p in symbol.Parameters)
            {
                try
                {
                    if (p.StorageType != StorageType.Double || p.Definition == null) continue;
                    if (p.Definition.GetDataType() != SpecTypeId.Length) continue;
                    string n = p.Definition.Name;
                    if (string.IsNullOrEmpty(n) || lengths.ContainsKey(n)) continue;
                    lengths[n] = new { Mm = Math.Round(p.AsDouble() * LoadFamilyMmPerFt, 2), ReadOnly = p.IsReadOnly };
                }
                catch { }
            }

            return lengths;
        }

        private static Family LoadFamilyFindFamily(Document doc, string familyName)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase));
        }

        private static FamilySymbol LoadFamilyFindSymbol(Document doc, Family family, string typeName)
        {
            return family.GetFamilySymbolIds()
                .Select(id => doc.GetElement(id) as FamilySymbol)
                .FirstOrDefault(s => s != null && string.Equals(s.Name, typeName, StringComparison.Ordinal));
        }

        #endregion
    }
}
