using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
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
        // 排煙窗 plan/apply/undo 工具專用的檢核器變體。
        // 來源：fork 對 CheckSmokeExhaustWindows 的修改版（窗戶歸屬以 FromRoom/ToRoom 為準、
        // 只計入與房間垂直範圍相交的窗、回傳 LocationX/Y/Z 與 Scenarios 假設情境、建議含 Projected*）。
        // 為不改動穩定的 check_smoke_exhaust_windows，另以獨立方法保存；此方法僅供 plan_/apply_/undo_ 工具內部呼叫。
        /// <summary>
        /// 排煙窗檢討（規劃工具專用變體）
        /// 法源：建技規§101① + 消防§188③⑦
        /// </summary>
        private object CheckSmokeExhaustWindowsForPlanning(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string levelName = parameters["levelName"]?.Value<string>();
            string ceilingHeightSource = parameters["ceilingHeightSource"]?.Value<string>() ?? "room_parameter";
            bool colorize = parameters["colorize"]?.Value<bool>() ?? true;
            double smokeZoneHeight = parameters["smokeZoneHeight"]?.Value<double>() ?? 800; // 預設 80cm

            // 非居室排除關鍵字（走廊、樓梯等非居室空間不需檢討排煙）
            string[] defaultExcludeKeywords = { "走廊", "corridor", "hall", "樓梯", "stair", "電梯", "elevator", "lift", "管道", "shaft", "機房", "mechanical", "廁所", "toilet", "restroom", "浴室", "bath", "玄關", "vestibule", "lobby", "陽台", "balcony" };
            var excludeParam = parameters["excludeKeywords"] as JArray;
            string[] excludeKeywords = excludeParam != null
                ? excludeParam.Select(t => t.Value<string>()).ToArray()
                : defaultExcludeKeywords;

            const double FEET_TO_MM = 304.8;
            const double SQ_FEET_TO_SQ_M = 0.092903;

            // 取得樓層
            Level level = FindLevel(doc, levelName, false);
            double levelElevation = level.Elevation;

            // 判定是否為地下室
            bool isBasement = levelElevation < 0;

            // 取得該樓層所有有面積的房間
            var rooms = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType()
                .Cast<Room>()
                .Where(r => r.LevelId == level.Id && r.Area > 0)
                .ToList();

            var roomResults = new List<object>();
            int totalRooms = 0;
            int roomsChecked = 0;
            int roomsCompliant = 0;
            int roomsFailed = 0;
            int roomsSkipped = 0;
            int roomsSkippedNonResidential = 0;
            int roomsNeedConfirm = 0;

            // 收集所有需要上色的窗戶
            var colorizeList = new List<(IdType elementId, string type)>();
            var roomCeilingHeights = new List<double>(); // 收集天花板高度用於畫線
            var allWindowDetails = new List<(IdType id, double areaInZone, bool inZone, double width, double heightInZone)>(); // 所有窗戶的標註資料

            SpatialElementBoundaryOptions boundaryOptions = new SpatialElementBoundaryOptions();

            foreach (Room room in rooms)
            {
                totalRooms++;
                double roomAreaSqM = room.Area * SQ_FEET_TO_SQ_M;

                // 非居室排除
                string roomName = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "";
                string roomNameLower = roomName.ToLower();
                bool isNonResidential = excludeKeywords.Any(kw => roomNameLower.Contains(kw.ToLower()));
                if (isNonResidential)
                {
                    roomsSkippedNonResidential++;
                    continue;
                }

                // 面積 ≤ 50m² 的房間不需檢討（建技規§1第35款第三目）
                if (roomAreaSqM <= 50)
                {
                    roomsSkipped++;
                    continue;
                }

                roomsChecked++;

                // 取得天花板高度
                double ceilingHeight = GetCeilingHeight(doc, room, ceilingHeightSource);
                roomCeilingHeights.Add(ceilingHeight);

                // Use the Room's model-space vertical extent to reject windows on
                // a boundary wall that belong to another storey.
                BoundingBoxXYZ roomBounds = room.get_BoundingBox(null);

                // 計算有效帶範圍（相對於樓層地板）
                double smokeZoneTop = ceilingHeight;
                double smokeZoneBottom = ceilingHeight - smokeZoneHeight;

                // 找出房間邊界牆上的所有窗戶
                var windowResults = new List<Dictionary<string, object>>();
                var processedWindowIds = new HashSet<IdType>();
                bool hasConfirmNeeded = false;

                // 平行追蹤變數（避免 Cast<dynamic>()）
                double sumEffectiveArea = 0;
                int countInSmokeZone = 0;
                int countEffective = 0;
                int countNeedsConfirm = 0;
                // 追蹤固定窗與接近有效帶的窗戶（用於改善建議）
                int fixedWindowsInZoneCount = 0;
                double fixedWindowsInZonePotentialGain = 0;
                int nearZoneWindowsCount = 0;
                // 用於建議的詳細窗戶資訊
                var windowDetailsList = new List<(IdType id, string familyName, string typeName, string opType, double areaInZone, double headHeight, bool inZone, double width, double heightInZone)>();

                IList<IList<BoundarySegment>> segments = room.GetBoundarySegments(boundaryOptions);
                if (segments != null)
                {
                    foreach (IList<BoundarySegment> segmentList in segments)
                    {
                        foreach (BoundarySegment segment in segmentList)
                        {
                            Element element = doc.GetElement(segment.ElementId);
                            if (element is Wall wall)
                            {
                                IList<ElementId> insertIds = wall.FindInserts(true, false, false, false);
                                foreach (ElementId insertId in insertIds)
                                {
                                    if (processedWindowIds.Contains(insertId.GetIdValue())) continue;

                                    Element insert = doc.GetElement(insertId);
                                    if (insert is FamilyInstance fi &&
                                        fi.Category.Id.GetIdValue() == (IdType)(int)BuiltInCategory.OST_Windows)
                                    {
                                        // 確認窗戶屬於此房間（使用與 GetRoomDaylightInfo 相同的邏輯）
                                        Room fromRoom = null;
                                        Room toRoom = null;
                                        bool roomRefsReadable = true;
                                        try { fromRoom = fi.FromRoom; } catch { roomRefsReadable = false; }
                                        try { toRoom = fi.ToRoom; } catch { roomRefsReadable = false; }

                                        bool belongsToRoom = false;
                                        // A populated FromRoom/ToRoom relation is authoritative. Do not
                                        // geometrically reassign a window whose room relation names another room.
                                        if (roomRefsReadable && (fromRoom != null || toRoom != null))
                                        {
                                            belongsToRoom = (fromRoom != null && fromRoom.Id == room.Id) ||
                                                            (toRoom != null && toRoom.Id == room.Id);
                                        }
                                        else if (wall.Location is LocationCurve wallLocCurve && insert.Location is LocationPoint insertLoc)
                                        {
                                            belongsToRoom = false;
                                            Curve wallCurve = wallLocCurve.Curve;
                                            Curve segmentCurve = segment.GetCurve();
                                            IntersectionResult resStart = wallCurve.Project(segmentCurve.GetEndPoint(0));
                                            IntersectionResult resEnd = wallCurve.Project(segmentCurve.GetEndPoint(1));
                                            if (resStart != null && resEnd != null)
                                            {
                                                double tMin = Math.Min(resStart.Parameter, resEnd.Parameter);
                                                double tMax = Math.Max(resStart.Parameter, resEnd.Parameter);
                                                IntersectionResult resWindow = wallCurve.Project(insertLoc.Point);
                                                if (resWindow != null)
                                                {
                                                    double tWindow = resWindow.Parameter;
                                                    double tol = 500.0 / 304.8;
                                                    if (tWindow >= tMin - tol && tWindow <= tMax + tol)
                                                        belongsToRoom = true;
                                                }
                                            }
                                        }

                                        if (!belongsToRoom) continue;
                                        BoundingBoxXYZ windowBounds = insert.get_BoundingBox(null);
                                        if (roomBounds == null || windowBounds == null ||
                                            windowBounds.Max.Z <= roomBounds.Min.Z || windowBounds.Min.Z >= roomBounds.Max.Z)
                                            continue;
                                        processedWindowIds.Add(insertId.GetIdValue());

                                        // 取得窗戶尺寸
                                        BuiltInParameter[] widthBips = { BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.WINDOW_WIDTH };
                                        string[] widthNames = { "粗略寬度", "寬度", "Width", "寬" };
                                        BuiltInParameter[] heightBips = { BuiltInParameter.FAMILY_HEIGHT_PARAM, BuiltInParameter.WINDOW_HEIGHT };
                                        string[] heightNames = { "粗略高度", "高度", "Height", "高" };
                                        BuiltInParameter[] sillBips = { BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM };
                                        string[] sillNames = { "窗台高度", "Sill Height", "底高度", "窗臺高度" };
                                        BuiltInParameter[] headBips = { BuiltInParameter.INSTANCE_HEAD_HEIGHT_PARAM };
                                        string[] headNames = { "窗頂高度", "Head Height", "頂高度" };

                                        Element symbol = fi.Symbol;
                                        double? wValRaw = GetParamValue(fi, widthBips, widthNames);
                                        if (wValRaw == null || wValRaw == 0)
                                            wValRaw = GetParamValue(symbol, widthBips, widthNames);
                                        double wVal = wValRaw ?? 0;
                                        double width = wVal * FEET_TO_MM;

                                        double? hValRaw = GetParamValue(fi, heightBips, heightNames);
                                        if (hValRaw == null || hValRaw == 0)
                                            hValRaw = GetParamValue(symbol, heightBips, heightNames);
                                        double hVal = hValRaw ?? 0;
                                        double height = hVal * FEET_TO_MM;

                                        double sillHeightRaw = GetParamValue(fi, sillBips, sillNames) ?? 0;
                                        double sillHeight = sillHeightRaw * FEET_TO_MM;

                                        double headHeightRaw = GetParamValue(fi, headBips, headNames) ?? (sillHeightRaw + hVal);
                                        double headHeight = headHeightRaw * FEET_TO_MM;

                                        // 計算窗頂是否進入有效帶
                                        // 窗頂若超過天花板則截斷
                                        double headHeightCapped = Math.Min(headHeight, smokeZoneTop);
                                        bool isInSmokeZone = headHeightCapped > smokeZoneBottom;

                                        double heightInZone = 0;
                                        double areaInZone = 0;
                                        if (isInSmokeZone)
                                        {
                                            double effectiveBottom = Math.Max(sillHeight, smokeZoneBottom);
                                            heightInZone = headHeightCapped - effectiveBottom;
                                            if (heightInZone < 0) heightInZone = 0;
                                            areaInZone = (width / 1000.0) * (heightInZone / 1000.0); // 轉 m²
                                        }

                                        // 從族群名稱判定開啟方式
                                        var (operationType, openingRatio, needsConfirm, note) =
                                            GetWindowOperationType(fi.Symbol.FamilyName, fi.Symbol.Name);

                                        if (needsConfirm) hasConfirmNeeded = true;

                                        double effectiveArea = areaInZone * openingRatio;

                                        // LocationPoint coordinates are stored in Revit internal feet.
                                        // Some family instances may use another Location subtype.
                                        LocationPoint windowLocation = fi.Location as LocationPoint;
                                        double? locationX = windowLocation != null
                                            ? (double?)Math.Round(windowLocation.Point.X * FEET_TO_MM, 2)
                                            : null;
                                        double? locationY = windowLocation != null
                                            ? (double?)Math.Round(windowLocation.Point.Y * FEET_TO_MM, 2)
                                            : null;
                                        double? locationZ = windowLocation != null
                                            ? (double?)Math.Round(windowLocation.Point.Z * FEET_TO_MM, 2)
                                            : null;

                                        // 收集上色資訊
                                        if (colorize)
                                        {
                                            colorizeList.Add((insertId.GetIdValue(), operationType));
                                        }

                                        windowResults.Add(new Dictionary<string, object>
                                        {
                                            ["WindowId"] = insertId.GetIdValue(),
                                            ["FamilyName"] = fi.Symbol.FamilyName,
                                            ["TypeName"] = fi.Symbol.Name,
                                            ["LocationX"] = locationX,
                                            ["LocationY"] = locationY,
                                            ["LocationZ"] = locationZ,
                                            ["Width"] = Math.Round(width, 1),
                                            ["Height"] = Math.Round(height, 1),
                                            ["SillHeight"] = Math.Round(sillHeight, 1),
                                            ["HeadHeight"] = Math.Round(headHeight, 1),
                                            ["HeadHeightCapped"] = Math.Round(headHeightCapped, 1),
                                            ["IsInSmokeZone"] = isInSmokeZone,
                                            ["HeightInZone"] = Math.Round(heightInZone, 1),
                                            ["AreaInZone"] = Math.Round(areaInZone, 4),
                                            ["OperationType"] = operationType,
                                            ["OperationSource"] = "familyName",
                                            ["OpeningRatio"] = openingRatio,
                                            ["EffectiveArea"] = Math.Round(effectiveArea, 4),
                                            ["NeedsManualConfirm"] = needsConfirm,
                                            ["Note"] = note,
                                            ["HostWallId"] = wall.Id.GetIdValue()
                                        });

                                        // 更新平行追蹤變數
                                        sumEffectiveArea += Math.Round(effectiveArea, 4);
                                        if (isInSmokeZone) countInSmokeZone++;
                                        if (Math.Round(effectiveArea, 4) > 0) countEffective++;
                                        if (needsConfirm) countNeedsConfirm++;
                                        // 固定窗（用於改善建議 A）
                                        if (operationType == "fixed" && Math.Round(areaInZone, 4) > 0)
                                        {
                                            fixedWindowsInZoneCount++;
                                            fixedWindowsInZonePotentialGain += Math.Round(areaInZone, 4);
                                        }
                                        // 接近有效帶的窗（用於改善建議 B）
                                        if (!isInSmokeZone && headHeight > smokeZoneBottom - 300)
                                        {
                                            nearZoneWindowsCount++;
                                        }
                                        // 記錄詳細資訊供建議使用
                                        windowDetailsList.Add((insertId.GetIdValue(), fi.Symbol.FamilyName, fi.Symbol.Name, operationType, Math.Round(areaInZone, 4), headHeight, isInSmokeZone, width, heightInZone));
                                        allWindowDetails.Add((insertId.GetIdValue(), Math.Round(areaInZone, 4), isInSmokeZone, width, heightInZone));
                                    }
                                }
                            }
                        }
                    }
                }

                // 計算合規性（使用平行追蹤變數，避免 Cast<dynamic>()）
                double totalEffectiveArea = sumEffectiveArea;
                double requiredArea = roomAreaSqM * 0.02;
                double ratio = roomAreaSqM > 0 ? totalEffectiveArea / roomAreaSqM : 0;
                bool isCompliant = totalEffectiveArea >= requiredArea;
                double deficit = isCompliant ? 0 : requiredArea - totalEffectiveArea;

                // Pure hypothetical scenarios: use the same rounded per-window effective areas
                // that were accumulated into totalEffectiveArea above. This does not touch Revit.
                foreach (var windowResult in windowResults)
                {
                    double scenarioAreaInZone = (double)windowResult["AreaInZone"];
                    bool scenarioNeedsConfirm = (bool)windowResult["NeedsManualConfirm"];
                    if (scenarioAreaInZone <= 0 || scenarioNeedsConfirm) continue;

                    double currentEffectiveArea = (double)windowResult["EffectiveArea"];
                    object BuildScenario(double scenarioOpeningRatio)
                    {
                        double scenarioEffectiveArea = Math.Round(scenarioAreaInZone * scenarioOpeningRatio, 4);
                        double scenarioIncrease = Math.Round(scenarioEffectiveArea - currentEffectiveArea, 4);
                        double scenarioTotalEffectiveArea = Math.Round(totalEffectiveArea - currentEffectiveArea + scenarioEffectiveArea, 4);
                        bool scenarioIsCompliant = scenarioTotalEffectiveArea >= requiredArea;
                        double scenarioDeficit = Math.Max(requiredArea - scenarioTotalEffectiveArea, 0);
                        return new
                        {
                            OpeningRatio = scenarioOpeningRatio,
                            EffectiveArea = scenarioEffectiveArea,
                            Increase = scenarioIncrease,
                            TotalEffectiveArea = scenarioTotalEffectiveArea,
                            Deficit = Math.Round(scenarioDeficit, 4),
                            IsCompliant = scenarioIsCompliant,
                            Result = scenarioIsCompliant ? "PASS" : "FAIL"
                        };
                    }

                    windowResult["Scenarios"] = new
                    {
                        FiftyPercent = BuildScenario(0.5),
                        HundredPercent = BuildScenario(1.0)
                    };
                }

                // 無窗居室判定（建技規§1第35款第三目）
                bool isWindowlessRoom = totalEffectiveArea < requiredArea;

                // 防煙區劃警告（§101① / §188①）
                bool exceedsCompartment = roomAreaSqM > 500;

                // 改善建議（具體到每扇窗）
                var recommendations = new List<object>();
                if (!isCompliant)
                {
                    double remainingDeficit = deficit;
                    double typeAProjectedTotalEffectiveArea = Math.Round(totalEffectiveArea, 4);

                    // 建議 A：固定窗改為可開啟窗
                    if (fixedWindowsInZoneCount > 0)
                    {
                        // 查詢專案中可用的 Casement 窗型
                        var availableCasementTypes = new FilteredElementCollector(doc)
                            .OfCategory(BuiltInCategory.OST_Windows)
                            .WhereElementIsElementType()
                            .Cast<FamilySymbol>()
                            .Where(fs => ContainsAny((fs.FamilyName + " " + fs.Name).ToLower(),
                                new[] { "casement", "平開", "側開", "pivot", "樞軸" }))
                            .Select(fs => new { TypeName = fs.FamilyName + ": " + fs.Name, TypeId = fs.Id.GetIdValue() })
                            .Take(5)
                            .ToList();

                        // 列出每扇固定窗的具體資訊
                        var fixedWindowDetails = windowDetailsList
                            .Where(w => w.opType == "fixed" && w.areaInZone > 0)
                            .Select(w => new
                            {
                                WindowId = w.id,
                                CurrentType = w.familyName + ": " + w.typeName,
                                AreaInZone = Math.Round(w.areaInZone, 4),
                                PotentialGain = Math.Round(w.areaInZone, 4) // 從 0 變 1.0
                            })
                            .ToList();

                        double totalPotentialGain = fixedWindowsInZonePotentialGain;
                        remainingDeficit -= totalPotentialGain;
                        typeAProjectedTotalEffectiveArea = Math.Round(Math.Round(totalEffectiveArea, 4) + Math.Round(totalPotentialGain, 4), 4);
                        bool projectedIsCompliant = typeAProjectedTotalEffectiveArea >= Math.Round(requiredArea, 4);
                        double projectedDeficit = Math.Max(Math.Round(requiredArea, 4) - typeAProjectedTotalEffectiveArea, 0);

                        recommendations.Add(new
                        {
                            Type = "A",
                            Action = "將固定窗改為可開啟窗",
                            PotentialGain = Math.Round(totalPotentialGain, 4),
                            CanSolve = totalPotentialGain >= deficit,
                            FixedWindows = fixedWindowDetails,
                            AvailableCasementTypes = availableCasementTypes,
                            ProjectedTotalEffectiveArea = typeAProjectedTotalEffectiveArea,
                            ProjectedDeficit = Math.Round(projectedDeficit, 4),
                            IsCompliant = projectedIsCompliant,
                            Result = projectedIsCompliant ? "PASS" : "FAIL",
                            Note = $"將 {fixedWindowsInZoneCount} 扇固定窗改為 Casement，可補足 +{Math.Round(totalPotentialGain, 4)} m²"
                        });
                    }

                    // 建議 B：接近有效帶的窗戶上移/加高
                    if (nearZoneWindowsCount > 0)
                    {
                        var nearWindowDetails = windowDetailsList
                            .Where(w => !w.inZone && w.headHeight > smokeZoneBottom - 300)
                            .Select(w => new
                            {
                                WindowId = w.id,
                                CurrentType = w.familyName + ": " + w.typeName,
                                HeadHeight = Math.Round(w.headHeight, 1),
                                SmokeZoneBottom = Math.Round(smokeZoneBottom, 1),
                                GapToZone = Math.Round(smokeZoneBottom - w.headHeight, 1),
                                SuggestAction = $"上移 {Math.Round(smokeZoneBottom - w.headHeight, 0)}mm 即可進入有效帶"
                            })
                            .ToList();

                        recommendations.Add(new
                        {
                            Type = "B",
                            Action = "窗戶上移或加高進入有效帶",
                            WindowCount = nearZoneWindowsCount,
                            NearWindows = nearWindowDetails,
                            Note = $"有 {nearZoneWindowsCount} 扇窗接近有效帶（差 30cm 內），上移即可計入排煙面積"
                        });
                    }

                    // 建議 C：新增窗戶
                    if (remainingDeficit > 0 && remainingDeficit <= deficit)
                    {
                        // 查詢專案中所有可開啟窗型及其尺寸
                        var availableTypes = new FilteredElementCollector(doc)
                            .OfCategory(BuiltInCategory.OST_Windows)
                            .WhereElementIsElementType()
                            .Cast<FamilySymbol>()
                            .Where(fs =>
                            {
                                var (opType2, ratio2, _, _) = GetWindowOperationType(fs.FamilyName, fs.Name);
                                return ratio2 > 0;
                            })
                            .Select(fs =>
                            {
                                double? tw = GetParamValue(fs, new[] { BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.WINDOW_WIDTH }, new[] { "Width", "寬度" });
                                double? th = GetParamValue(fs, new[] { BuiltInParameter.FAMILY_HEIGHT_PARAM, BuiltInParameter.WINDOW_HEIGHT }, new[] { "Height", "高度" });
                                double wMm = (tw ?? 0) * FEET_TO_MM;
                                double hMm = (th ?? 0) * FEET_TO_MM;
                                var (_, ratioC, _, _) = GetWindowOperationType(fs.FamilyName, fs.Name);
                                double effectiveAreaPerWindow = Math.Round((wMm / 1000.0) * Math.Min(hMm, smokeZoneHeight) / 1000.0 * ratioC, 4);
                                double typeCRemainingDeficit = Math.Round(Math.Max(remainingDeficit, 0), 4);
                                int requiredCount = effectiveAreaPerWindow > 0
                                    ? (int)Math.Ceiling(typeCRemainingDeficit / effectiveAreaPerWindow)
                                    : 0;
                                double projectedTotal = Math.Round(typeAProjectedTotalEffectiveArea + requiredCount * effectiveAreaPerWindow, 4);
                                bool projectedIsCompliant = projectedTotal >= Math.Round(requiredArea, 4);
                                return new
                                {
                                    TypeName = fs.FamilyName + ": " + fs.Name,
                                    TypeId = fs.Id.GetIdValue(),
                                    Width = Math.Round(wMm, 0),
                                    Height = Math.Round(hMm, 0),
                                    OpeningRatio = ratioC,
                                    EffectiveAreaPerWindow = effectiveAreaPerWindow,
                                    RequiredCount = requiredCount,
                                    ProjectedTotalEffectiveArea = projectedTotal,
                                    ProjectedDeficit = Math.Round(Math.Max(Math.Round(requiredArea, 4) - projectedTotal, 0), 4),
                                    IsCompliant = projectedIsCompliant,
                                    Result = projectedIsCompliant ? "PASS" : "FAIL"
                                };
                            })
                            .Where(t => t.EffectiveAreaPerWindow > 0)
                            .OrderByDescending(t => t.EffectiveAreaPerWindow)
                            .Take(5)
                            .ToList();

                        recommendations.Add(new
                        {
                            Type = "C",
                            Action = "新增可開啟窗",
                            RemainingDeficit = Math.Round(Math.Max(remainingDeficit, 0), 4),
                            AvailableWindowTypes = availableTypes,
                            Note = $"估算方案：假設於天花板下 80cm 範圍內的外牆空白段新增可開啟窗，需補足 {Math.Round(Math.Max(remainingDeficit, 0), 4)} m²；實際位置與可放置性仍需確認"
                        });
                    }

                    // 建議 D：改採機械排煙
                    if (deficit > totalEffectiveArea * 2 || totalEffectiveArea == 0)
                    {
                        recommendations.Add(new
                        {
                            Type = "D",
                            Action = "改採機械排煙",
                            Deficit = Math.Round(deficit, 2),
                            Note = "缺口過大或完全無排煙窗，建議改採機械排煙（排煙風機 + 風管）"
                        });
                    }
                }

                if (hasConfirmNeeded) roomsNeedConfirm++;
                if (isCompliant) roomsCompliant++;
                else roomsFailed++;

                // roomName 已在迴圈開頭取得

                roomResults.Add(new
                {
                    RoomId = room.Id.GetIdValue(),
                    RoomName = roomName,
                    RoomNumber = room.Number,
                    RoomArea = Math.Round(roomAreaSqM, 2),
                    IsBasement = isBasement,
                    CeilingHeight = Math.Round(ceilingHeight, 1),
                    CeilingHeightSource = ceilingHeightSource,
                    SmokeZoneTop = Math.Round(smokeZoneTop, 1),
                    SmokeZoneBottom = Math.Round(smokeZoneBottom, 1),
                    ExceedsCompartmentThreshold = exceedsCompartment,
                    CompartmentNote = exceedsCompartment ? "房間面積 > 500 m²，須以防煙壁分割為多個區劃" : null,
                    Windows = windowResults,
                    Summary = new
                    {
                        TotalWindowsChecked = windowResults.Count,
                        WindowsInSmokeZone = countInSmokeZone,
                        WindowsEffective = countEffective,
                        NeedsConfirmCount = countNeedsConfirm,
                        TotalEffectiveArea = Math.Round(totalEffectiveArea, 4),
                        RequiredArea = Math.Round(requiredArea, 4),
                        Ratio = Math.Round(ratio, 4),
                        RequiredRatio = 0.02,
                        Deficit = Math.Round(deficit, 4),
                        IsWindowlessRoom = isWindowlessRoom,
                        IsCompliant = isCompliant,
                        Result = isCompliant ? "PASS" : "FAIL",
                        Recommendations = recommendations
                    }
                });
            }

            // 收集所有房間的天花板高度（用於畫線）
            var uniqueCeilingHeights = new HashSet<double>();
            foreach (var rd in roomCeilingHeights)
            {
                uniqueCeilingHeights.Add(rd);
            }

            // 執行視覺化：四向立面複製 + 上色 + 標註
            var createdViewIds = new List<object>();
            IdType? firstCreatedViewId = null;
            if (colorize)
            {
                ElementId solidPatternId = GetSolidFillPatternId(doc);

                // 找出所有立面視圖
                var elevationViews = new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .Where(v => v.ViewType == ViewType.Elevation && !v.IsTemplate && v.CanBePrinted)
                    .ToList();

                if (elevationViews.Count == 0)
                {
                    // fallback：找剖面或 3D
                    elevationViews = new FilteredElementCollector(doc)
                        .OfClass(typeof(View))
                        .Cast<View>()
                        .Where(v => (v.ViewType == ViewType.Section || v.ViewType == ViewType.ThreeD) &&
                                    !v.IsTemplate && v.CanBePrinted)
                        .Take(1)
                        .ToList();
                }

                // 取得文字類型
                TextNoteType textType = new FilteredElementCollector(doc)
                    .OfClass(typeof(TextNoteType))
                    .Cast<TextNoteType>()
                    .FirstOrDefault();

                using (Transaction trans = new Transaction(doc, "排煙檢討四向立面"))
                {
                    trans.Start();

                    foreach (View sourceView in elevationViews)
                    {
                        // 複製視圖
                        ElementId newViewId;
                        try
                        {
                            newViewId = sourceView.Duplicate(ViewDuplicateOption.Duplicate);
                        }
                        catch { continue; }

                        View newView = doc.GetElement(newViewId) as View;
                        string timestamp = DateTime.Now.ToString("MMdd_HHmm");
                        try { newView.Name = $"排煙檢討_{sourceView.Name}_{level.Name}_{timestamp}"; }
                        catch { newView.Name = $"排煙檢討_{newViewId.GetIdValue()}_{timestamp}"; }

                        // 1. 上色窗戶
                        foreach (var (elemId, opType) in colorizeList)
                        {
                            OverrideGraphicSettings ogs = new OverrideGraphicSettings();
                            Color color;
                            switch (opType)
                            {
                                case "casement": case "pivot": color = new Color(0, 180, 0); break;
                                case "sliding": case "projected": case "louver": color = new Color(255, 200, 0); break;
                                case "fixed": color = new Color(255, 50, 50); break;
                                default: color = new Color(180, 180, 180); break;
                            }
                            ogs.SetSurfaceForegroundPatternColor(color);
                            if (solidPatternId != ElementId.InvalidElementId)
                            {
                                ogs.SetSurfaceForegroundPatternId(solidPatternId);
                                ogs.SetSurfaceForegroundPatternVisible(true);
                            }
                            ogs.SetProjectionLineColor(color);
                            newView.SetElementOverrides(new ElementId(elemId), ogs);
                        }

                        // 2. 繪製天花板線和有效帶線
                        BoundingBoxXYZ cb = newView.CropBox;
                        if (cb != null)
                        {
                            Transform t = cb.Transform;
                            double leftX = cb.Min.X - 1.0;  // 左右多延伸 1ft
                            double rightX = cb.Max.X + 1.0;

                            foreach (double ceilingMM in uniqueCeilingHeights)
                            {
                                double ceilingFeet = ceilingMM / FEET_TO_MM;
                                double smokeBottomFeet = (ceilingMM - smokeZoneHeight) / FEET_TO_MM;
                                double modelZ_ceiling = levelElevation + ceilingFeet;
                                double modelZ_smokeBottom = levelElevation + smokeBottomFeet;

                                // 將模型 Z 座標轉為視圖局部 Y 座標
                                double localY_ceiling, localY_smokeBottom;
                                if (Math.Abs(t.BasisY.Z) > 0.001)
                                {
                                    localY_ceiling = (modelZ_ceiling - t.Origin.Z) / t.BasisY.Z;
                                    localY_smokeBottom = (modelZ_smokeBottom - t.Origin.Z) / t.BasisY.Z;
                                }
                                else continue;

                                // 天花板線（紅色）
                                try
                                {
                                    XYZ ceilStart = t.OfPoint(new XYZ(leftX, localY_ceiling, 0));
                                    XYZ ceilEnd = t.OfPoint(new XYZ(rightX, localY_ceiling, 0));
                                    if (ceilStart.DistanceTo(ceilEnd) > 0.01)
                                    {
                                        DetailCurve ceilDC = doc.Create.NewDetailCurve(newView,
                                            Line.CreateBound(ceilStart, ceilEnd));
                                        OverrideGraphicSettings lineOgs = new OverrideGraphicSettings();
                                        lineOgs.SetProjectionLineColor(new Color(255, 0, 0));
                                        newView.SetElementOverrides(ceilDC.Id, lineOgs);
                                    }
                                }
                                catch (Exception) { /* 忽略個別元素處理失敗 */ }

                                // 有效帶下緣線（綠色）
                                try
                                {
                                    XYZ smokeStart = t.OfPoint(new XYZ(leftX, localY_smokeBottom, 0));
                                    XYZ smokeEnd = t.OfPoint(new XYZ(rightX, localY_smokeBottom, 0));
                                    if (smokeStart.DistanceTo(smokeEnd) > 0.01)
                                    {
                                        DetailCurve smokeDC = doc.Create.NewDetailCurve(newView,
                                            Line.CreateBound(smokeStart, smokeEnd));
                                        OverrideGraphicSettings lineOgs = new OverrideGraphicSettings();
                                        lineOgs.SetProjectionLineColor(new Color(0, 180, 0));
                                        newView.SetElementOverrides(smokeDC.Id, lineOgs);
                                    }
                                }
                                catch (Exception) { /* 忽略個別元素處理失敗 */ }

                                // 3. 標註文字：右側標示天花板高度和有效帶
                                if (textType != null)
                                {
                                    try
                                    {
                                        double textLocalY = (localY_ceiling + localY_smokeBottom) / 2.0;
                                        XYZ textPos = t.OfPoint(new XYZ(rightX + 0.5, textLocalY, 0));
                                        TextNoteOptions opts = new TextNoteOptions { TypeId = textType.Id };
                                        string annotText = $"天花板 H={ceilingMM}mm\n" +
                                                          $"↕ 有效帶 {smokeZoneHeight}mm\n" +
                                                          $"下緣 H-{smokeZoneHeight}={ceilingMM - smokeZoneHeight}mm";
                                        TextNote.Create(doc, newView.Id, textPos, annotText, opts);
                                    }
                                    catch (Exception) { /* 忽略個別元素處理失敗 */ }
                                }
                            }

                            // 4. 窗戶標註：帶內寬×高
                            XYZ viewDir = t.BasisZ; // 視圖看向的方向
                            foreach (var wd in allWindowDetails)
                            {
                                if (!wd.inZone || wd.areaInZone <= 0) continue;

                                Element winElem = doc.GetElement(new ElementId(wd.id));
                                if (winElem == null) continue;

                                FamilyInstance winFI = winElem as FamilyInstance;
                                if (winFI == null) continue;

                                // 檢查窗戶的宿主牆是否面向此立面視圖
                                Wall hostWall = winFI.Host as Wall;
                                if (hostWall == null) continue;

                                LocationCurve wallLoc = hostWall.Location as LocationCurve;
                                if (wallLoc == null) continue;

                                XYZ wallDirection = (wallLoc.Curve.GetEndPoint(1) - wallLoc.Curve.GetEndPoint(0)).Normalize();
                                XYZ wallNormal = wallDirection.CrossProduct(XYZ.BasisZ).Normalize();

                                // 牆法線與視圖方向的點積 > 0.7 → 窗戶面對此視圖
                                double dot = Math.Abs(wallNormal.DotProduct(viewDir));
                                if (dot < 0.5) continue;

                                // 取得窗戶位置
                                LocationPoint winLoc = winElem.Location as LocationPoint;
                                if (winLoc == null) continue;

                                // 投影到視圖平面
                                XYZ winModelPos = winLoc.Point;
                                double depth = (winModelPos - t.Origin).DotProduct(t.BasisZ);
                                XYZ projected = winModelPos - depth * t.BasisZ;

                                // 標註在窗戶下方
                                XYZ textOffset = new XYZ(0, 0, -0.5); // 下方 0.5ft
                                XYZ textPos = projected + textOffset;

                                if (textType != null)
                                {
                                    try
                                    {
                                        TextNoteOptions opts = new TextNoteOptions
                                        {
                                            TypeId = textType.Id,
                                            HorizontalAlignment = HorizontalTextAlignment.Center
                                        };
                                        // 窗寬 × 帶內高（有效面積）
                                        double winWidthMM = wd.width;
                                        double heightInZoneMM = wd.heightInZone;
                                        string winText = $"帶內 {winWidthMM:F0}×{heightInZoneMM:F0}mm\n" +
                                                        $"={wd.areaInZone:F3}m²";
                                        TextNote.Create(doc, newView.Id, textPos, winText, opts);
                                    }
                                    catch (Exception) { /* 忽略個別元素處理失敗 */ }
                                }
                            }
                        }

                        if (firstCreatedViewId == null) firstCreatedViewId = newViewId.GetIdValue();

                        createdViewIds.Add(new
                        {
                            ViewId = newViewId.GetIdValue(),
                            ViewName = newView.Name,
                            SourceView = sourceView.Name
                        });
                    }

                    trans.Commit();
                }

                // 切換到第一個新建的立面
                if (firstCreatedViewId != null)
                {
                    _uiApp.ActiveUIDocument.ActiveView = doc.GetElement(new ElementId(firstCreatedViewId.Value)) as View;
                }
            }

            return new
            {
                LevelName = level.Name,
                LevelElevation = Math.Round(levelElevation * FEET_TO_MM, 1),
                IsBasement = isBasement,
                CeilingHeightSource = ceilingHeightSource,
                SmokeZoneHeight = smokeZoneHeight,
                AnnotatedViews = createdViewIds,
                LegalBasis = new
                {
                    WindowlessRoom = "建技規§1第35款第三目 + §100②：>50m²居室，天花板下80cm通風面積<2%",
                    SmokeExhaust = "建技規§101① + 消防§188③⑦：排煙口面積≥防煙區劃2%，設於天花板下80cm內",
                    Compartment = "建技規§101① + 消防§188①：每500m²以防煙壁區劃",
                    HorizontalDistance = "消防§188③：任一位置至排煙口水平距離≤30m"
                },
                Rooms = roomResults,
                LevelSummary = new
                {
                    TotalRooms = totalRooms,
                    RoomsSkippedNonResidential = roomsSkippedNonResidential,
                    NonResidentialReason = "非居室空間（走廊、樓梯等）免檢討",
                    RoomsSkippedSmall = roomsSkipped,
                    SmallRoomReason = "面積 ≤ 50 m² 免檢討",
                    RoomsChecked = roomsChecked,
                    RoomsCompliant = roomsCompliant,
                    RoomsFailed = roomsFailed,
                    RoomsNeedConfirm = roomsNeedConfirm
                }
            };
        }
    }
}
