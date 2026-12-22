using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using RevitMCP.Core.PlanData;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        #region PDF 平面轉 Revit：preview_plan_data / create_floor_from_plan_data（JW 本機修改 2026-12-16）

        // plan_data.json 的檢查與收點在 Core/PlanData/PlanDataPrepare.cs（純 C#，有測試）；這裡只做 Revit 的事：
        // 找樓層、對類型、建構件。方法見 domain/pdf-plan-to-model.md。
        //
        // 交易設計：整層一個 TransactionGroup，每個構件一筆 Transaction。
        // 不用「一筆 Transaction 裡逐件 SubTransaction」：子交易只接得住 API 丟的例外，
        // Revit 的「錯誤」等級失敗要到外層提交才處理，那時壞一道牆會讓整層回滾。
        // 每件一筆 Transaction，失敗處理器在該件提交時就把它回滾，其餘照留；最後 Assimilate 成一個復原步驟。
        // 也因此不需要在子交易裡 Regenerate（見 domain/revit-regenerate-in-subtransaction.md）。

        private const double PdFt = 304.8;
        private const double PdSqFtToM2 = 0.09290304;

        private sealed class PdTypeOption
        {
            public ElementType Type;
            public string FullName;
            public string ShortName;
            public double? SizeMm;
        }

        private sealed class PdTypePick
        {
            public string Category;   // walls / floors / doors / windows / columns
            public string Code;       // 圖面代號（JSON 的 type）；空字串 = 沒寫
            public string Target;     // 實際拿去比對的名稱（type_map 對到的或代號本身）
            public string Source;     // type_map / exactName / projectDefault
            public ElementType Type;
            public string Problem;
            public double? SizeMm;
            public List<string> UsedBy = new List<string>();
            public List<PdTypeOption> Options;
        }

        private sealed class PdContext
        {
            public Document Doc;
            public PreparedPlan Plan;
            public Level Level;
            public string LevelSource;
            public List<string> Risks = new List<string>();
            public Dictionary<string, PdTypePick> Picks = new Dictionary<string, PdTypePick>(StringComparer.Ordinal);
            public HashSet<string> GridNameClashes = new HashSet<string>(StringComparer.Ordinal);
            public ViewPlan TagView;
        }

        /// <summary>每件一筆交易用的失敗處理器：警告刪掉並記下；錯誤記下並要求回滾這一件。</summary>
        private sealed class PdFailureCollector : IFailuresPreprocessor
        {
            public readonly List<string> Warnings = new List<string>();
            public readonly List<string> Errors = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                bool hasError = false;
                foreach (var message in accessor.GetFailureMessages())
                {
                    string text;
                    try { text = message.GetDescriptionText(); }
                    catch { text = "(無法讀取訊息)"; }

                    if (message.GetSeverity() == FailureSeverity.Warning)
                    {
                        Warnings.Add(text);
                        accessor.DeleteWarning(message);
                    }
                    else
                    {
                        Errors.Add(text);
                        hasError = true;
                    }
                }
                return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        private object PreviewPlanData(JObject parameters)
        {
            var ctx = PdPrepare(parameters);
            return PdReport(ctx, dryRun: null);
        }

        private object CreateFloorFromPlanData(JObject parameters)
        {
            var ctx = PdPrepare(parameters);
            bool dryRun = parameters?["dryRun"]?.Type == JTokenType.Boolean ? parameters["dryRun"].Value<bool>() : true;

            var unresolved = ctx.Picks.Values.Where(p => p.Type == null).ToList();
            if (unresolved.Count > 0)
            {
                throw new Exception(
                    $"有 {unresolved.Count} 個類型對不上，整批不建：" +
                    string.Join("；", unresolved.Select(p => $"{p.Category} {(p.Code.Length > 0 ? p.Code : "(未寫 type)")}：{p.Problem}")) +
                    "。請先用 preview_plan_data 看建議，請使用者選定後寫進 JSON 的 type_map。");
            }

            if (dryRun) return PdReport(ctx, dryRun: true);
            return PdBuild(ctx);
        }

        // ---------- 準備：讀 JSON、找樓層、對類型 ----------

        private PdContext PdPrepare(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument?.Document ?? throw new Exception("沒有開啟中的 Revit 專案。");
            if (doc.IsFamilyDocument) throw new Exception("請在專案裡執行，不能在族群編輯器裡建模。");

            JObject raw = PdLoad(parameters);
            PreparedPlan plan;
            try
            {
                plan = PlanDataPrepare.Prepare(raw);
            }
            catch (PlanDataException ex)
            {
                throw new Exception("plan_data 沒通過檢查，沒有改模型：\n" + string.Join("\n", ex.Errors));
            }

            var ctx = new PdContext { Doc = doc, Plan = plan };
            ctx.Level = PdResolveLevel(doc, parameters?["levelName"]?.Value<string>(), plan.Level, out ctx.LevelSource);
            ctx.Risks.AddRange(PlanDataPrepare.Risks(plan));

            if (plan.LevelElevationMm != null)
            {
                double actual = ctx.Level.Elevation * PdFt;
                if (Math.Abs(actual - plan.LevelElevationMm.Value) > 5)
                    ctx.Risks.Add(string.Format(CultureInfo.InvariantCulture,
                        "樓層「{0}」在專案裡是 {1:0} mm，JSON 寫 {2:0} mm。沿用專案標高，不移動樓層。", ctx.Level.Name, actual, plan.LevelElevationMm.Value));
            }

            PdResolveTypes(ctx);

            var existingGrids = new HashSet<string>(
                new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().Select(g => g.Name), StringComparer.Ordinal);
            foreach (var g in plan.Grids)
            {
                if (g.Name.Length > 0 && existingGrids.Contains(g.Name))
                {
                    ctx.GridNameClashes.Add(g.Name);
                    ctx.Risks.Add($"略過軸網 {g.Name}：專案已有同名軸線，不覆蓋。");
                }
            }

            ctx.TagView = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == ctx.Level.Id);
            if (plan.Rooms.Count > 0 && ctx.TagView == null)
                ctx.Risks.Add($"樓層「{ctx.Level.Name}」沒有樓層平面，房間會建立但不放標籤。");

            return ctx;
        }

        private static JObject PdLoad(JObject parameters)
        {
            string path = parameters?["planDataPath"]?.Value<string>();
            JToken inline = parameters?["planData"];
            bool hasPath = !string.IsNullOrWhiteSpace(path);
            bool hasInline = inline != null && inline.Type != JTokenType.Null;
            if (hasPath == hasInline)
                throw new Exception("planDataPath 與 planData 要給一個，而且只能給一個。");

            if (hasInline)
            {
                if (inline is JObject obj) return obj;
                throw new Exception("planData 必須是物件。");
            }

            if (!File.Exists(path)) throw new Exception($"找不到檔案：{path}");
            try
            {
                // File.ReadAllText 會自動去掉 UTF-8 BOM
                return JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                throw new Exception($"JSON 無法解析：{ex.Message}");
            }
        }

        /// <summary>樓層：參數 levelName → JSON level → 目前樓層平面。只接受完全相同（或只差大小寫且唯一），不做部分比對。</summary>
        private Level PdResolveLevel(Document doc, string fromParam, string fromJson, out string source)
        {
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            string wanted = null;
            source = null;
            if (!string.IsNullOrWhiteSpace(fromParam)) { wanted = fromParam.Trim(); source = "levelName"; }
            else if (!string.IsNullOrWhiteSpace(fromJson)) { wanted = fromJson.Trim(); source = "json"; }

            if (wanted == null)
            {
                if (_uiApp.ActiveUIDocument.ActiveView is ViewPlan vp && !vp.IsTemplate && vp.GenLevel != null)
                {
                    source = "activeView";
                    return vp.GenLevel;
                }
                throw new Exception("JSON 沒有 level、也沒給 levelName，而目前視圖不是樓層平面，無法決定樓層。");
            }

            var exact = levels.Where(l => l.Name == wanted).ToList();
            if (exact.Count == 1) return exact[0];
            var loose = levels.Where(l => string.Equals(l.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (loose.Count == 1) return loose[0];
            throw new Exception(
                $"找不到樓層「{wanted}」（不會自動新增樓層）。專案裡的樓層：" +
                string.Join("、", levels.OrderBy(l => l.Elevation).Select(l => l.Name)) + "。");
        }

        private void PdResolveTypes(PdContext ctx)
        {
            Document doc = ctx.Doc;
            var catalogs = new Dictionary<string, List<PdTypeOption>>(StringComparer.Ordinal)
            {
                ["walls"] = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                    .Where(t => t.Kind == WallKind.Basic)
                    .Select(t => PdOption(t, t.Width * PdFt)).ToList(),
                ["floors"] = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                    .Select(t => PdOption(t, PdCompoundWidthMm(t))).ToList(),
                ["doors"] = PdSymbols(doc, BuiltInCategory.OST_Doors),
                ["windows"] = PdSymbols(doc, BuiltInCategory.OST_Windows),
                ["columns:structural"] = PdSymbols(doc, BuiltInCategory.OST_StructuralColumns),
                ["columns:architectural"] = PdSymbols(doc, BuiltInCategory.OST_Columns),
            };

            var plan = ctx.Plan;
            foreach (var w in plan.Walls) PdNeed(ctx, catalogs, "walls", "walls", w.Type, w.ThicknessMm, w.Id);
            foreach (var f in plan.Floors) PdNeed(ctx, catalogs, "floors", "floors", f.Type, f.ThicknessMm, f.Id);
            foreach (var o in plan.Openings)
            {
                string cat = o.Category == "Windows" ? "windows" : "doors";
                PdNeed(ctx, catalogs, cat, cat, o.Type, o.WidthMm, o.Id);
            }
            foreach (var c in plan.Columns)
                PdNeed(ctx, catalogs, "columns", "columns:" + c.Kind, c.Type, c.WidthMm, c.Id);
        }

        private static string PdKey(string catalogKey, string code) => catalogKey + "\u0001" + code;

        private void PdNeed(PdContext ctx, Dictionary<string, List<PdTypeOption>> catalogs,
            string mapKey, string catalogKey, string code, double? size, string usedBy)
        {
            string key = PdKey(catalogKey, code);
            if (ctx.Picks.TryGetValue(key, out PdTypePick existing))
            {
                existing.UsedBy.Add(usedBy);
                if (existing.SizeMm == null) existing.SizeMm = size;
                return;
            }

            var options = catalogs[catalogKey];
            var pick = new PdTypePick { Category = catalogKey, Code = code, SizeMm = size, Options = options };
            pick.UsedBy.Add(usedBy);
            ctx.Picks[key] = pick;

            if (options.Count == 0)
            {
                pick.Problem = "專案裡沒有這一類的類型，請先載入族群";
                return;
            }

            if (code.Length == 0)
            {
                ElementId defaultId = PdDefaultTypeId(ctx.Doc, catalogKey);
                var match = options.FirstOrDefault(o => defaultId != null && o.Type.Id == defaultId);
                if (match != null)
                {
                    pick.Type = match.Type;
                    pick.Target = match.FullName;
                    pick.Source = "projectDefault";
                }
                else
                {
                    pick.Problem = "JSON 沒寫 type，專案也沒有可用的預設類型";
                }
                return;
            }

            ctx.Plan.TypeMap.TryGetValue(mapKey, out Dictionary<string, string> map);
            string mapped = null;
            if (map != null && map.TryGetValue(code, out string m) && m.Length > 0) mapped = m;
            pick.Target = mapped ?? code;

            var full = options.Where(o => o.FullName == pick.Target).ToList();
            var shortMatches = full.Count > 0 ? full : options.Where(o => o.ShortName == pick.Target).ToList();
            if (shortMatches.Count == 1)
            {
                pick.Type = shortMatches[0].Type;
                pick.Source = mapped != null ? "type_map" : "exactName";
            }
            else if (shortMatches.Count > 1)
            {
                pick.Problem = $"「{pick.Target}」同時符合多個類型：" + string.Join("、", shortMatches.Select(o => o.FullName)) + "，請在 type_map 寫「族群名: 類型名」";
            }
            else
            {
                pick.Problem = mapped != null
                    ? $"type_map 指向「{mapped}」，專案裡沒有這個類型"
                    : "type_map 沒有對照，專案裡也沒有同名類型";
            }
        }

        private static PdTypeOption PdOption(ElementType t, double? sizeMm)
        {
            string family = t.FamilyName ?? "";
            return new PdTypeOption
            {
                Type = t,
                ShortName = t.Name,
                FullName = family.Length > 0 ? family + ": " + t.Name : t.Name,
                SizeMm = sizeMm,
            };
        }

        private static double? PdCompoundWidthMm(HostObjAttributes t)
        {
            try
            {
                var cs = t.GetCompoundStructure();
                return cs == null ? (double?)null : cs.GetWidth() * PdFt;
            }
            catch
            {
                return null;
            }
        }

        private static List<PdTypeOption> PdSymbols(Document doc, BuiltInCategory category)
        {
            return new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(category)
                .Cast<FamilySymbol>()
                .Select(s => PdOption(s, PdSymbolWidthMm(s)))
                .ToList();
        }

        private static double? PdSymbolWidthMm(FamilySymbol symbol)
        {
            foreach (var bip in new[] { BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM })
            {
                Parameter p = symbol.get_Parameter(bip);
                if (p != null && p.HasValue && p.StorageType == StorageType.Double) return p.AsDouble() * PdFt;
            }
            return null;
        }

        private static ElementId PdDefaultTypeId(Document doc, string catalogKey)
        {
            try
            {
                switch (catalogKey)
                {
                    case "walls": return doc.GetDefaultElementTypeId(ElementTypeGroup.WallType);
                    case "floors": return doc.GetDefaultElementTypeId(ElementTypeGroup.FloorType);
                    case "doors": return doc.GetDefaultFamilyTypeId(Category.GetCategory(doc, BuiltInCategory.OST_Doors).Id);
                    case "windows": return doc.GetDefaultFamilyTypeId(Category.GetCategory(doc, BuiltInCategory.OST_Windows).Id);
                    case "columns:structural": return doc.GetDefaultFamilyTypeId(Category.GetCategory(doc, BuiltInCategory.OST_StructuralColumns).Id);
                    case "columns:architectural": return doc.GetDefaultFamilyTypeId(Category.GetCategory(doc, BuiltInCategory.OST_Columns).Id);
                }
            }
            catch
            {
                // 類別不存在或沒有預設類型：當成沒有預設
            }
            return null;
        }

        // ---------- 回報 ----------

        private static long PdId(Element e) => e == null ? -1 : (long)e.Id.GetIdValue();

        private object PdReport(PdContext ctx, bool? dryRun)
        {
            var plan = ctx.Plan;
            var resolved = ctx.Picks.Values.Where(p => p.Type != null).Select(p => new
            {
                category = p.Category,
                code = p.Code,
                type = PdOption(p.Type, null).FullName,
                typeId = PdId(p.Type),
                source = p.Source,
                usedBy = p.UsedBy,
            }).ToList();

            var unresolved = ctx.Picks.Values.Where(p => p.Type == null).Select(p => new
            {
                category = p.Category,
                code = p.Code,
                target = p.Target,
                problem = p.Problem,
                sizeMm = p.SizeMm,
                usedBy = p.UsedBy,
                suggestions = PdSuggest(p),
            }).ToList();

            return new
            {
                dryRun,
                modelChanged = false,
                level = new { name = ctx.Level.Name, elevationMm = Math.Round(ctx.Level.Elevation * PdFt, 1), source = ctx.LevelSource },
                counts = new
                {
                    grids = plan.Grids.Count(g => !ctx.GridNameClashes.Contains(g.Name)),
                    columns = plan.Columns.Count,
                    walls = plan.Walls.Count,
                    openings = plan.Openings.Count,
                    floors = plan.Floors.Count,
                    rooms = plan.Rooms.Count,
                },
                roomTagView = ctx.TagView?.Name,
                risks = ctx.Risks,
                dropped = plan.Dropped.Select(d => new { kind = d.Kind, id = d.Id, reason = d.Reason }),
                typeResolution = resolved,
                unresolvedTypes = unresolved,
                next = unresolved.Count > 0
                    ? "unresolvedTypes 不是空的：把建議給使用者選，選定的寫進 JSON 的 type_map，再跑 preview_plan_data。"
                    : "類型都對上了。使用者看過疊圖預覽與 risks 後，可呼叫 create_floor_from_plan_data（先 dryRun）。",
            };
        }

        private static List<object> PdSuggest(PdTypePick pick)
        {
            IEnumerable<PdTypeOption> ordered;
            if (pick.SizeMm != null && pick.Options.Any(o => o.SizeMm != null))
                ordered = pick.Options.Where(o => o.SizeMm != null).OrderBy(o => Math.Abs(o.SizeMm.Value - pick.SizeMm.Value)).ThenBy(o => o.FullName, StringComparer.Ordinal);
            else
                ordered = pick.Options.OrderBy(o => o.FullName, StringComparer.Ordinal);

            return ordered.Take(pick.SizeMm != null ? 3 : 5).Select(o => (object)new
            {
                name = o.FullName,
                sizeMm = o.SizeMm == null ? (double?)null : Math.Round(o.SizeMm.Value, 1),
                deltaMm = o.SizeMm == null || pick.SizeMm == null ? (double?)null : Math.Round(o.SizeMm.Value - pick.SizeMm.Value, 1),
            }).ToList();
        }

        // ---------- 建模 ----------

        private object PdBuild(PdContext ctx)
        {
            Document doc = ctx.Doc;
            PreparedPlan plan = ctx.Plan;
            Level level = ctx.Level;
            double z0 = level.Elevation;

            var created = new List<object>();
            var skipped = new List<object>();
            var warnings = new List<string>();
            var rooms = new List<object>();
            var windows = new List<object>();
            var wallById = new Dictionary<string, Wall>(StringComparer.Ordinal);
            var wallSpec = plan.Walls.ToDictionary(w => w.Id, StringComparer.Ordinal);

            ElementType TypeOf(string catalogKey, string code) => ctx.Picks[PdKey(catalogKey, code)].Type;

            T RunOne<T>(string name, string kind, string id, Func<T> action) where T : Element
            {
                var collector = new PdFailureCollector();
                using (var t = new Transaction(doc, name))
                {
                    var opts = t.GetFailureHandlingOptions();
                    opts.SetFailuresPreprocessor(collector);
                    opts.SetClearAfterRollback(true);
                    t.SetFailureHandlingOptions(opts);
                    t.Start();
                    T value;
                    try
                    {
                        value = action();
                    }
                    catch (Exception ex)
                    {
                        if (t.GetStatus() == TransactionStatus.Started) t.RollBack();
                        skipped.Add(new { kind, id, reason = ex.Message });
                        return null;
                    }
                    TransactionStatus status = t.Commit();
                    if (status != TransactionStatus.Committed)
                    {
                        string why = collector.Errors.Count > 0 ? string.Join("；", collector.Errors.Distinct()) : $"交易狀態 {status}";
                        skipped.Add(new { kind, id, reason = "Revit 回滾：" + why });
                        return null;
                    }
                    warnings.AddRange(collector.Warnings);
                    return value;
                }
            }

            using (var group = new TransactionGroup(doc, $"PDF 平面建模：{level.Name}"))
            {
                group.Start();
                try
                {
                    // 族群類型要先啟用才能放置
                    var inactive = ctx.Picks.Values.Select(p => p.Type).OfType<FamilySymbol>().Where(s => !s.IsActive).Distinct().ToList();
                    if (inactive.Count > 0)
                    {
                        RunOne<Element>("啟用族群類型", "setup", "symbols", () =>
                        {
                            foreach (var s in inactive) s.Activate();
                            return level;
                        });
                    }

                    foreach (var w in plan.Walls)
                    {
                        var type = TypeOf("walls", w.Type);
                        var wall = RunOne($"建牆 {w.Id}", "walls", w.Id, () =>
                        {
                            Line line = Line.CreateBound(PdXyz(w.P1, z0), PdXyz(w.P2, z0));
                            Wall created1 = Wall.Create(doc, line, type.Id, level.Id,
                                (w.HeightMm ?? plan.HeightMm) / PdFt, w.BaseOffsetMm / PdFt, w.Flip, w.Structural);
                            // 定位線＝牆中心線（WallLocationLine.WallCenterline = 0），照 create_wall 的寫法
                            Parameter keyRef = created1.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
                            if (keyRef != null && !keyRef.IsReadOnly) keyRef.Set(0);
                            PdMark(created1, w.Id);
                            return created1;
                        });
                        if (wall == null) continue;
                        wallById[w.Id] = wall;
                        created.Add(new { kind = "walls", id = w.Id, elementId = PdId(wall), type = PdOption(type, null).FullName });
                    }

                    foreach (var c in plan.Columns)
                    {
                        var symbol = (FamilySymbol)TypeOf("columns:" + c.Kind, c.Type);
                        string columnNote = null;
                        var column = RunOne($"建柱 {c.Id}", "columns", c.Id, () =>
                        {
                            StructuralType st = c.Kind == "structural" ? StructuralType.Column : StructuralType.NonStructural;
                            FamilyInstance fi = doc.Create.NewFamilyInstance(PdXyz(c.Center, z0), symbol, level, st);
                            columnNote = PdSetColumnTop(doc, fi, level, c, plan.HeightMm);
                            if (Math.Abs(c.RotationDeg) > 0.01)
                            {
                                XYZ p = PdXyz(c.Center, z0);
                                ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateBound(p, p + XYZ.BasisZ), c.RotationDeg * Math.PI / 180.0);
                            }
                            PdMark(fi, c.Id);
                            return fi;
                        });
                        if (column == null) continue;
                        created.Add(new { kind = "columns", id = c.Id, elementId = PdId(column), type = PdOption(symbol, null).FullName, note = columnNote });
                    }

                    foreach (var g in plan.Grids)
                    {
                        if (ctx.GridNameClashes.Contains(g.Name))
                        {
                            skipped.Add(new { kind = "grids", id = g.Id, reason = $"專案已有軸線 {g.Name}" });
                            continue;
                        }
                        var grid = RunOne($"建軸線 {g.Name}", "grids", g.Id, () =>
                        {
                            Grid created1 = Grid.Create(doc, Line.CreateBound(PdXyz(g.P1, 0), PdXyz(g.P2, 0)));
                            if (g.Name.Length > 0) created1.Name = g.Name;
                            return created1;
                        });
                        if (grid != null) created.Add(new { kind = "grids", id = g.Id, elementId = PdId(grid), name = grid.Name });
                    }

                    foreach (var f in plan.Floors)
                    {
                        var type = TypeOf("floors", f.Type);
                        var floor = RunOne($"建樓板 {f.Id}", "floors", f.Id, () =>
                        {
                            var loop = new CurveLoop();
                            for (int i = 0; i < f.Boundary.Count; i++)
                                loop.Append(Line.CreateBound(PdXyz(f.Boundary[i], z0), PdXyz(f.Boundary[(i + 1) % f.Boundary.Count], z0)));
                            Floor created1 = Floor.Create(doc, new List<CurveLoop> { loop }, type.Id, level.Id);
                            PdMark(created1, f.Id);
                            return created1;
                        });
                        if (floor != null) created.Add(new { kind = "floors", id = f.Id, elementId = PdId(floor), type = PdOption(type, null).FullName });
                    }

                    foreach (var o in plan.Openings)
                    {
                        if (!wallById.TryGetValue(o.HostWall, out Wall host))
                        {
                            skipped.Add(new { kind = "openings", id = o.Id, reason = $"宿主牆 {o.HostWall} 沒有建成功" });
                            continue;
                        }
                        bool isWindow = o.Category == "Windows";
                        var symbol = (FamilySymbol)TypeOf(isWindow ? "windows" : "doors", o.Type);
                        PlanWall spec = wallSpec[o.HostWall];
                        var opening = RunOne($"建{(isWindow ? "窗" : "門")} {o.Id}", "openings", o.Id, () =>
                        {
                            double length = Math.Sqrt(Math.Pow(spec.P2[0] - spec.P1[0], 2) + Math.Pow(spec.P2[1] - spec.P1[1], 2));
                            double ux = (spec.P2[0] - spec.P1[0]) / length, uy = (spec.P2[1] - spec.P1[1]) / length;
                            double sill = isWindow ? (o.SillHeightMm ?? 0) : 0;
                            var at = new XYZ((spec.P1[0] + ux * o.OffsetFromP1Mm) / PdFt, (spec.P1[1] + uy * o.OffsetFromP1Mm) / PdFt, z0 + sill / PdFt);
                            FamilyInstance fi = doc.Create.NewFamilyInstance(at, symbol, host, level, StructuralType.NonStructural);
                            if (isWindow && o.SillHeightMm != null)
                            {
                                Parameter p = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                                if (p == null || p.IsReadOnly) throw new Exception("這個窗族的窗台高參數不能寫，無法照 sill_height_mm 放");
                                p.Set(o.SillHeightMm.Value / PdFt);
                            }
                            if (o.FacingFlip) fi.flipFacing();
                            if (o.HandFlip) fi.flipHand();
                            PdMark(fi, o.Id);
                            return fi;
                        });
                        if (opening == null) continue;
                        created.Add(new { kind = "openings", id = o.Id, elementId = PdId(opening), type = PdOption(symbol, null).FullName });
                        if (isWindow)
                        {
                            Parameter p = opening.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                            windows.Add(new
                            {
                                id = o.Id,
                                requestedSillMm = o.SillHeightMm,
                                actualSillMm = p != null && p.HasValue ? Math.Round(p.AsDouble() * PdFt, 1) : (double?)null,
                            });
                        }
                    }

                    var placedRooms = new List<(PlanRoom Spec, Room Room)>();
                    foreach (var r in plan.Rooms)
                    {
                        var room = RunOne($"建房間 {r.Id}", "rooms", r.Id, () =>
                        {
                            Room created1 = doc.Create.NewRoom(level, new UV(r.Center[0] / PdFt, r.Center[1] / PdFt));
                            if (created1 == null) throw new Exception("NewRoom 沒有回傳房間");
                            created1.Name = r.Name;
                            if (r.Number.Length > 0) created1.Number = r.Number;
                            return created1;
                        });
                        if (room == null) continue;
                        placedRooms.Add((r, room));
                        created.Add(new { kind = "rooms", id = r.Id, elementId = PdId(room), name = r.Name });
                    }

                    foreach (var (spec, room) in placedRooms)
                    {
                        double area = room.Area * PdSqFtToM2;
                        rooms.Add(new
                        {
                            id = spec.Id,
                            name = spec.Name,
                            modelAreaM2 = Math.Round(area, 2),
                            drawingAreaM2 = spec.AreaM2,
                            deltaM2 = spec.AreaM2 == null ? (double?)null : Math.Round(area - spec.AreaM2.Value, 2),
                            enclosed = area > 1e-6,
                        });
                        if (ctx.TagView == null) continue;
                        var tag = RunOne($"房間標籤 {spec.Id}", "roomTags", spec.Id, () =>
                            (Element)doc.Create.NewRoomTag(new LinkElementId(room.Id), new UV(spec.Center[0] / PdFt, spec.Center[1] / PdFt), ctx.TagView.Id)
                                ?? throw new Exception("NewRoomTag 沒有回傳標籤"));
                        if (tag != null) created.Add(new { kind = "roomTags", id = spec.Id, elementId = PdId(tag), view = ctx.TagView.Name });
                    }

                    bool anyModel = created.Count > 0;
                    if (anyModel) group.Assimilate();
                    else group.RollBack();

                    Logger.Info($"[create_floor_from_plan_data] level={level.Name} created={created.Count} skipped={skipped.Count}");
                    return new
                    {
                        dryRun = false,
                        modelChanged = anyModel,
                        undo = anyModel ? "整層是一個復原步驟：在 Revit 按一次 Ctrl+Z（復原「" + group.GetName() + "」）全部撤銷。" : "沒有建成任何構件，已回滾。",
                        level = new { name = level.Name, elevationMm = Math.Round(level.Elevation * PdFt, 1), source = ctx.LevelSource },
                        createdCount = created.Count,
                        skippedCount = skipped.Count,
                        created,
                        skipped,
                        rooms,
                        windows,
                        risks = ctx.Risks,
                        revitWarnings = warnings.Distinct().ToList(),
                    };
                }
                catch
                {
                    if (group.HasStarted() && !group.HasEnded()) group.RollBack();
                    throw;
                }
            }
        }

        private static XYZ PdXyz(double[] p, double zFt) => new XYZ(p[0] / PdFt, p[1] / PdFt, zFt);

        private static void PdMark(Element e, string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            Parameter p = e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
            if (p != null && !p.IsReadOnly) p.Set(id);
        }

        /// <summary>柱頂：有 top_level 就接到那個樓層；沒有就以本層為頂部樓層、頂部偏移＝柱高（沒給用整層牆高）。</summary>
        private static string PdSetColumnTop(Document doc, FamilyInstance column, Level baseLevel, PlanColumn spec, double defaultHeightMm)
        {
            Parameter top = column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM);
            Parameter offset = column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM);
            if (top == null || top.IsReadOnly) return "柱族沒有可寫的頂部樓層參數，柱高沿用族預設";

            if (spec.TopLevel.Length > 0)
            {
                var matches = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Where(l => l.Name == spec.TopLevel).ToList();
                if (matches.Count != 1) throw new Exception($"找不到唯一的頂部樓層「{spec.TopLevel}」");
                top.Set(matches[0].Id);
                if (offset != null && !offset.IsReadOnly) offset.Set(0.0);
                return null;
            }

            double height = spec.HeightMm ?? defaultHeightMm;
            top.Set(baseLevel.Id);
            if (offset == null || offset.IsReadOnly) throw new Exception("柱族的頂部偏移參數不能寫，無法設定柱高");
            offset.Set(height / PdFt);
            return string.Format(CultureInfo.InvariantCulture, "頂部＝本層＋{0:0} mm", height);
        }

        #endregion
    }
}
