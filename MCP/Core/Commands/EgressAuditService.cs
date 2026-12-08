using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.ExtensibleStorage;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// 避難路徑檢核服務 (Egress Audit Service)
    /// </summary>
    public class EgressAuditService
    {
        // 固定共用參數 GUID（收編時重新產生隨機 v4 GUID，取代來源的手造佔位值；deviation from source）
        public static readonly Guid GuidActualDist = new Guid("4d82f0c1-6918-463d-8149-99c3e854ca73");
        public static readonly Guid GuidMaxAllowed = new Guid("6897ca9e-ec5d-43c9-b096-b93a59e95e99");
        public static readonly Guid GuidIsCompliant = new Guid("f48f1b21-8849-439e-81ad-344ab8a217cd");
        public static readonly Guid GuidTargetExit = new Guid("04b2376d-22ed-48a4-b0b4-9960a45cb3a0");

        // 固定共用參數名稱
        public const string ParamActualDist = "Egress_Actual_Dist";
        public const string ParamMaxAllowed = "Egress_Max_Allowed";
        public const string ParamIsCompliant = "Egress_Is_Compliant";
        public const string ParamTargetExit = "Egress_Target_Exit";

        // 8 方位單位向量（供頂點向心內縮失敗時的放射搜尋備援）
        private static readonly XYZ[] EightDirections = new XYZ[]
        {
            new XYZ(1, 0, 0),
            new XYZ(Math.Sqrt(0.5), Math.Sqrt(0.5), 0),
            new XYZ(0, 1, 0),
            new XYZ(-Math.Sqrt(0.5), Math.Sqrt(0.5), 0),
            new XYZ(-1, 0, 0),
            new XYZ(-Math.Sqrt(0.5), -Math.Sqrt(0.5), 0),
            new XYZ(0, -1, 0),
            new XYZ(Math.Sqrt(0.5), -Math.Sqrt(0.5), 0)
        };

        private class EgressSharedParamSpec
        {
            public string Name { get; set; } = string.Empty;
            public Guid Guid { get; set; }
            public ForgeTypeId DataType { get; set; } = SpecTypeId.String.Text;
            public ForgeTypeId GroupType { get; set; } = GroupTypeId.Data;
        }

        private class ExitDoorTarget
        {
            public long DoorId { get; set; }
            public ElementId ElementId { get; set; } = ElementId.InvalidElementId;
            public string Label { get; set; } = string.Empty;
            public XYZ Point { get; set; } = XYZ.Zero;
        }

        private class CandidateEgressPath
        {
            public PathOfTravel Path { get; set; } = null!;
            public int StartIndex { get; set; }
            public int ExitIndex { get; set; }
            public double LengthFeet { get; set; }
        }

        private class ExitEvaluation
        {
            public int ExitIndex { get; set; }
            public int CoveredVertexCount { get; set; }
            public CandidateEgressPath WorstPath { get; set; } = null!;
        }

        private static readonly IReadOnlyList<EgressSharedParamSpec> RoomSharedParamSpecs = new List<EgressSharedParamSpec>
        {
            new EgressSharedParamSpec
            {
                Name = ParamActualDist,
                Guid = GuidActualDist,
                DataType = SpecTypeId.Length,
                GroupType = GroupTypeId.Geometry
            },
            new EgressSharedParamSpec
            {
                Name = ParamMaxAllowed,
                Guid = GuidMaxAllowed,
                DataType = SpecTypeId.Length,
                GroupType = GroupTypeId.Geometry
            },
            new EgressSharedParamSpec
            {
                Name = ParamIsCompliant,
                Guid = GuidIsCompliant,
                DataType = SpecTypeId.String.Text,
                GroupType = GroupTypeId.Data
            },
            new EgressSharedParamSpec
            {
                Name = ParamTargetExit,
                Guid = GuidTargetExit,
                DataType = SpecTypeId.String.Text,
                GroupType = GroupTypeId.IdentityData
            }
        };

        /// <summary>
        /// 自動檢查並在房間（OST_Rooms）品類建立 4 個避難檢核共用參數。
        /// </summary>
        public static void EnsureRoomSharedParameters(Document doc)
        {
            if (doc == null)
                throw new ArgumentNullException(nameof(doc));

            // 先檢查是否所有參數皆已存在
            bool allExist = true;
            foreach (var spec in RoomSharedParamSpecs)
            {
                if (SharedParameterElement.Lookup(doc, spec.Guid) == null)
                {
                    allExist = false;
                    break;
                }
            }

            if (allExist)
                return;

            var app = doc.Application;
            string originalSharedParametersFilename = app.SharedParametersFilename;
            string tempFilePath = Path.Combine(
                Path.GetTempPath(),
                $"RevitMCP_EgressParams_{Guid.NewGuid():N}.txt");

            try
            {
                File.WriteAllText(tempFilePath, string.Empty);
                app.SharedParametersFilename = tempFilePath;

                DefinitionFile defFile = app.OpenSharedParameterFile();
                if (defFile == null)
                    throw new InvalidOperationException($"無法開啟臨時共用參數檔: {tempFilePath}");

                DefinitionGroup defGroup = defFile.Groups.get_Item("EgressAudit")
                    ?? defFile.Groups.Create("EgressAudit");

                Category roomCategory = Category.GetCategory(doc, BuiltInCategory.OST_Rooms);
                if (roomCategory == null)
                    throw new InvalidOperationException("找不到房間品類 (OST_Rooms)");

                CategorySet categorySet = app.Create.NewCategorySet();
                categorySet.Insert(roomCategory);

                bool ownTransaction = !doc.IsModifiable;
                Transaction? trans = ownTransaction ? new Transaction(doc, "建立避難檢核房間共用參數") : null;

                try
                {
                    trans?.Start();

                    foreach (var spec in RoomSharedParamSpecs)
                    {
                        // 1. 先用 SharedParameterElement.Lookup(doc, guid) 檢查是否已存在，若已存在則跳過
                        SharedParameterElement existingElement = SharedParameterElement.Lookup(doc, spec.Guid);
                        if (existingElement != null)
                            continue;

                        // 2. 建立外部參數定義（指定固定 GUID 與型別）
                        var options = new ExternalDefinitionCreationOptions(spec.Name, spec.DataType)
                        {
                            GUID = spec.Guid,
                            Visible = true,
                            UserModifiable = true,
                            // deviation from source (2026-12-09 live-test fix): lets Parameter.ClearValue() reset a result
                            // (needed by clearPreviousResults; numeric parameters cannot be emptied any other way).
                            // Only affects parameters created from now on; existing ones keep their definition.
                            HideWhenNoValue = true
                        };

                        Definition externalDef = defGroup.Definitions.Create(options);

                        // 3. 綁定為 InstanceBinding 至 OST_Rooms
                        InstanceBinding instanceBinding = app.Create.NewInstanceBinding(categorySet);
                        bool bound = doc.ParameterBindings.Insert(externalDef, instanceBinding, spec.GroupType);
                        if (!bound)
                        {
                            doc.ParameterBindings.ReInsert(externalDef, instanceBinding, spec.GroupType);
                        }

                        // 4. 透過 InternalDefinition.SetAllowVaryBetweenGroups(doc, true) 開啟「值可以依群組實例而異」
                        //    注意：Revit API 中 SpecTypeId.Length 等長度型別不支援 AllowVaryBetweenGroups，需捕獲 ArgumentException
                        SharedParameterElement createdElement = SharedParameterElement.Lookup(doc, spec.Guid);
                        InternalDefinition? internalDef = createdElement?.GetDefinition();
                        if (internalDef != null)
                        {
                            try
                            {
                                internalDef.SetAllowVaryBetweenGroups(doc, true);
                            }
                            catch (Autodesk.Revit.Exceptions.ArgumentException)
                            {
                                // SpecTypeId.Length 不支援 VaryBetweenGroups，略過即可
                            }
                        }
                    }

                    trans?.Commit();
                }
                catch
                {
                    if (trans != null && trans.HasStarted() && !trans.HasEnded())
                    {
                        trans.RollBack();
                    }
                    throw;
                }
                finally
                {
                    trans?.Dispose();
                }
            }
            finally
            {
                // 確保無論成功或失敗都會還原 app.SharedParametersFilename 並清理暫存檔
                try
                {
                    app.SharedParametersFilename = originalSharedParametersFilename ?? string.Empty;
                }
                catch
                {
                    // 忽略原路徑無效時的還原例外
                }

                try
                {
                    if (File.Exists(tempFilePath))
                    {
                        File.Delete(tempFilePath);
                    }
                }
                catch
                {
                    // 忽略暫存檔刪除失敗
                }
            }
        }

        // ===== deviation from source (2026-12-08 live-test fix): diagnostics types =====
        private class StartPointDiag
        {
            public int BoundaryVertexCount { get; set; }
            public int VerticesRejectedByInRoomTest { get; set; }
            public int StartPointsUsed { get; set; }
            public string Source { get; set; } = "insetVertices"; // insetVertices | locationPointFallback
        }

        private class CreateMappedDiag
        {
            public bool ReturnedNull { get; set; }
            public int RawCount { get; set; }
            public int NullOrInvalidCount { get; set; }
            public int ZeroLengthCount { get; set; }
            public Dictionary<string, int>? StatusCounts { get; set; }
            public string? Exception { get; set; }
        }

        private class InteriorRejection
        {
            public int CurveIndex { get; set; }
            public double SampleXmm { get; set; }
            public double SampleYmm { get; set; }
            public double? DistanceToNearestAllowedDoorCenterMm { get; set; }
            public bool RoomFoundAtSample { get; set; }
            public string? Note { get; set; }
        }

        private class InteriorCheckDiag
        {
            public string Mode { get; set; } = "strict";
            public int Tested { get; set; }
            public int Rejected { get; set; } // 「off」模式下為「若啟用將被剔除」的條數
            public List<InteriorRejection> FirstRejections { get; set; } = new List<InteriorRejection>();
        }

        private class RoomDiag
        {
            public string? PhaseName { get; set; }
            public StartPointDiag StartPoints { get; set; } = new StartPointDiag();
            public CreateMappedDiag CreateMapped { get; set; } = new CreateMappedDiag();
            public InteriorCheckDiag InteriorCheck { get; set; } = new InteriorCheckDiag();
        }

        private class ExitTargetDiag
        {
            public long DoorId { get; set; }
            public string Branch { get; set; } = "notResolved"; // plusSide | minusSide | bothSidesRouteSide | eightDirection | rawCenter | notResolved
            public string? Reason { get; set; }
            public long? RoomIdAtTarget { get; set; }
            public string? RoomNameAtTarget { get; set; }
            public double? XMm { get; set; }
            public double? YMm { get; set; }
        }

        private class BarrierDiag
        {
            public bool CreateBarriersEnabled { get; set; } = true;
            public int DoorsScanned { get; set; }
            public int DoorsSkippedOtherLevel { get; set; }
            public int DoorsSkippedNoRoomEitherSide { get; set; }
            public int DoorsClassifiedExterior { get; set; }
            public int BarrierGroupsBuilt { get; set; }
            public int WallsCreated { get; set; }
            public List<string> WallCreateFailures { get; set; } = new List<string>();
            public string? WallTypeName { get; set; }
            public double? WallTypeWidthMm { get; set; }
            public int TempWallsRemoved { get; set; }
        }

        // ===== deviation from source (2026-12-09 live-test fix): new helper types =====
        private class RemovedPathsInView
        {
            public long? ViewId { get; set; }
            public string? ViewName { get; set; }
            public int Count { get; set; }
            public int TagCount { get; set; }
        }

        private class PerExitStats
        {
            public Dictionary<string, int> Statuses { get; } = new Dictionary<string, int>();
            public int InvalidOrNull { get; set; }
            public int ZeroLength { get; set; }
            public int RejectedByInterior { get; set; }
        }

        // ===== deviation from source (2026-12-09 live-test fix 2): marker identifying paths created by this tool =====
        private class CleanupResult
        {
            public List<RemovedPathsInView> RemovedMarked { get; } = new List<RemovedPathsInView>();
            public List<RemovedPathsInView> RemovedUnmarkedInAuditView { get; } = new List<RemovedPathsInView>();
            public int UnmarkedLeftInAuditView { get; set; }
        }

        private const string PathMarkerPrefix = "RevitMCP.EgressAudit|room=";
        // fixed GUID (randomly generated once); never change - Extensible Storage schema definitions are immutable once registered
        private static readonly Guid PathMarkerSchemaGuid = new Guid("54b4faf1-3e82-482c-854b-97eaafab51fc");
        private const string PathMarkerField = "Marker";

        private static Schema GetOrCreatePathMarkerSchema()
        {
            Schema schema = Schema.Lookup(PathMarkerSchemaGuid);
            if (schema != null) return schema;

            SchemaBuilder builder = new SchemaBuilder(PathMarkerSchemaGuid);
            builder.SetSchemaName("RevitMCP_EgressAuditPathMarker");
            builder.SetReadAccessLevel(AccessLevel.Public);
            builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField(PathMarkerField, typeof(string));
            return builder.Finish();
        }

        /// <summary>Marks a kept PathOfTravel as created by this tool for a room. Comments parameter if present, writable and empty;
        /// otherwise Extensible Storage. Returns "Comments", "ExtensibleStorage" or "Failed".</summary>
        private static string MarkEgressPath(PathOfTravel path, long roomIdValue)
        {
            string marker = PathMarkerPrefix + roomIdValue;
            try
            {
                Parameter? c = path.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (c != null && !c.IsReadOnly && c.StorageType == StorageType.String && string.IsNullOrEmpty(c.AsString()))
                {
                    if (c.Set(marker))
                        return "Comments";
                }
            }
            catch
            {
                // fall through to Extensible Storage
            }

            try
            {
                Schema schema = GetOrCreatePathMarkerSchema();
                Entity entity = new Entity(schema);
                entity.Set(schema.GetField(PathMarkerField), marker);
                path.SetEntity(entity);
                return "ExtensibleStorage";
            }
            catch
            {
                return "Failed";
            }
        }

        /// <summary>The room id recorded by MarkEgressPath, or null when the path carries no marker of this tool.</summary>
        private static long? ReadEgressPathMarkerRoomId(PathOfTravel path)
        {
            string? marker = null;
            try
            {
                string? comment = path.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                if (!string.IsNullOrEmpty(comment) && comment!.StartsWith(PathMarkerPrefix, StringComparison.Ordinal))
                    marker = comment;
            }
            catch { /* ignore */ }

            if (marker == null)
            {
                try
                {
                    Schema schema = GetOrCreatePathMarkerSchema();
                    Entity entity = path.GetEntity(schema);
                    if (entity != null && entity.IsValid())
                        marker = entity.Get<string>(schema.GetField(PathMarkerField));
                }
                catch { /* ignore */ }
            }

            if (marker != null && marker.StartsWith(PathMarkerPrefix, StringComparison.Ordinal)
                && long.TryParse(marker.Substring(PathMarkerPrefix.Length), out long id))
                return id;
            return null;
        }

        public const string DiagnosticComplianceText = "診斷模式（非有效檢核）";

        /// <summary>Formats a length (internal feet) with the document's own project units (the same units the schedule uses).</summary>
        private static string FormatProjectLength(Document doc, double feet)
        {
            try
            {
                return UnitFormatUtils.Format(doc.GetUnits(), SpecTypeId.Length, feet, false);
            }
            catch
            {
                return Math.Round(feet, 4).ToString("0.####") + " ft（內部單位；專案單位格式化失敗）";
            }
        }

        /// <summary>The project's length display unit (id + label), or null if it cannot be read.</summary>
        private static object? DescribeProjectLengthUnit(Document doc)
        {
            try
            {
                FormatOptions fo = doc.GetUnits().GetFormatOptions(SpecTypeId.Length);
                ForgeTypeId unitId = fo.GetUnitTypeId();
                string label;
                try { label = LabelUtils.GetLabelForUnit(unitId); }
                catch { label = unitId.TypeId; }
                return new { UnitTypeId = unitId.TypeId, Label = label };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>True when the room still carries a value in any of the four egress result parameters.</summary>
        private static bool RoomHasEgressResult(Room room)
        {
            try
            {
                Parameter? isC = room.get_Parameter(GuidIsCompliant);
                if (isC != null && isC.HasValue && !string.IsNullOrEmpty(isC.AsString())) return true;
                Parameter? te = room.get_Parameter(GuidTargetExit);
                if (te != null && te.HasValue && !string.IsNullOrEmpty(te.AsString())) return true;
                Parameter? ad = room.get_Parameter(GuidActualDist);
                if (ad != null && ad.HasValue && Math.Abs(ad.AsDouble()) > 1e-9) return true;
                Parameter? ma = room.get_Parameter(GuidMaxAllowed);
                if (ma != null && ma.HasValue && Math.Abs(ma.AsDouble()) > 1e-9) return true;
            }
            catch
            {
                // parameter missing / unreadable: treated as no result
            }
            return false;
        }

        /// <summary>Rooms in the whole document that are NOT in this run but still carry earlier egress results.</summary>
        private static List<Room> FindRoomsWithPreviousResults(Document doc, ISet<long> runRoomIds)
        {
            var list = new List<Room>();
            foreach (Room r in new FilteredElementCollector(doc)
                         .OfCategory(BuiltInCategory.OST_Rooms)
                         .WhereElementIsNotElementType()
                         .OfType<Room>())
            {
                if (r == null || !r.IsValidObject || runRoomIds.Contains(r.Id.GetIdValue()))
                    continue;
                if (RoomHasEgressResult(r))
                    list.Add(r);
            }
            return list;
        }

        /// <summary>Clears the four result parameters of a room. Numeric ones use ClearValue(); if the parameter definition does
        /// not allow it (created before HideWhenNoValue was set) they fall back to 0 and the fallback is counted.</summary>
        private static void ClearRoomResults(Room room, ref int zeroFallbackCount)
        {
            foreach (Guid g in new[] { GuidIsCompliant, GuidTargetExit })
            {
                Parameter? p = room.get_Parameter(g);
                if (p != null && !p.IsReadOnly)
                    p.Set(string.Empty);
            }
            foreach (Guid g in new[] { GuidActualDist, GuidMaxAllowed })
            {
                Parameter? p = room.get_Parameter(g);
                if (p == null || p.IsReadOnly)
                    continue;
                bool cleared = false;
                try { cleared = p.ClearValue(); } catch { cleared = false; }
                if (!cleared)
                {
                    p.Set(0.0);
                    zeroFallbackCount++;
                }
            }
        }

        /// <summary>The level an exit door is hosted on; tries LevelId, the family level parameters, then the host's level.</summary>
        private static ElementId ResolveDoorLevelId(Document doc, FamilyInstance fi, out string source)
        {
            if (fi.LevelId != ElementId.InvalidElementId && doc.GetElement(fi.LevelId) is Level)
            {
                source = "LevelId";
                return fi.LevelId;
            }

            foreach (BuiltInParameter bip in new[] { BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM })
            {
                try
                {
                    Parameter? p = fi.get_Parameter(bip);
                    if (p != null && p.StorageType == StorageType.ElementId)
                    {
                        ElementId id = p.AsElementId();
                        if (id != ElementId.InvalidElementId && doc.GetElement(id) is Level)
                        {
                            source = bip.ToString();
                            return id;
                        }
                    }
                }
                catch
                {
                    // try the next source
                }
            }

            try
            {
                Element? host = fi.Host;
                if (host != null)
                {
                    if (host.LevelId != ElementId.InvalidElementId && doc.GetElement(host.LevelId) is Level)
                    {
                        source = "host.LevelId";
                        return host.LevelId;
                    }
                    Parameter? baseC = host.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT);
                    if (baseC != null && baseC.StorageType == StorageType.ElementId)
                    {
                        ElementId id = baseC.AsElementId();
                        if (id != ElementId.InvalidElementId && doc.GetElement(id) is Level)
                        {
                            source = "host.WALL_BASE_CONSTRAINT";
                            return id;
                        }
                    }
                }
            }
            catch
            {
                // fall through
            }

            source = "unresolved";
            return ElementId.InvalidElementId;
        }

        /// <summary>
        /// Rejects bad exit doors BEFORE any transaction: missing element, not a door, or hosted on a level other than the
        /// audit view's level. A door whose level cannot be determined is not rejected; a warning is returned instead.
        /// </summary>
        private static List<object> ValidateExitDoors(Document doc, IList<long> exitDoorIds, ViewPlan? auditView)
        {
            var checks = new List<object>();
            Level? auditLevel = auditView?.GenLevel;

            foreach (long rawId in exitDoorIds)
            {
                Element? e = doc.GetElement(((IdType)rawId).ToElementId());
                if (e == null)
                    throw new ArgumentException($"[EXIT_DOOR_NOT_FOUND] 找不到出口門元素 ID {rawId}（exitDoorIds）。未修改模型。");

                bool isDoor = e is FamilyInstance && e.Category != null
                    && e.Category.Id.GetIdValue() == (IdType)(int)BuiltInCategory.OST_Doors;
                if (!isDoor)
                    throw new ArgumentException($"[EXIT_DOOR_NOT_A_DOOR] 元素 ID {rawId} 不是門（類別：{e.Category?.Name ?? "無"}）。exitDoorIds 只能是門的族群實例。未修改模型。");

                var fi = (FamilyInstance)e;
                ElementId doorLevelId = ResolveDoorLevelId(doc, fi, out string levelSource);
                string? doorLevelName = doorLevelId != ElementId.InvalidElementId ? doc.GetElement(doorLevelId)?.Name : null;

                if (auditLevel == null)
                {
                    checks.Add(new
                    {
                        DoorId = rawId,
                        DoorLevel = doorLevelName,
                        AuditLevel = (string?)null,
                        LevelSource = levelSource,
                        Warning = "找不到檢核視圖的樓層，無法驗證出口門樓層（房間將因 NO_FLOOR_PLAN 失敗）"
                    });
                    continue;
                }

                if (doorLevelId == ElementId.InvalidElementId)
                {
                    checks.Add(new
                    {
                        DoorId = rawId,
                        DoorLevel = (string?)null,
                        AuditLevel = auditLevel.Name,
                        LevelSource = levelSource,
                        Warning = "無法判定此出口門所在樓層（LevelId 無效，且族群樓層參數與宿主樓層皆取不到），未做樓層驗證；請自行確認它與檢核視圖同層"
                    });
                    continue;
                }

                if (doorLevelId != auditLevel.Id)
                    throw new ArgumentException(
                        $"[EXIT_DOOR_WRONG_LEVEL] 出口門 {rawId} 位於樓層「{doorLevelName}」，但檢核視圖「{auditView!.Name}」的樓層為「{auditLevel.Name}」。" +
                        "出口門必須與檢核視圖同層，否則路徑必然全數無效。未修改模型。");

                checks.Add(new
                {
                    DoorId = rawId,
                    DoorLevel = doorLevelName,
                    AuditLevel = auditLevel.Name,
                    LevelSource = levelSource,
                    Warning = (string?)null
                });
            }

            return checks;
        }

        private static string BuildExitReason(PerExitStats? st, int rawCount, bool returnedNull)
        {
            if (st == null)
                return returnedNull ? "CreateMapped 回傳 null，未對此出口產生任何路徑" : "CreateMapped 未對此出口產生任何路徑";

            var parts = new List<string>();
            foreach (var kv in st.Statuses.Where(kv => kv.Key != "Success").OrderBy(kv => kv.Key))
                parts.Add($"{kv.Key} × {kv.Value}");
            if (st.RejectedByInterior > 0)
                parts.Add($"全程室內檢核剔除 × {st.RejectedByInterior}");
            if (st.InvalidOrNull > 0)
                parts.Add($"無效／null 路徑 × {st.InvalidOrNull}");
            if (st.ZeroLength > 0)
                parts.Add($"長度為 0 × {st.ZeroLength}");
            if (parts.Count == 0)
                parts.Add(rawCount == 0 ? "CreateMapped 未產生任何路徑" : "無可用路徑（無法逐出口歸因）");
            return string.Join("；", parts);
        }

        private static double Mm(double feet) =>
            Math.Round(UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Millimeters), 1);

        /// <summary>
        /// 取得平面視圖的階段（VIEW_PHASE）；視圖沒有階段時退回專案最後一個階段。
        /// </summary>
        private static Phase? ResolveViewPhase(Document doc, ViewPlan? view, out string source)
        {
            Phase? phase = null;
            if (view != null)
            {
                try
                {
                    ElementId pid = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;
                    if (pid != ElementId.InvalidElementId)
                        phase = doc.GetElement(pid) as Phase;
                }
                catch
                {
                    phase = null;
                }
            }

            if (phase != null)
            {
                source = "view";
                return phase;
            }

            source = "lastProjectPhase";
            Phase? last = null;
            foreach (Phase p in doc.Phases)
                last = p;
            return last;
        }

        private static Room? RoomAt(Document doc, XYZ pt, Phase? phase)
        {
            return phase != null ? doc.GetRoomAtPoint(pt, phase) : doc.GetRoomAtPoint(pt);
        }

        /// <summary>
        /// 從 JSON 參數解析並執行避難路徑檢核（供 CommandExecutor 呼叫）
        /// </summary>
        public static object ExecuteEgressAudit(Document doc, JObject parameters)
        {
            if (doc == null)
                throw new ArgumentNullException(nameof(doc));
            if (parameters == null)
                throw new ArgumentNullException(nameof(parameters));

            List<long> roomIds = parameters["roomIds"]?.Values<long>().ToList() ?? new List<long>();
            List<long> exitDoorIds = parameters["exitDoorIds"]?.Values<long>().ToList() ?? new List<long>();
            // deviation from source: the contributor defaulted a missing limit to 30.0 m; the limit now has no default
            // and must be supplied by the user after confirming the occupancy class.
            JToken? maxToken = parameters["maxAllowedMeters"];
            if (maxToken == null
                || (maxToken.Type != JTokenType.Integer && maxToken.Type != JTokenType.Float)
                || maxToken.Value<double>() <= 0)
                throw new ArgumentException("缺少法規容許上限 (maxAllowedMeters)：此值必須由使用者確認使用類組後提供（須大於 0），系統不提供預設值，也不自行推斷法規條款");
            double maxAllowedMeters = maxToken.Value<double>();
            bool dimensionSegments = parameters["dimensionSegments"]?.Value<bool>() ?? true;
            string? occupancyCategory = parameters["occupancyCategory"]?.Value<string>();
            // deviation from source (2026-12-08 live-test fix): exitSideRoomIds / interiorCheck / createBarriers inputs
            List<long> exitSideRoomIds = parameters["exitSideRoomIds"]?.Values<long>().ToList() ?? new List<long>();
            string interiorCheck = parameters["interiorCheck"]?.Value<string>() ?? "strict";
            bool createBarriers = parameters["createBarriers"]?.Value<bool>() ?? true;
            // deviation from source (2026-12-09 live-test fix): clearPreviousResults input
            bool clearPreviousResults = parameters["clearPreviousResults"]?.Value<bool>() ?? false;
            // deviation from source (2026-12-09 live-test fix 2): opt-in removal of UNMARKED paths in the audit view
            bool removeUnmarkedPathsInAuditView = parameters["removeUnmarkedPathsInAuditView"]?.Value<bool>() ?? false;

            return ExecuteEgressAudit(doc, roomIds, exitDoorIds, maxAllowedMeters, dimensionSegments, occupancyCategory,
                exitSideRoomIds, interiorCheck, createBarriers, clearPreviousResults, removeUnmarkedPathsInAuditView);
        }

        /// <summary>
        /// 執行房間避難路徑檢核 (audit_room_egress)
        /// </summary>
        public static object ExecuteEgressAudit(
            Document doc,
            IList<long> roomIds,
            IList<long> exitDoorIds,
            double maxAllowedMeters,
            bool dimensionSegments = true,
            string? occupancyCategory = null,
            IList<long>? exitSideRoomIds = null,
            string interiorCheck = "strict",
            bool createBarriers = true,
            bool clearPreviousResults = false,
            bool removeUnmarkedPathsInAuditView = false)
        {
            if (doc == null)
                throw new ArgumentNullException(nameof(doc));
            if (roomIds == null || roomIds.Count == 0)
                throw new ArgumentException("請提供至少一個房間 ID (roomIds)");
            if (exitDoorIds == null || exitDoorIds.Count == 0)
                throw new ArgumentException("請提供至少一個出口門 ID (exitDoorIds)");
            if (maxAllowedMeters <= 0)
                throw new ArgumentException("法規容許上限 (maxAllowedMeters) 必須大於 0");

            // deviation from source (2026-12-08 live-test fix): diagnostic switches (default behaviour unchanged)
            string interiorMode = (interiorCheck ?? "strict").Trim().ToLowerInvariant();
            if (interiorMode != "strict" && interiorMode != "off")
                throw new ArgumentException("interiorCheck 僅接受 \"strict\"（預設）或 \"off\"（診斷用）");
            bool interiorOff = interiorMode == "off";
            bool diagnosticMode = interiorOff || !createBarriers;

            // deviation from source (2026-12-09 live-test fix): one CandidateExits entry per requested door, so duplicates are dropped
            exitDoorIds = exitDoorIds.Distinct().ToList();

            double maxAllowedFeet = UnitUtils.ConvertToInternalUnits(maxAllowedMeters, UnitTypeId.Meters);
            double insetFeet = UnitUtils.ConvertToInternalUnits(0.3, UnitTypeId.Meters);
            double minSegmentFeet = UnitUtils.ConvertToInternalUnits(0.1, UnitTypeId.Meters); // 最小標註線段門檻 10cm (0.1m)
            HashSet<long> targetExitDoorIdSet = new HashSet<long>(exitDoorIds);
            HashSet<long> exitSideRoomIdSet = new HashSet<long>(exitSideRoomIds ?? new List<long>());

            ElementId dashPatternId = FindDashLinePatternId(doc);
            var roomResults = new List<object>();
            int compliantCount = 0;
            int nonCompliantCount = 0;
            int failedCount = 0;
            string resolvedLevelName = string.Empty;
            double resolvedLevelElevationMeters = 0.0;
            long resolvedViewId = 0;
            string resolvedViewName = string.Empty;
            long resolvedScheduleId = 0;
            string resolvedScheduleName = EgressSheetNoteService.DefaultScheduleName;
            List<string> resolvedScheduleFields = new List<string>();
            var assignedRoomCounts = new Dictionary<long, int>();

            string resolvedOccupancyCategory = !string.IsNullOrWhiteSpace(occupancyCategory)
                ? occupancyCategory!
                : "未指定（須由使用者確認）"; // deviation from source: no clause label is inferred from the distance

            // 預先收集有效 Room 與對應平面視圖，以便統一建立非目標外門臨時阻斷牆與清理舊路徑
            var validRooms = new List<Room>();
            ViewPlan? primaryViewPlan = null;
            string primaryViewBranch = "none";
            foreach (long rawRoomId in roomIds)
            {
                Room? r = doc.GetElement(((IdType)rawRoomId).ToElementId()) as Room;
                if (r != null && r.Area > 0)
                {
                    validRooms.Add(r);
                    if (primaryViewPlan == null)
                    {
                        primaryViewPlan = ResolveFloorPlanForRoom(doc, r, out primaryViewBranch);
                    }
                }
            }

            // deviation from source (2026-12-08 live-test fix): resolve the audit view's phase once and pass it down
            Phase? primaryPhase = ResolveViewPhase(doc, primaryViewPlan, out string primaryPhaseSource);
            string? primaryPhaseName = primaryPhase?.Name;
            var viewPhaseCache = new Dictionary<long, Phase?>();

            // deviation from source (2026-12-09 live-test fix): reject missing / non-door / other-level exit doors before any transaction
            List<object> exitDoorChecks = ValidateExitDoors(doc, exitDoorIds, primaryViewPlan);

            // 解析所有出口門元素與座標（步驟 1：將出口門目標點向室內側微幅內縮，確保終點位於室內空間）
            var auditedRoomIdSet = new HashSet<long>(validRooms.Select(r => (long)r.Id.GetIdValue()));
            var exitTargets = new List<ExitDoorTarget>();
            var exitTargetDiags = new List<ExitTargetDiag>();
            foreach (long rawDoorId in exitDoorIds)
            {
                ElementId doorElemId = ((IdType)rawDoorId).ToElementId();
                Element doorElem = doc.GetElement(doorElemId);
                if (doorElem == null)
                {
                    exitTargetDiags.Add(new ExitTargetDiag { DoorId = rawDoorId, Branch = "notResolved", Reason = "找不到該門元素" });
                    continue;
                }

                XYZ? doorPt = GetInteriorDoorTargetPoint(
                    doc, doorElem, insetFeet, primaryPhase, auditedRoomIdSet, exitSideRoomIdSet,
                    out string targetBranch, out string? targetReason);
                if (doorPt == null)
                {
                    exitTargetDiags.Add(new ExitTargetDiag { DoorId = rawDoorId, Branch = "notResolved", Reason = "無法取得門中心點" });
                    continue;
                }

                Room? roomAtTarget = RoomAt(doc, new XYZ(doorPt.X, doorPt.Y, doorPt.Z + 2.0), primaryPhase);
                exitTargetDiags.Add(new ExitTargetDiag
                {
                    DoorId = rawDoorId,
                    Branch = targetBranch,
                    Reason = targetReason,
                    RoomIdAtTarget = roomAtTarget?.Id.GetIdValue(),
                    RoomNameAtTarget = roomAtTarget?.Name,
                    XMm = Mm(doorPt.X),
                    YMm = Mm(doorPt.Y)
                });

                string mark = doorElem.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? string.Empty;
                string label = !string.IsNullOrWhiteSpace(mark)
                    ? $"{mark} (ID:{rawDoorId})"
                    : $"{doorElem.Name} (ID:{rawDoorId})";

                exitTargets.Add(new ExitDoorTarget
                {
                    DoorId = rawDoorId,
                    ElementId = doorElemId,
                    Label = label,
                    Point = doorPt
                });
            }

            if (exitTargets.Count == 0)
                throw new InvalidOperationException("無法從 exitDoorIds 解析出任何有效的出口門座標");

            var barrierDiag = new BarrierDiag { CreateBarriersEnabled = createBarriers };
            string prepTransactionStatus = "NotRun";
            bool rolledBack = false;
            string rollbackReason = string.Empty; // diagnosticMode | allRoomsFailed
            int diagnosticMeasuredCount = 0;
            // deviation from source (2026-12-09 live-test fix): previous-results bookkeeping (fix 3) and removed old paths (fix 7)
            bool doClear = clearPreviousResults && !diagnosticMode;
            List<Room> previousOutside = FindRoomsWithPreviousResults(doc, auditedRoomIdSet);
            int clearZeroFallbackCount = 0;
            var removedPreviousPaths = new List<RemovedPathsInView>();
            var removedUnmarkedInAudit = new List<RemovedPathsInView>();
            int unmarkedLeftInAudit = 0;
            var markerStorageCounts = new Dictionary<string, int> { { "Comments", 0 }, { "ExtensibleStorage", 0 }, { "Failed", 0 } };
            object? scheduleRebuildInfo = null;
            string scheduleFilterDescription = "（未重建明細表）";

            using (TransactionGroup tg = new TransactionGroup(doc, "房間避難路徑檢核"))
            {
                tg.Start();

                try
                {
                    // 1. 先確保 OST_Rooms 的 4 個共用參數已建立並綁定
                    EnsureRoomSharedParameters(doc);

                    // 2. 清理受檢房間先前的舊 PathOfTravel 與分段標註輔助線，並於非目標建築外門建立臨時阻斷牆（步驟 2）
                    List<ElementId> tempBarrierWallIds = new List<ElementId>();
                    List<XYZ> levelDoorCenters = new List<XYZ>();
                    if (primaryViewPlan != null)
                    {
                        double primaryElevation = primaryViewPlan.GenLevel != null
                            ? primaryViewPlan.GenLevel.Elevation
                            : (validRooms.Count > 0
                                ? (doc.GetElement(validRooms[0].LevelId) as Level)?.Elevation ?? 0.0
                                : 0.0);

                        using (Transaction prepTrans = new Transaction(doc, "準備室內避難尋路環境"))
                        {
                            prepTrans.Start();
                            var fOpts = prepTrans.GetFailureHandlingOptions();
                            fOpts.SetFailuresPreprocessor(new SilentFailuresPreprocessor());
                            fOpts.SetClearAfterRollback(true);
                            fOpts.SetForcedModalHandling(false);
                            prepTrans.SetFailureHandlingOptions(fOpts);

                            var cleanupTargets = new List<Room>(validRooms);
                            if (doClear)
                            {
                                // deviation from source (2026-12-09 live-test fix): clearPreviousResults - wipe results of rooms
                                // outside this run and remove their previous paths / tags too
                                foreach (Room stale in previousOutside)
                                {
                                    ClearRoomResults(stale, ref clearZeroFallbackCount);
                                    cleanupTargets.Add(stale);
                                }
                            }
                            CleanupResult cleanup = CleanupPreviousRoomAuditElements(
                                doc, primaryViewPlan, cleanupTargets, primaryElevation, removeUnmarkedPathsInAuditView);
                            removedPreviousPaths = cleanup.RemovedMarked;
                            removedUnmarkedInAudit = cleanup.RemovedUnmarkedInAuditView;
                            unmarkedLeftInAudit = cleanup.UnmarkedLeftInAuditView;
                            tempBarrierWallIds = CreateTemporaryExteriorDoorBarriers(
                                doc,
                                primaryViewPlan,
                                targetExitDoorIdSet,
                                primaryElevation,
                                primaryPhase,
                                createBarriers,
                                barrierDiag,
                                out levelDoorCenters);
                            doc.Regenerate();
                            prepTransactionStatus = prepTrans.Commit().ToString();
                        }
                    }

                    // 3. 逐一檢核每個 Room
                    foreach (long rawRoomId in roomIds)
                    {
                        ElementId roomElemId = ((IdType)rawRoomId).ToElementId();
                        Room? room = doc.GetElement(roomElemId) as Room;
                        var roomDiag = new RoomDiag();
                        roomDiag.InteriorCheck.Mode = interiorMode;

                        void FailRoom(string errorCode, string error, List<object>? failCandidateExits = null)
                        {
                            failedCount++;
                            // deviation from source (2026-12-09 live-test fix): CandidateExits always lists every requested exit door
                            List<object> failExits = failCandidateExits ?? exitTargets
                                .Select(t => (object)new
                                {
                                    DoorId = t.DoorId,
                                    Label = t.Label,
                                    FarthestDistanceMeters = (double?)null,
                                    FarthestDistanceDisplay = (string?)null,
                                    CoveredVertices = 0,
                                    TotalVertices = roomDiag.StartPoints.StartPointsUsed,
                                    IsNearest = false,
                                    Usable = false,
                                    Reason = "此房間未進入逐出口路徑評估（" + errorCode + "）"
                                })
                                .ToList();
                            roomResults.Add(new
                            {
                                RoomId = rawRoomId,
                                RoomName = room?.Name,
                                RoomNumber = room?.Number,
                                Success = false,
                                ErrorCode = errorCode,
                                Error = error,
                                CandidateExits = failExits,
                                Diagnostics = roomDiag
                            });
                            Logger.Info($"[EgressAudit] room={rawRoomId} FAIL code={errorCode} phase={roomDiag.PhaseName ?? "-"} " +
                                $"startPts={roomDiag.StartPoints.StartPointsUsed}/{roomDiag.StartPoints.BoundaryVertexCount} " +
                                $"raw={roomDiag.CreateMapped.RawCount} null={roomDiag.CreateMapped.NullOrInvalidCount} zero={roomDiag.CreateMapped.ZeroLengthCount} " +
                                $"interiorTested={roomDiag.InteriorCheck.Tested} interiorRejected={roomDiag.InteriorCheck.Rejected}");
                        }

                        if (room == null || room.Area <= 0)
                        {
                            FailRoom(room == null ? "ROOM_NOT_FOUND" : "ROOM_NOT_ENCLOSED",
                                room == null ? "找不到該房間元素" : "房間未封閉或面積為 0");
                            continue;
                        }

                        ViewPlan? viewPlan = ResolveFloorPlanForRoom(doc, room, out string roomViewBranch);
                        if (viewPlan == null)
                        {
                            FailRoom("NO_FLOOR_PLAN", "找不到與該房間同一樓層的非樣板平面視圖 (ViewPlan)；本工具不再退用其他樓層的作用中視圖");
                            continue;
                        }

                        long viewKey = viewPlan.Id.GetIdValue();
                        if (!viewPhaseCache.TryGetValue(viewKey, out Phase? roomPhase))
                        {
                            roomPhase = ResolveViewPhase(doc, viewPlan, out _);
                            viewPhaseCache[viewKey] = roomPhase;
                        }
                        roomDiag.PhaseName = roomPhase?.Name;

                        double planElevation = viewPlan.GenLevel != null
                            ? viewPlan.GenLevel.Elevation
                            : (doc.GetElement(room.LevelId) as Level)?.Elevation ?? 0.0;

                        if (resolvedViewId == 0)
                        {
                            resolvedViewId = viewPlan.Id.GetIdValue();
                            resolvedViewName = viewPlan.Name ?? string.Empty;
                            Level? lvl = viewPlan.GenLevel ?? (doc.GetElement(room.LevelId) as Level);
                            resolvedLevelName = lvl?.Name ?? resolvedViewName;
                            resolvedLevelElevationMeters = Math.Round(
                                UnitUtils.ConvertFromInternalUnits(planElevation, UnitTypeId.Meters), 2);
                        }

                        List<XYZ> startPoints = GetInsetRoomBoundaryVertices(room, insetFeet, planElevation, roomDiag.StartPoints);
                        roomDiag.StartPoints.StartPointsUsed = startPoints.Count;
                        if (startPoints.Count == 0)
                        {
                            FailRoom("NO_START_POINTS",
                                "無法取得房間起點：房間邊界取不到，或所有頂點內縮後都不在房間內（請確認房間已封閉、且 Room 位於該平面視圖的階段）。見 Diagnostics.StartPoints");
                            continue;
                        }

                        List<XYZ> exitPointsOnPlan = exitTargets
                            .Select(t => new XYZ(t.Point.X, t.Point.Y, planElevation))
                            .ToList();

                        using (Transaction trans = new Transaction(doc, $"避難路徑檢核 - {room.Name}"))
                        {
                            trans.Start();
                            var fOpts = trans.GetFailureHandlingOptions();
                            fOpts.SetFailuresPreprocessor(new SilentFailuresPreprocessor());
                            fOpts.SetClearAfterRollback(true);
                            fOpts.SetForcedModalHandling(false);
                            trans.SetFailureHandlingOptions(fOpts);

                            // deviation from source (2026-12-08 live-test fix): use the overload that reports per-path
                            // calculation statuses (available since Revit 2020, present in the 2022-2027 API) and trap exceptions
                            IList<PathOfTravel>? createdPaths = null;
                            IList<PathOfTravelCalculationStatus>? calcStatuses = null;
                            try
                            {
                                createdPaths = PathOfTravel.CreateMapped(viewPlan, startPoints, exitPointsOnPlan, out calcStatuses);
                            }
                            catch (Exception createEx)
                            {
                                roomDiag.CreateMapped.Exception = createEx.GetType().Name + ": " + createEx.Message;
                                trans.RollBack();
                                FailRoom("CREATE_MAPPED_EXCEPTION",
                                    "PathOfTravel.CreateMapped 擲出例外：" + createEx.Message +
                                    "（常見：視圖裁剪被分割、模型範圍過大或幾何過多）。見 Diagnostics.CreateMapped.Exception");
                                continue;
                            }

                            var cm = roomDiag.CreateMapped;
                            cm.ReturnedNull = createdPaths == null;
                            cm.RawCount = createdPaths?.Count ?? 0;
                            if (calcStatuses != null && calcStatuses.Count > 0)
                            {
                                cm.StatusCounts = calcStatuses
                                    .GroupBy(s => s.ToString())
                                    .ToDictionary(g => g.Key, g => g.Count());
                            }

                            // deviation from source (2026-12-09 live-test fix): per-exit status bookkeeping. CreateMapped orders its
                            // results s0->e0, s1->e0, ... s0->e1 ..., so with N starts and M exits index i belongs to exit i / N when the
                            // counts match; otherwise the per-exit attribution of invalid paths / statuses is unavailable.
                            int exitCountForStats = exitTargets.Count;
                            var perExitStats = new Dictionary<int, PerExitStats>();
                            PerExitStats StatsFor(int ei)
                            {
                                if (!perExitStats.TryGetValue(ei, out PerExitStats? st))
                                {
                                    st = new PerExitStats();
                                    perExitStats[ei] = st;
                                }
                                return st;
                            }
                            bool indexAttributable = startPoints.Count > 0 && createdPaths != null
                                && createdPaths.Count == startPoints.Count * exitCountForStats;
                            if (calcStatuses != null && startPoints.Count > 0 && calcStatuses.Count == startPoints.Count * exitCountForStats)
                            {
                                for (int si = 0; si < calcStatuses.Count; si++)
                                {
                                    PerExitStats st = StatsFor(si / startPoints.Count);
                                    string key = calcStatuses[si].ToString();
                                    st.Statuses[key] = st.Statuses.TryGetValue(key, out int sc) ? sc + 1 : 1;
                                }
                            }

                            var interiorCandidates = new List<CandidateEgressPath>();
                            if (createdPaths != null)
                            {
                                int pathIndex = -1;
                                foreach (PathOfTravel p in createdPaths)
                                {
                                    pathIndex++;
                                    int attributedExit = indexAttributable ? pathIndex / startPoints.Count : -1;
                                    if (p == null || !p.IsValidObject)
                                    {
                                        cm.NullOrInvalidCount++;
                                        if (attributedExit >= 0) StatsFor(attributedExit).InvalidOrNull++;
                                        continue;
                                    }

                                    double lengthFeet = GetPathOfTravelLengthFeet(p);
                                    if (lengthFeet <= 1e-6)
                                    {
                                        cm.ZeroLengthCount++;
                                        if (attributedExit >= 0) StatsFor(attributedExit).ZeroLength++;
                                        continue;
                                    }

                                    // 步驟 3：檢核路徑是否全程位於建築物室內空間（排除任何穿越室外空地／中庭之路徑）
                                    // 診斷在刪除任何路徑之前完成，以免證據遺失。
                                    roomDiag.InteriorCheck.Tested++;
                                    bool interior = IsPathStrictlyInterior(
                                        doc, p, planElevation, levelDoorCenters, roomPhase, out InteriorRejection? rejection);
                                    if (!interior)
                                    {
                                        roomDiag.InteriorCheck.Rejected++;
                                        if (rejection != null && roomDiag.InteriorCheck.FirstRejections.Count < 2)
                                            roomDiag.InteriorCheck.FirstRejections.Add(rejection);
                                        if (!interiorOff)
                                        {
                                            StatsFor(FindClosestPointIndex(p.PathEnd, exitPointsOnPlan)).RejectedByInterior++;
                                            continue;
                                        }
                                    }

                                    int startIdx = FindClosestPointIndex(p.PathStart, startPoints);
                                    int exitIdx = FindClosestPointIndex(p.PathEnd, exitPointsOnPlan);

                                    interiorCandidates.Add(new CandidateEgressPath
                                    {
                                        Path = p,
                                        StartIndex = startIdx,
                                        ExitIndex = exitIdx,
                                        LengthFeet = lengthFeet
                                    });
                                }
                            }

                            // 多出口比選演算法（每個空間僅擇定 1 個最近出口）：
                            // (1) 依候選出口 (ExitIndex) 分組，計算「房內最遠角落 → 該出口」的室內路徑長度 L(R, E_k)
                            //     （同一頂點對同一出口若有重複路徑取最短；再取各頂點中的最大值作為該出口之代表距離）
                            // (2) 優先採用「可由最多房間角落以室內路徑到達」的出口，避免部分角落無法到達而低估距離
                            // (3) 於上述出口中選取 L(R, E_k) 最短者作為該空間的唯一最近出口 E*，僅保留其最不利路徑
                            // 註：CreateMapped 對「每個起點 × 每個終點」各產生一條路徑（官方文件：s0->e0, s1->e0, ... s0->e1 ...），
                            // 並非每個起點只連最近終點；因此 CoveredVertexCount＝「至少有一條通過室內檢核的路徑可到達該出口的內縮起點數」。
                            List<ExitEvaluation> exitEvaluations = interiorCandidates
                                .GroupBy(c => c.ExitIndex)
                                .Select(g =>
                                {
                                    List<CandidateEgressPath> perVertexBest = g
                                        .GroupBy(c => c.StartIndex)
                                        .Select(vg => vg.OrderBy(c => c.LengthFeet).First())
                                        .ToList();
                                    return new ExitEvaluation
                                    {
                                        ExitIndex = g.Key,
                                        CoveredVertexCount = perVertexBest.Count,
                                        WorstPath = perVertexBest.OrderByDescending(c => c.LengthFeet).First()
                                    };
                                })
                                .ToList();

                            int maxCoverage = exitEvaluations.Count > 0
                                ? exitEvaluations.Max(e => e.CoveredVertexCount)
                                : 0;

                            ExitEvaluation? nearestExitEval = exitEvaluations
                                .Where(e => e.CoveredVertexCount == maxCoverage)
                                .OrderBy(e => e.WorstPath.LengthFeet)
                                .FirstOrDefault();

                            CandidateEgressPath? worstBestPath = nearestExitEval?.WorstPath;

                            // deviation from source (2026-12-09 live-test fix): exactly one entry per requested exit door; an exit with
                            // no interior-valid path is listed as Usable=false with a Reason built from its per-exit counts.
                            var candidateExitSummaries = new List<object>();
                            foreach (ExitEvaluation e in exitEvaluations.OrderBy(e => e.WorstPath.LengthFeet))
                            {
                                candidateExitSummaries.Add(new
                                {
                                    DoorId = exitTargets[e.ExitIndex].DoorId,
                                    Label = exitTargets[e.ExitIndex].Label,
                                    FarthestDistanceMeters = (double?)Math.Round(
                                        UnitUtils.ConvertFromInternalUnits(e.WorstPath.LengthFeet, UnitTypeId.Meters), 2),
                                    FarthestDistanceDisplay = FormatProjectLength(doc, e.WorstPath.LengthFeet),
                                    CoveredVertices = e.CoveredVertexCount,
                                    TotalVertices = startPoints.Count,
                                    IsNearest = nearestExitEval != null && e.ExitIndex == nearestExitEval.ExitIndex,
                                    Usable = true,
                                    Reason = (string?)null
                                });
                            }
                            for (int xi = 0; xi < exitTargets.Count; xi++)
                            {
                                if (exitEvaluations.Any(e => e.ExitIndex == xi))
                                    continue;
                                perExitStats.TryGetValue(xi, out PerExitStats? xst);
                                candidateExitSummaries.Add(new
                                {
                                    DoorId = exitTargets[xi].DoorId,
                                    Label = exitTargets[xi].Label,
                                    FarthestDistanceMeters = (double?)null,
                                    FarthestDistanceDisplay = (string?)null,
                                    CoveredVertices = 0,
                                    TotalVertices = startPoints.Count,
                                    IsNearest = false,
                                    Usable = false,
                                    Reason = BuildExitReason(xst, cm.RawCount, cm.ReturnedNull)
                                });
                            }

                            // 其餘路徑全數 doc.Delete()
                            if (createdPaths != null)
                            {
                                ElementId keepId = worstBestPath?.Path.Id ?? ElementId.InvalidElementId;
                                foreach (PathOfTravel p in createdPaths)
                                {
                                    if (p != null && p.IsValidObject && p.Id != keepId)
                                    {
                                        doc.Delete(p.Id);
                                    }
                                }
                            }

                            if (worstBestPath == null)
                            {
                                trans.Commit();
                                string statusText = cm.StatusCounts != null
                                    ? "；計算狀態：" + string.Join("、", cm.StatusCounts.Select(kv => kv.Key + "×" + kv.Value))
                                    : string.Empty;
                                if (cm.ReturnedNull)
                                {
                                    FailRoom("CREATE_MAPPED_NULL",
                                        "PathOfTravel.CreateMapped 回傳 null：Revit 判定此視圖無法產生路徑（官方文件列出的情形：視圖啟用裁剪且起點或終點在裁剪範圍外、起訖點過近）" + statusText +
                                        "。請看 Diagnostics.View 的 CropActive 與 Diagnostics.ExitTargets", candidateExitSummaries);
                                }
                                else if (cm.RawCount == 0)
                                {
                                    FailRoom("CREATE_MAPPED_EMPTY", "PathOfTravel.CreateMapped 回傳空陣列（0 條路徑）" + statusText, candidateExitSummaries);
                                }
                                else if (roomDiag.InteriorCheck.Tested == 0)
                                {
                                    FailRoom("ALL_PATHS_INVALID",
                                        $"CreateMapped 回傳 {cm.RawCount} 筆，但全數為 null／失效（{cm.NullOrInvalidCount}）或長度為 0（{cm.ZeroLengthCount}），無可用路徑" + statusText +
                                        "（常見：起訖點被牆封閉、終點不可達，狀態含 NoPathOfTravel）", candidateExitSummaries);
                                }
                                else
                                {
                                    FailRoom("ALL_REJECTED_INTERIOR",
                                        $"CreateMapped 產生 {roomDiag.InteriorCheck.Tested} 條有效路徑，但全數被「全程室內」檢核剔除" + statusText +
                                        "。見 Diagnostics.InteriorCheck.FirstRejections（失敗取樣點、距最近允許門中心距離、該點是否找得到房間）；" +
                                        "若取樣點 RoomFoundAtSample 皆為 false，先檢查房間階段與走廊是否有放置 Room", candidateExitSummaries);
                                }
                                continue;
                            }

                            double actualDistFeet = worstBestPath.LengthFeet;
                            double actualDistMeters = Math.Round(
                                UnitUtils.ConvertFromInternalUnits(actualDistFeet, UnitTypeId.Meters), 2);
                            bool isCompliant = actualDistFeet <= maxAllowedFeet + 1e-6;
                            string complianceStatus = isCompliant ? "合格" : "不合格";
                            ExitDoorTarget chosenExit = exitTargets[worstBestPath.ExitIndex];

                            // 4. 寫入房間的 4 個 GUID 共用參數（長度以 Internal Feet 寫入）
                            // deviation from source (2026-12-09 live-test fix): diagnostic runs never write parameters
                            // (the whole TransactionGroup is rolled back at the end anyway; this is belt and braces).
                            if (!diagnosticMode)
                            {
                                SetRoomParameter(room, GuidActualDist, actualDistFeet);
                                SetRoomParameter(room, GuidMaxAllowed, maxAllowedFeet);
                                SetRoomParameter(room, GuidIsCompliant, complianceStatus);
                                SetRoomParameter(room, GuidTargetExit, chosenExit.Label);
                            }

                            // 5. 使用 View.SetElementOverrides 上色並嘗試建立 IndependentTag
                            OverrideGraphicSettings ogs = new OverrideGraphicSettings();
                            if (isCompliant)
                            {
                                ogs.SetProjectionLineColor(new Color(0, 170, 60));
                                ogs.SetProjectionLineWeight(5);
                            }
                            else
                            {
                                ogs.SetProjectionLineColor(new Color(220, 20, 20));
                                ogs.SetProjectionLineWeight(7);
                                if (dashPatternId != ElementId.InvalidElementId)
                                {
                                    ogs.SetProjectionLinePatternId(dashPatternId);
                                }
                            }
                            viewPlan.SetElementOverrides(worstBestPath.Path.Id, ogs);

                            // deviation from source (2026-12-09 live-test fix 2): mark the kept path as created by this tool for this room
                            markerStorageCounts[MarkEgressPath(worstBestPath.Path, rawRoomId)]++;

                            ElementId? createdTagId = TryCreatePathMidpointTag(doc, viewPlan, worstBestPath.Path);

                            // 6. 針對逃生路徑每個轉折線段（>= 10cm）建立 Revit 原生線性尺寸標註
                            var (segmentLengthsMeters, segmentDimensionIds, segmentLengthsDisplay) = CreatePathSegmentDimensions(
                                doc,
                                viewPlan,
                                worstBestPath.Path,
                                planElevation,
                                minSegmentFeet,
                                dimensionSegments,
                                isCompliant);

                            trans.Commit();

                            // deviation from source (2026-12-09 live-test fix): diagnostic runs are measured, never judged
                            if (diagnosticMode)
                                diagnosticMeasuredCount++;
                            else if (isCompliant)
                                compliantCount++;
                            else
                                nonCompliantCount++;

                            assignedRoomCounts[chosenExit.DoorId] = assignedRoomCounts.TryGetValue(chosenExit.DoorId, out int prevCount)
                                ? prevCount + 1
                                : 1;

                            Logger.Info($"[EgressAudit] room={rawRoomId} OK phase={roomDiag.PhaseName ?? "-"} " +
                                $"startPts={roomDiag.StartPoints.StartPointsUsed}/{roomDiag.StartPoints.BoundaryVertexCount} " +
                                $"raw={cm.RawCount} null={cm.NullOrInvalidCount} zero={cm.ZeroLengthCount} " +
                                $"interiorTested={roomDiag.InteriorCheck.Tested} interiorRejected={roomDiag.InteriorCheck.Rejected} " +
                                $"viewBranch={roomViewBranch} compliant={isCompliant}");

                            roomResults.Add(new
                            {
                                RoomId = rawRoomId,
                                RoomName = room.Name,
                                RoomNumber = room.Number,
                                Success = true,
                                // deviation from source (2026-12-09 live-test fix): in diagnostic mode the elements are rolled back,
                                // so their ids are not returned (null) and compliance is replaced by a neutral text.
                                PathOfTravelId = diagnosticMode ? (long?)null : worstBestPath.Path.Id.GetIdValue(),
                                TagId = diagnosticMode ? null : createdTagId?.GetIdValue(),
                                ActualDistanceMeters = actualDistMeters,
                                ActualDistanceDisplay = FormatProjectLength(doc, actualDistFeet),
                                MaxAllowedMeters = maxAllowedMeters,
                                MaxAllowedDisplay = FormatProjectLength(doc, maxAllowedFeet),
                                SegmentLengthsMeters = segmentLengthsMeters,
                                SegmentLengthsDisplay = segmentLengthsDisplay,
                                SegmentDimensionIds = diagnosticMode ? new List<long>() : segmentDimensionIds,
                                IsCompliant = diagnosticMode ? DiagnosticComplianceText : complianceStatus,
                                TargetExit = chosenExit.Label,
                                TargetExitDoorId = chosenExit.DoorId,
                                NearestExitAutoSelected = exitTargets.Count > 1,
                                CandidateExits = candidateExitSummaries,
                                Diagnostics = roomDiag
                            });
                        }
                    }

                    // deviation from source (2026-12-09 live-test fix): a diagnostic run NEVER persists anything - the whole
                    // TransactionGroup is rolled back (paths, tags, dimensions, parameters, schedule, shared parameters).
                    // deviation from source (2026-12-08 live-test fix): total failure must not change the model.
                    if (diagnosticMode)
                    {
                        tg.RollBack();
                        rolledBack = true;
                        rollbackReason = "diagnosticMode";
                    }
                    else if (compliantCount + nonCompliantCount == 0)
                    {
                        // 全部房間失敗：不重建明細表，整組 TransactionGroup 回復（共用參數、刪除的舊元素、臨時阻斷牆一併還原）
                        tg.RollBack();
                        rolledBack = true;
                        rollbackReason = "allRoomsFailed";
                    }
                    else
                    {
                        // 移除尋路期間建立的非目標外門臨時阻斷牆，確保原建築模型不留任何臨時幾何
                        if (tempBarrierWallIds.Count > 0)
                        {
                            using (Transaction cleanupTrans = new Transaction(doc, "移除臨時外門阻斷牆"))
                            {
                                cleanupTrans.Start();
                                var fOpts = cleanupTrans.GetFailureHandlingOptions();
                                fOpts.SetFailuresPreprocessor(new SilentFailuresPreprocessor());
                                fOpts.SetClearAfterRollback(true);
                                fOpts.SetForcedModalHandling(false);
                                cleanupTrans.SetFailureHandlingOptions(fOpts);

                                foreach (ElementId wid in tempBarrierWallIds)
                                {
                                    try
                                    {
                                        if (doc.GetElement(wid) != null)
                                        {
                                            doc.Delete(wid);
                                            barrierDiag.TempWallsRemoved++;
                                        }
                                    }
                                    catch
                                    {
                                        // 忽略單一臨時牆刪除失敗
                                    }
                                }
                                cleanupTrans.Commit();
                            }
                        }

                        // 隨距離檢討自動於 Revit 專案中建立或更新「避難步行距離檢討表」明細表（ViewSchedule），但不直接排版到圖紙上
                        using (Transaction schedTrans = new Transaction(doc, "建立或更新避難步行距離檢討明細表"))
                        {
                            schedTrans.Start();
                            ViewSchedule egressSchedule = EgressSheetNoteService.EnsureOrUpdateEgressSchedule(
                                doc,
                                out resolvedScheduleFields,
                                removeSheetInstances: true,
                                rebuildInfo: out EgressScheduleRebuildInfo rebuildInfo);
                            resolvedScheduleId = egressSchedule.Id.GetIdValue();
                            resolvedScheduleName = egressSchedule.Name;
                            scheduleFilterDescription = rebuildInfo.FilterDescription;
                            scheduleRebuildInfo = rebuildInfo;
                            schedTrans.Commit();
                        }

                        tg.Assimilate();
                    }
                }
                catch
                {
                    if (tg.HasStarted() && !tg.HasEnded())
                    {
                        try { tg.RollBack(); } catch { /* 已無作用中交易 */ }
                    }
                    throw;
                }
            }

            // View diagnostics
            ElementId? templateId = primaryViewPlan != null && primaryViewPlan.ViewTemplateId != ElementId.InvalidElementId
                ? primaryViewPlan.ViewTemplateId
                : null;
            var viewDiag = new
            {
                ViewId = primaryViewPlan?.Id.GetIdValue(),
                ViewName = primaryViewPlan?.Name,
                PhaseName = primaryPhaseName,
                PhaseSource = primaryPhaseSource,
                CropActive = primaryViewPlan?.CropBoxActive,
                TemplateId = templateId?.GetIdValue(),
                LevelName = primaryViewPlan?.GenLevel?.Name,
                ResolvedBy = primaryViewBranch // active | firstMatchOnLevel | none
            };

            Logger.Info($"[EgressAudit] run rooms={roomIds.Count} ok={compliantCount + nonCompliantCount} failed={failedCount} " +
                $"rolledBack={rolledBack} phase={primaryPhaseName ?? "-"} exits={exitTargets.Count} " +
                $"doorsScanned={barrierDiag.DoorsScanned} extDoors={barrierDiag.DoorsClassifiedExterior} " +
                $"barrierGroups={barrierDiag.BarrierGroupsBuilt} walls={barrierDiag.WallsCreated} wallFailures={barrierDiag.WallCreateFailures.Count} " +
                $"prep={prepTransactionStatus} diagnosticMode={diagnosticMode}");

            // deviation from source (2026-12-09 live-test fix): report previous results / removed paths honestly
            // (a rolled-back run removed and cleared nothing)
            Func<IEnumerable<Room>, List<object>> roomRefs = rooms => rooms
                .Select(r => (object)new { RoomId = r.Id.GetIdValue(), RoomNumber = r.Number, RoomName = r.Name })
                .ToList();
            bool clearedApplied = doClear && !rolledBack;
            List<object> clearedPreviousResults = clearedApplied ? roomRefs(previousOutside) : new List<object>();
            List<object> roomsWithPreviousResults = clearedApplied ? new List<object>() : roomRefs(previousOutside);
            List<object> removedPathsReport = rolledBack
                ? new List<object>()
                : removedPreviousPaths.Select(x => (object)new { ViewId = x.ViewId, ViewName = x.ViewName, Count = x.Count, TagCount = x.TagCount }).ToList();
            Func<List<RemovedPathsInView>, List<object>> viewReport = l => l
                .Select(x => (object)new { ViewId = x.ViewId, ViewName = x.ViewName, Count = x.Count, TagCount = x.TagCount }).ToList();
            List<object> removedUnmarkedReport = rolledBack ? new List<object>() : viewReport(removedUnmarkedInAudit);
            List<object>? unmarkedWouldHaveRemoved = rolledBack && removedUnmarkedInAudit.Count > 0 ? viewReport(removedUnmarkedInAudit) : null;
            List<object>? wouldHaveRemoved = rolledBack && removedPreviousPaths.Count > 0
                ? removedPreviousPaths.Select(x => (object)new { ViewId = x.ViewId, ViewName = x.ViewName, Count = x.Count, TagCount = x.TagCount }).ToList()
                : null;

            string? rollbackNote = null;
            if (rolledBack && rollbackReason == "diagnosticMode")
                rollbackNote = "診斷模式（interiorCheck=off 或 createBarriers=false）的執行一律回復整組 TransactionGroup：路徑、標籤、尺寸標註、房間參數、明細表與共用參數都不會留在模型中，因此不回傳這些元素的 ElementId。診斷執行永不修改模型。";
            else if (rolledBack)
                rollbackNote = "全部房間檢核失敗，已回復整組 TransactionGroup：模型未被修改（共用參數、舊路徑／標註、明細表皆維持原狀，未建立任何新元素）。請依各房間 ErrorCode 與 Diagnostics 排除原因後再執行。";

            return new
            {
                TotalRooms = roomIds.Count,
                CompliantCount = compliantCount,
                NonCompliantCount = nonCompliantCount,
                FailedCount = failedCount,
                MeasuredInDiagnosticMode = diagnosticMode ? diagnosticMeasuredCount : (int?)null,
                RolledBack = rolledBack,
                RollbackNote = rollbackNote,
                DiagnosticMode = diagnosticMode,
                DiagnosticModeNote = diagnosticMode
                    ? "此次使用了診斷開關（interiorCheck=off 或 createBarriers=false），結果不是有效的法規檢核，不得作為合格判定或送審依據；整組操作已回復，模型未被修改（診斷執行永不修改模型）。各房間 IsCompliant 以「" + DiagnosticComplianceText + "」取代，僅保留實測距離。"
                    : null,
                MaxAllowedMeters = maxAllowedMeters,
                MaxAllowedDisplay = FormatProjectLength(doc, maxAllowedFeet),
                ProjectLengthUnit = DescribeProjectLengthUnit(doc),
                UnitsNote = "「…Meters」欄位一律為公尺；「…Display」欄位與明細表「避難步行距離檢討表」使用專案長度單位（ProjectLengthUnit），兩者為同一數值的不同表示。",
                OccupancyCategory = resolvedOccupancyCategory,
                LevelName = resolvedLevelName,
                LevelElevationMeters = resolvedLevelElevationMeters,
                ViewId = resolvedViewId,
                ViewName = resolvedViewName,
                ScheduleId = rolledBack ? (long?)null : resolvedScheduleId,
                ScheduleName = resolvedScheduleName,
                ScheduleFields = resolvedScheduleFields,
                ScheduleFilter = rolledBack ? "（未重建明細表）" : scheduleFilterDescription,
                ScheduleRebuild = scheduleRebuildInfo,
                SchedulePlacedOnSheet = false,
                ClearPreviousResults = clearPreviousResults,
                ClearedPreviousResults = clearedPreviousResults,
                ClearedNumericParamsZeroFallbackCount = clearedApplied ? clearZeroFallbackCount : 0,
                RoomsWithPreviousResults = roomsWithPreviousResults,
                PreviousResultsNote = roomsWithPreviousResults.Count > 0
                    ? "上列房間不在本次 roomIds 內，仍帶有先前執行寫入的檢核結果；明細表會混合不同次執行的結果。需要時以 clearPreviousResults=true 清除。"
                    : null,
                RemovedPreviousPaths = removedPathsReport,
                RemovedPreviousPathsNote = wouldHaveRemoved != null
                    ? "本次已回復，舊路徑實際未刪除；若未回復將會移除的路徑記於 PathsThatWouldHaveBeenRemoved。"
                    : null,
                PathsThatWouldHaveBeenRemoved = wouldHaveRemoved,
                RemovedPreviousPathsScopeNote = "只刪除由本工具建立並標記的 PathOfTravel（標記含房間 ID）；未標記的路徑（含使用者手繪、範例模型原有、舊版工具建立者）在任何樓層、任何視圖都不會被刪除，除非 removeUnmarkedPathsInAuditView=true（且僅限檢核視圖）。",
                RemovedUnmarkedPathsInAuditView = removedUnmarkedReport,
                UnmarkedPathsThatWouldHaveBeenRemovedInAuditView = unmarkedWouldHaveRemoved,
                UnmarkedPathsLeftInAuditView = rolledBack ? 0 : unmarkedLeftInAudit,
                UnmarkedPathsLeftNote = !rolledBack && unmarkedLeftInAudit > 0
                    ? "檢核視圖中有未標記、起點位於目標房間的 PathOfTravel 未被刪除（可能是舊版工具建立或手繪），畫面上可能看到重複路徑；確認可刪除時以 removeUnmarkedPathsInAuditView=true 重跑。"
                    : null,
                PathMarkerStorage = markerStorageCounts,
                ExitDoors = exitTargets.Select(t => new
                {
                    DoorId = t.DoorId,
                    Label = t.Label,
                    AssignedRoomCount = assignedRoomCounts.TryGetValue(t.DoorId, out int cnt) ? cnt : 0
                }).ToList(),
                MultiExitNearestSelection = exitTargets.Count > 1,
                Diagnostics = new
                {
                    View = viewDiag,
                    ExitDoorChecks = exitDoorChecks,
                    ExitTargets = exitTargetDiags,
                    Barriers = barrierDiag,
                    PrepTransactionStatus = prepTransactionStatus
                },
                Results = roomResults
            };
        }

        /// <summary>
        /// 取得房間外圈邊界頂點，並向房間中心（或 8 方位放射搭配 room.IsPointInRoom）內縮指定距離。
        /// deviation from source (2026-12-08 live-test fix): in-room tests now use planElevation + 2 ft (the same
        /// elevation offset the rest of the class uses) instead of the boundary curve's Z, and fill a diagnostics object.
        /// </summary>
        private static List<XYZ> GetInsetRoomBoundaryVertices(Room room, double insetFeet, double planElevation, StartPointDiag diag)
        {
            var result = new List<XYZ>();
            double testZ = planElevation + 2.0;
            var boundaryOptions = new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish
            };

            IList<IList<BoundarySegment>>? loops = room.GetBoundarySegments(boundaryOptions);
            if (loops == null || loops.Count == 0)
            {
                if (room.Location is LocationPoint lp && room.IsPointInRoom(new XYZ(lp.Point.X, lp.Point.Y, testZ)))
                {
                    result.Add(new XYZ(lp.Point.X, lp.Point.Y, planElevation));
                    diag.Source = "locationPointFallback";
                }
                return result;
            }

            // 取周長最長的迴圈作為房間外圈邊界
            IList<BoundarySegment> outerLoop = loops
                .OrderByDescending(loop => loop.Sum(seg => seg.GetCurve()?.Length ?? 0.0))
                .First();

            var rawVertices = new List<XYZ>();
            foreach (BoundarySegment seg in outerLoop)
            {
                Curve? curve = seg.GetCurve();
                if (curve == null)
                    continue;

                XYZ pt = curve.GetEndPoint(0);
                if (rawVertices.Count == 0 || rawVertices.Last().DistanceTo(pt) > 1e-3)
                {
                    rawVertices.Add(pt);
                }
            }

            diag.BoundaryVertexCount = rawVertices.Count;
            if (rawVertices.Count == 0)
                return result;

            // 計算房間中心點（以頂點幾何中心為主，若需要也可參考 LocationPoint）
            double avgX = rawVertices.Average(v => v.X);
            double avgY = rawVertices.Average(v => v.Y);
            XYZ roomCenter = new XYZ(avgX, avgY, testZ);

            foreach (XYZ vertex in rawVertices)
            {
                XYZ? validInsetPoint = null;

                // 策略 A：直接往房間中心方向內縮 0.3m
                XYZ toCenter = new XYZ(roomCenter.X - vertex.X, roomCenter.Y - vertex.Y, 0);
                if (toCenter.GetLength() > 1e-6)
                {
                    XYZ dirToCenter = toCenter.Normalize();
                    XYZ candidate = new XYZ(
                        vertex.X + dirToCenter.X * insetFeet,
                        vertex.Y + dirToCenter.Y * insetFeet,
                        testZ);

                    if (room.IsPointInRoom(candidate))
                    {
                        validInsetPoint = new XYZ(candidate.X, candidate.Y, planElevation);
                    }
                }

                // 策略 B：若往中心內縮點不在房間內（例如 L 型或凹多邊形房間），改用 8 方位放射搭配 room.IsPointInRoom
                if (validInsetPoint == null)
                {
                    XYZ preferredDir = toCenter.GetLength() > 1e-6 ? toCenter.Normalize() : XYZ.BasisX;
                    foreach (XYZ dir in EightDirections.OrderByDescending(d => d.DotProduct(preferredDir)))
                    {
                        XYZ candidate = new XYZ(
                            vertex.X + dir.X * insetFeet,
                            vertex.Y + dir.Y * insetFeet,
                            testZ);

                        if (room.IsPointInRoom(candidate))
                        {
                            validInsetPoint = new XYZ(candidate.X, candidate.Y, planElevation);
                            break;
                        }
                    }
                }

                if (validInsetPoint == null)
                {
                    diag.VerticesRejectedByInRoomTest++;
                }
                else if (!result.Any(existing => existing.DistanceTo(validInsetPoint) < 1e-2))
                {
                    result.Add(validInsetPoint);
                }
            }

            // 保底：若所有頂點內縮後皆不在房間內，使用房間 LocationPoint
            if (result.Count == 0 && room.Location is LocationPoint locPt)
            {
                result.Add(new XYZ(locPt.Point.X, locPt.Point.Y, planElevation));
                diag.Source = "locationPointFallback";
            }

            return result;
        }

        /// <summary>
        /// deviation from source (2026-12-08 live-test fix): the fallback that returned the active plan view on a
        /// DIFFERENT level is removed (returns null instead); the branch taken is reported.
        /// </summary>
        private static ViewPlan? ResolveFloorPlanForRoom(Document doc, Room room, out string branch)
        {
            if (doc.ActiveView is ViewPlan activePlan &&
                !activePlan.IsTemplate &&
                activePlan.ViewType == ViewType.FloorPlan &&
                activePlan.GenLevel != null &&
                activePlan.GenLevel.Id == room.LevelId)
            {
                branch = "active";
                return activePlan;
            }

            ViewPlan? matchingPlan = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(vp =>
                    !vp.IsTemplate &&
                    vp.ViewType == ViewType.FloorPlan &&
                    vp.GenLevel != null &&
                    vp.GenLevel.Id == room.LevelId);

            branch = matchingPlan != null ? "firstMatchOnLevel" : "none";
            return matchingPlan;
        }

        private static XYZ? GetElementCenterPoint(Element elem)
        {
            if (elem.Location is LocationPoint lp)
                return lp.Point;

            if (elem.Location is LocationCurve lc && lc.Curve != null)
                return lc.Curve.Evaluate(0.5, true);

            BoundingBoxXYZ? bbox = elem.get_BoundingBox(null);
            if (bbox != null)
                return (bbox.Min + bbox.Max) * 0.5;

            return null;
        }

        /// <summary>
        /// 步驟 1：取得出口門位於「室內空間側」的目標點，避免目標點落在門框外皮或室外側而導致尋路從建築外部接近。
        /// deviation from source (2026-12-08 live-test fix): phase-aware room lookups; when rooms exist on BOTH sides the
        /// point is offset into the route-side room (exitSideRoomIds > audited room > larger area) instead of returning
        /// the raw door centre (which lies inside the wall opening); the producing branch is reported.
        /// </summary>
        private static XYZ? GetInteriorDoorTargetPoint(
            Document doc,
            Element doorElem,
            double insetFeet,
            Phase? phase,
            ISet<long> auditedRoomIds,
            ISet<long> exitSideRoomIds,
            out string branch,
            out string? reason)
        {
            branch = "rawCenter";
            reason = null;

            XYZ? basePt = GetElementCenterPoint(doorElem);
            if (basePt == null)
                return null;

            double levelZ = basePt.Z;
            if (doorElem.LevelId != ElementId.InvalidElementId && doc.GetElement(doorElem.LevelId) is Level lvl)
            {
                levelZ = lvl.Elevation;
            }
            double testZ = levelZ + 2.0; // 抬升約 60cm 以確保落在 3D Room 體積內

            if (doorElem is FamilyInstance fi)
            {
                XYZ facing = new XYZ(fi.FacingOrientation.X, fi.FacingOrientation.Y, 0);
                if (facing.GetLength() > 1e-6)
                {
                    facing = facing.Normalize();
                    double[] testOffsets = new double[] { insetFeet, insetFeet * 1.5, insetFeet * 2.5 };

                    foreach (double offset in testOffsets)
                    {
                        XYZ plusTest = new XYZ(basePt.X + facing.X * offset, basePt.Y + facing.Y * offset, testZ);
                        XYZ minusTest = new XYZ(basePt.X - facing.X * offset, basePt.Y - facing.Y * offset, testZ);

                        Room? roomPlus = RoomAt(doc, plusTest, phase);
                        Room? roomMinus = RoomAt(doc, minusTest, phase);

                        if (roomPlus != null && roomMinus == null)
                        {
                            branch = "plusSide";
                            return new XYZ(plusTest.X, plusTest.Y, levelZ);
                        }
                        if (roomMinus != null && roomPlus == null)
                        {
                            branch = "minusSide";
                            return new XYZ(minusTest.X, minusTest.Y, levelZ);
                        }
                        if (roomPlus != null && roomMinus != null)
                        {
                            // 雙側皆為室內空間：不可回傳門中心（位於牆開口內）；改取「避難路徑側」房間內的偏移點
                            long idPlus = roomPlus.Id.GetIdValue();
                            long idMinus = roomMinus.Id.GetIdValue();
                            bool usePlus;

                            bool explicitPlus = exitSideRoomIds.Contains(idPlus);
                            bool explicitMinus = exitSideRoomIds.Contains(idMinus);
                            bool auditedPlus = auditedRoomIds.Contains(idPlus);
                            bool auditedMinus = auditedRoomIds.Contains(idMinus);

                            if (explicitPlus != explicitMinus)
                            {
                                usePlus = explicitPlus;
                                reason = $"exitSideRoomIds 指定路徑側房間 {(usePlus ? idPlus : idMinus)}（另一側 {(usePlus ? idMinus : idPlus)}）";
                            }
                            else if (auditedPlus != auditedMinus)
                            {
                                usePlus = auditedPlus;
                                reason = $"受檢房間側 {(usePlus ? idPlus : idMinus)}（另一側 {(usePlus ? idMinus : idPlus)} 不在 roomIds 內）";
                            }
                            else
                            {
                                usePlus = roomPlus.Area >= roomMinus.Area;
                                double areaPlus = UnitUtils.ConvertFromInternalUnits(roomPlus.Area, UnitTypeId.SquareMeters);
                                double areaMinus = UnitUtils.ConvertFromInternalUnits(roomMinus.Area, UnitTypeId.SquareMeters);
                                reason = $"面積較大者 {(usePlus ? idPlus : idMinus)}：{idPlus}={areaPlus:0.##} m2、{idMinus}={areaMinus:0.##} m2（無法判定時請以 exitSideRoomIds 指定）";
                            }

                            branch = "bothSidesRouteSide";
                            XYZ chosen = usePlus ? plusTest : minusTest;
                            return new XYZ(chosen.X, chosen.Y, levelZ);
                        }
                    }
                }

                // 備援：以 8 方位尋找位於 Room 內的點
                foreach (XYZ dir in EightDirections)
                {
                    XYZ cand = new XYZ(basePt.X + dir.X * insetFeet, basePt.Y + dir.Y * insetFeet, testZ);
                    if (RoomAt(doc, cand, phase) != null)
                    {
                        branch = "eightDirection";
                        return new XYZ(cand.X, cand.Y, levelZ);
                    }
                }
            }

            branch = "rawCenter";
            reason = "門兩側皆找不到 Room（階段 " + (phase?.Name ?? "未指定") + "），退回門中心點";
            return new XYZ(basePt.X, basePt.Y, levelZ);
        }

        /// <summary>
        /// 清理受檢房間先前留下的舊 PathOfTravel（及其標籤）與轉折線段標註輔助線，避免重複執行時殘留舊路徑。
        /// deviation from source (2026-12-09 live-test fix 2): ONLY paths carrying this tool's marker (see MarkEgressPath) whose marker
        /// room id is a target room are deleted, in ALL views. The earlier geometric "start point inside a target room" test is gone from
        /// the decision for marked/other-view paths: it used the target room's own level elevation instead of the path's, so stacked
        /// levels matched and pre-existing life-safety paths of the sample model were deleted. Unmarked paths are never deleted, except
        /// (opt-in removeUnmarkedInAuditView) unmarked paths owned by the audit view itself that start in a target room on the audit level.
        /// Dimension / tick proximity cleanup (audit view only) keys off the vertices of the paths actually being deleted.
        /// </summary>
        private static CleanupResult CleanupPreviousRoomAuditElements(
            Document doc,
            ViewPlan viewPlan,
            IList<Room> targetRooms,
            double planElevation,
            bool removeUnmarkedInAuditView)
        {
            var result = new CleanupResult();
            var removed = result.RemovedMarked;
            if (targetRooms == null || targetRooms.Count == 0)
                return result;

            var targetRoomIds = new HashSet<long>(targetRooms.Select(r => (long)r.Id.GetIdValue()));
            // unmarked-path geometric test (audit view only): rooms on the audit view's own level, tested at that level's elevation
            ElementId auditLevelId = viewPlan.GenLevel?.Id ?? ElementId.InvalidElementId;
            List<Room> auditLevelRooms = targetRooms.Where(r => r.LevelId == auditLevelId).ToList();
            double auditTestZ = planElevation + 2.0;

            var existingPaths = new FilteredElementCollector(doc)
                .OfClass(typeof(PathOfTravel))
                .Cast<PathOfTravel>()
                .ToList();

            if (existingPaths.Count == 0)
                return result;

            var endpointsToClean = new List<XYZ>();                       // audit view only, from paths actually being deleted
            var pathsToDelete = new List<(ElementId PathId, ElementId ViewId, bool Unmarked)>();

            foreach (PathOfTravel oldPath in existingPaths)
            {
                if (oldPath == null || !oldPath.IsValidObject)
                    continue;

                ElementId ownerViewId = oldPath.OwnerViewId;
                long? markerRoom = ReadEgressPathMarkerRoomId(oldPath);
                bool unmarked = markerRoom == null;

                if (!unmarked)
                {
                    if (!targetRoomIds.Contains(markerRoom!.Value))
                        continue;
                }
                else
                {
                    // unmarked: never touched unless opt-in AND owned by the audit view AND starting in a target room on its level
                    if (ownerViewId != viewPlan.Id)
                        continue;

                    XYZ ps = oldPath.PathStart;
                    bool startsInTarget = auditLevelRooms.Any(r =>
                    {
                        try { return r.IsPointInRoom(new XYZ(ps.X, ps.Y, auditTestZ)); }
                        catch { return false; }
                    });
                    if (!startsInTarget)
                        continue;

                    if (!removeUnmarkedInAuditView)
                    {
                        result.UnmarkedLeftInAuditView++;
                        continue;
                    }
                }

                if (ownerViewId == viewPlan.Id)
                {
                    IList<Curve>? curves = oldPath.GetCurves();
                    if (curves != null)
                    {
                        foreach (Curve c in curves)
                        {
                            if (c == null)
                                continue;
                            endpointsToClean.Add(new XYZ(c.GetEndPoint(0).X, c.GetEndPoint(0).Y, planElevation));
                            endpointsToClean.Add(new XYZ(c.GetEndPoint(1).X, c.GetEndPoint(1).Y, planElevation));
                        }
                    }
                }

                pathsToDelete.Add((oldPath.Id, ownerViewId, unmarked));
            }

            if (endpointsToClean.Count > 0)
            {
                // 先清理舊路徑上的 Dimension 尺寸標註（避免刪除 DetailCurve 時拋出尺寸參照遺失的 Modal 對話框）
                var existingDimensions = new FilteredElementCollector(doc, viewPlan.Id)
                    .OfClass(typeof(Dimension))
                    .Cast<Dimension>()
                    .ToList();

                foreach (Dimension dim in existingDimensions)
                {
                    try
                    {
                        if (dim.Curve != null)
                        {
                            XYZ mid = dim.Curve.Evaluate(0.5, true);
                            XYZ midPlanar = new XYZ(mid.X, mid.Y, planElevation);
                            if (endpointsToClean.Any(ep => ep.DistanceTo(midPlanar) < 2.0))
                            {
                                doc.Delete(dim.Id);
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                var detailCurves = new FilteredElementCollector(doc, viewPlan.Id)
                    .OfClass(typeof(CurveElement))
                    .OfCategory(BuiltInCategory.OST_Lines)
                    .Cast<CurveElement>()
                    .ToList();

                foreach (CurveElement ce in detailCurves)
                {
                    try
                    {
                        Curve? gc = ce.GeometryCurve;
                        if (gc == null)
                            continue;

                        // 僅清理長度約 0.5 ft (tickHalfLen * 2) 且中點位於舊路徑轉折端點處的隱形標註參考短線
                        if (Math.Abs(gc.Length - 0.5) < 0.08)
                        {
                            XYZ mid = gc.Evaluate(0.5, true);
                            XYZ midPlanar = new XYZ(mid.X, mid.Y, planElevation);
                            if (endpointsToClean.Any(ep => ep.DistanceTo(midPlanar) < 0.15))
                            {
                                doc.Delete(ce.Id);
                            }
                        }
                    }
                    catch
                    {
                        // 忽略單一輔助線清理失敗
                    }
                }
            }

            // 各視圖：先刪除掛在待刪路徑上的標籤，再刪除路徑本身
            foreach (var viewGroup in pathsToDelete.GroupBy(x => new { V = (long)x.ViewId.GetIdValue(), x.Unmarked }))
            {
                ElementId viewId = viewGroup.First().ViewId;
                var pathIdSet = new HashSet<long>(viewGroup.Select(x => (long)x.PathId.GetIdValue()));
                int deletedPaths = 0;
                int deletedTags = 0;

                if (viewId != ElementId.InvalidElementId)
                {
                    try
                    {
                        var tags = new FilteredElementCollector(doc, viewId)
                            .OfClass(typeof(IndependentTag))
                            .Cast<IndependentTag>()
                            .ToList();
                        foreach (IndependentTag tag in tags)
                        {
                            try
                            {
                                bool attached = tag.GetTaggedLocalElementIds().Any(id => pathIdSet.Contains(id.GetIdValue()));
                                if (attached && doc.GetElement(tag.Id) != null)
                                {
                                    doc.Delete(tag.Id);
                                    deletedTags++;
                                }
                            }
                            catch
                            {
                                // 忽略單一標籤刪除失敗（路徑刪除時 Revit 通常也會一併移除其標籤）
                            }
                        }
                    }
                    catch
                    {
                        // 標籤蒐集失敗不阻擋路徑清理
                    }
                }

                foreach (var item in viewGroup)
                {
                    try
                    {
                        if (doc.GetElement(item.PathId) != null)
                        {
                            doc.Delete(item.PathId);
                            deletedPaths++;
                        }
                    }
                    catch
                    {
                        // 忽略單一舊路徑刪除失敗
                    }
                }

                if (deletedPaths > 0)
                {
                    (viewGroup.Key.Unmarked ? result.RemovedUnmarkedInAuditView : removed).Add(new RemovedPathsInView
                    {
                        ViewId = viewId == ElementId.InvalidElementId ? (long?)null : viewId.GetIdValue(),
                        ViewName = viewId == ElementId.InvalidElementId ? null : doc.GetElement(viewId)?.Name,
                        Count = deletedPaths,
                        TagCount = deletedTags
                    });
                }
            }

            return result;
        }

        /// <summary>
        /// 步驟 2：識別樓層中所有「非目標出口之建築外門」，並於其室外側建立臨時 U 型阻斷牆，強制 PathOfTravel 只能走室內走廊與內門。
        /// deviation from source (2026-12-08 live-test fix): phase-aware room lookups; thinnest Basic WallType; walls are set
        /// non-room-bounding; only doors hosted on the audit view's level are processed; a door with no Room on either side is
        /// skipped (counted) instead of walled; Wall.Create failures are collected instead of swallowed.
        /// </summary>
        private static List<ElementId> CreateTemporaryExteriorDoorBarriers(
            Document doc,
            ViewPlan viewPlan,
            HashSet<long> targetExitDoorIds,
            double planElevation,
            Phase? phase,
            bool createWalls,
            BarrierDiag diag,
            out List<XYZ> validInteriorAndTargetDoorCenters)
        {
            var barrierWallIds = new List<ElementId>();
            validInteriorAndTargetDoorCenters = new List<XYZ>();

            ElementId levelId = viewPlan.GenLevel?.Id ?? ElementId.InvalidElementId;
            if (levelId == ElementId.InvalidElementId)
                return barrierWallIds;

            WallType? basicWallType = new FilteredElementCollector(doc)
                .OfClass(typeof(WallType))
                .Cast<WallType>()
                .Where(wt => wt.Kind == WallKind.Basic)
                .OrderBy(wt => wt.Width)
                .FirstOrDefault();

            if (basicWallType != null)
            {
                diag.WallTypeName = basicWallType.Name;
                diag.WallTypeWidthMm = Mm(basicWallType.Width);
            }
            else if (createWalls)
            {
                diag.WallCreateFailures.Add("找不到 Basic 牆類型，無法建立臨時阻斷牆");
                createWalls = false;
            }

            double testZ = planElevation + 2.0;

            var doors = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Doors)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .ToList();

            foreach (FamilyInstance door in doors)
            {
                if (door == null || !door.IsValidObject)
                    continue;

                diag.DoorsScanned++;

                // 只處理宿主在檢核視圖樓層的門（已移除「距其他樓層 6 ft 內」的規則）
                if (door.LevelId != levelId)
                {
                    diag.DoorsSkippedOtherLevel++;
                    continue;
                }

                XYZ? doorPt = GetElementCenterPoint(door);
                if (doorPt == null)
                    continue;

                long doorId = door.Id.GetIdValue();
                XYZ centerOnPlan = new XYZ(doorPt.X, doorPt.Y, planElevation);

                XYZ facing = new XYZ(door.FacingOrientation.X, door.FacingOrientation.Y, 0);
                facing = facing.GetLength() > 1e-6 ? facing.Normalize() : XYZ.BasisY;

                XYZ hand = new XYZ(door.HandOrientation.X, door.HandOrientation.Y, 0);
                hand = hand.GetLength() > 1e-6 ? hand.Normalize() : new XYZ(-facing.Y, facing.X, 0);

                // 檢查門前後兩側（約 0.6m 與 1.05m 處）是否皆有 Room
                XYZ plusNear = new XYZ(centerOnPlan.X + facing.X * 2.0, centerOnPlan.Y + facing.Y * 2.0, testZ);
                XYZ plusFar = new XYZ(centerOnPlan.X + facing.X * 3.5, centerOnPlan.Y + facing.Y * 3.5, testZ);
                XYZ minusNear = new XYZ(centerOnPlan.X - facing.X * 2.0, centerOnPlan.Y - facing.Y * 2.0, testZ);
                XYZ minusFar = new XYZ(centerOnPlan.X - facing.X * 3.5, centerOnPlan.Y - facing.Y * 3.5, testZ);

                bool hasRoomPlus = RoomAt(doc, plusNear, phase) != null || RoomAt(doc, plusFar, phase) != null;
                bool hasRoomMinus = RoomAt(doc, minusNear, phase) != null || RoomAt(doc, minusFar, phase) != null;

                bool isTargetExit = targetExitDoorIds.Contains(doorId);

                // 兩側都沒有 Room：無從判斷室外側，不建牆（目標出口門仍保留通行）
                if (!hasRoomPlus && !hasRoomMinus)
                {
                    if (isTargetExit)
                        validInteriorAndTargetDoorCenters.Add(centerOnPlan);
                    else
                        diag.DoorsSkippedNoRoomEitherSide++;
                    continue;
                }

                bool isExteriorDoor = !hasRoomPlus || !hasRoomMinus;
                if (isExteriorDoor)
                    diag.DoorsClassifiedExterior++;

                BoundingBoxXYZ? doorBbox = door.get_BoundingBox(null);
                double bboxSpan = doorBbox != null
                    ? Math.Max(Math.Abs(doorBbox.Max.X - doorBbox.Min.X), Math.Abs(doorBbox.Max.Y - doorBbox.Min.Y))
                    : 6.0;
                double dynamicHalfWidth = Math.Max(4.5, bboxSpan * 0.5 + 1.5);

                if (isTargetExit)
                {
                    // 目標逃生出口門：允許通行，但若是外門，則於其「室外側」外推處加上 U 型防堵罩，防止路徑從建築物外部繞入此出口門
                    validInteriorAndTargetDoorCenters.Add(centerOnPlan);

                    if (createWalls && isExteriorDoor && (hasRoomPlus ^ hasRoomMinus))
                    {
                        XYZ extDir = !hasRoomPlus ? facing : -facing;
                        CreateExteriorDoorUCapBarrier(
                            doc,
                            basicWallType!.Id,
                            levelId,
                            centerOnPlan,
                            hand,
                            extDir,
                            dynamicHalfWidth,
                            1.8, // 往室外側外推 1.8 ft (~55cm)
                            barrierWallIds,
                            doorId,
                            diag);
                    }
                    continue;
                }

                if (!isExteriorDoor)
                {
                    // 兩側皆為室內空間的室內門：正常保留通行並記錄門中心點
                    validInteriorAndTargetDoorCenters.Add(centerOnPlan);
                    continue;
                }

                if (!createWalls)
                    continue;

                // 非目標之建築外門：於門扇開口處與室外側建立臨時阻斷牆，封鎖穿出建築物外部的捷徑
                XYZ exteriorDir = !hasRoomPlus ? facing : (!hasRoomMinus ? -facing : facing);
                CreateExteriorDoorUCapBarrier(
                    doc,
                    basicWallType!.Id,
                    levelId,
                    centerOnPlan,
                    hand,
                    exteriorDir,
                    dynamicHalfWidth,
                    1.0, // 往室外側外推 1.0 ft (~30cm)
                    barrierWallIds,
                    doorId,
                    diag);
            }

            return barrierWallIds;
        }

        private static void CreateExteriorDoorUCapBarrier(
            Document doc,
            ElementId wallTypeId,
            ElementId levelId,
            XYZ doorCenter,
            XYZ handDir,
            XYZ extDir,
            double halfWidthFeet,
            double extDepthFeet,
            List<ElementId> createdWallIds,
            long doorId,
            BarrierDiag diag)
        {
            // 側翼起點位於門外側 0.2 ft (~6cm)，完全不碰觸或嵌入原外牆／帷幕牆
            XYZ pLeftWall = doorCenter - handDir * halfWidthFeet + extDir * 0.2;
            XYZ pLeftExt = doorCenter - handDir * halfWidthFeet + extDir * extDepthFeet;
            XYZ pRightWall = doorCenter + handDir * halfWidthFeet + extDir * 0.2;
            XYZ pRightExt = doorCenter + handDir * halfWidthFeet + extDir * extDepthFeet;

            diag.BarrierGroupsBuilt++;

            var endpoints = new (XYZ A, XYZ B)[]
            {
                (pLeftExt, pRightExt),
                (pLeftWall, pLeftExt),
                (pRightWall, pRightExt)
            };

            foreach (var seg in endpoints)
            {
                try
                {
                    if (seg.A.DistanceTo(seg.B) <= 0.1)
                        continue;

                    Line line = Line.CreateBound(seg.A, seg.B);
                    Wall w = Wall.Create(doc, line, wallTypeId, levelId, 10.0, 0.0, false, false);
                    if (w != null)
                    {
                        WallUtils.DisallowWallJoinAtEnd(w, 0);
                        WallUtils.DisallowWallJoinAtEnd(w, 1);

                        // deviation from source (2026-12-08 live-test fix): temporary walls must not bound Rooms
                        try
                        {
                            Parameter? bounding = w.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
                            if (bounding != null && !bounding.IsReadOnly)
                                bounding.Set(0);
                        }
                        catch (Exception rbEx)
                        {
                            if (diag.WallCreateFailures.Count < 50)
                                diag.WallCreateFailures.Add($"door={doorId}: 無法關閉 Room Bounding：{rbEx.Message}");
                        }

                        createdWallIds.Add(w.Id);
                        diag.WallsCreated++;
                    }
                }
                catch (Exception ex)
                {
                    if (diag.WallCreateFailures.Count < 50)
                        diag.WallCreateFailures.Add($"door={doorId}: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// 步驟 3：檢核 PathOfTravel 的所有轉折線段是否全程位於建築物室內空間（Room 涵蓋範圍或室內門過渡區）。
        /// deviation from source (2026-12-08 live-test fix): phase-aware; returns the first failing sample for diagnostics.
        /// </summary>
        private static bool IsPathStrictlyInterior(
            Document doc,
            PathOfTravel path,
            double planElevation,
            IList<XYZ> validDoorCenters,
            Phase? phase,
            out InteriorRejection? rejection)
        {
            rejection = null;
            IList<Curve>? curves = path.GetCurves();
            if (curves == null || curves.Count == 0)
            {
                rejection = new InteriorRejection { CurveIndex = -1, Note = "路徑沒有任何線段" };
                return false;
            }

            double testZ = planElevation + 2.0;
            double sampleStepFeet = 1.5; // 每隔約 45cm 取樣檢查一次

            for (int ci = 0; ci < curves.Count; ci++)
            {
                Curve curve = curves[ci];
                if (curve == null || curve.Length <= 1e-4)
                    continue;

                double len = curve.Length;
                int steps = Math.Max(2, (int)Math.Ceiling(len / sampleStepFeet));

                for (int i = 0; i <= steps; i++)
                {
                    double param = (double)i / steps;
                    XYZ pt = curve.Evaluate(param, true);
                    if (!IsPointInAnyRoomOrDoorThreshold(doc, pt, testZ, validDoorCenters, phase))
                    {
                        double? nearest = null;
                        if (validDoorCenters != null)
                        {
                            foreach (XYZ c in validDoorCenters)
                            {
                                double d = Math.Sqrt(Math.Pow(pt.X - c.X, 2) + Math.Pow(pt.Y - c.Y, 2));
                                if (nearest == null || d < nearest.Value)
                                    nearest = d;
                            }
                        }

                        rejection = new InteriorRejection
                        {
                            CurveIndex = ci,
                            SampleXmm = Mm(pt.X),
                            SampleYmm = Mm(pt.Y),
                            DistanceToNearestAllowedDoorCenterMm = nearest.HasValue ? Mm(nearest.Value) : (double?)null,
                            RoomFoundAtSample = RoomAt(doc, new XYZ(pt.X, pt.Y, testZ), phase) != null
                        };
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool IsPointInAnyRoomOrDoorThreshold(
            Document doc,
            XYZ pt,
            double testZ,
            IList<XYZ> validDoorCenters,
            Phase? phase)
        {
            XYZ testPt = new XYZ(pt.X, pt.Y, testZ);
            if (RoomAt(doc, testPt, phase) != null)
                return true;

            // 若取樣點剛好落在室內門框或隔間牆厚度過渡區（約 35cm = 1.15 ft 內），檢查其四向微幅偏移是否位於 Room 內
            double probeOffset = 1.15;
            foreach (XYZ dir in EightDirections)
            {
                XYZ probe = new XYZ(pt.X + dir.X * probeOffset, pt.Y + dir.Y * probeOffset, testZ);
                if (RoomAt(doc, probe, phase) != null)
                {
                    // 確認反方向或鄰近點也在室內（或是位於有效門中心點 3.0 ft 內），避免將外牆外側 35cm 誤判為室內
                    XYZ oppositeProbe = new XYZ(pt.X - dir.X * probeOffset, pt.Y - dir.Y * probeOffset, testZ);
                    if (RoomAt(doc, oppositeProbe, phase) != null)
                        return true;
                }
            }

            // 檢查是否位於有效室內門或目標出口門中心 3.0 ft (~0.9m) 門檻過渡範圍內
            if (validDoorCenters != null)
            {
                foreach (XYZ doorCenter in validDoorCenters)
                {
                    double dist2D = Math.Sqrt(
                        Math.Pow(pt.X - doorCenter.X, 2) +
                        Math.Pow(pt.Y - doorCenter.Y, 2));
                    if (dist2D <= 3.0)
                        return true;
                }
            }

            return false;
        }

        private static double GetPathOfTravelLengthFeet(PathOfTravel path)
        {
            IList<Curve>? curves = path.GetCurves();
            if (curves != null && curves.Count > 0)
            {
                double curveLengthSum = curves.Sum(c => c?.Length ?? 0.0);
                if (curveLengthSum > 1e-6)
                    return curveLengthSum;
            }

            Parameter? lengthParam = path.LookupParameter("Length") ?? path.LookupParameter("長度");
            if (lengthParam != null && lengthParam.HasValue && lengthParam.StorageType == StorageType.Double)
            {
                return lengthParam.AsDouble();
            }

            return 0.0;
        }

        private static int FindClosestPointIndex(XYZ target, IList<XYZ> points)
        {
            int bestIndex = 0;
            double minDist = double.MaxValue;

            for (int i = 0; i < points.Count; i++)
            {
                double d = Math.Sqrt(
                    Math.Pow(target.X - points[i].X, 2) +
                    Math.Pow(target.Y - points[i].Y, 2));
                if (d < minDist)
                {
                    minDist = d;
                    bestIndex = i;
                }
            }

            return bestIndex;
        }

        private static void SetRoomParameter(Room room, Guid paramGuid, double value)
        {
            Parameter? param = room.get_Parameter(paramGuid);
            if (param != null && !param.IsReadOnly)
            {
                param.Set(value);
            }
        }

        private static void SetRoomParameter(Room room, Guid paramGuid, string value)
        {
            Parameter? param = room.get_Parameter(paramGuid);
            if (param != null && !param.IsReadOnly)
            {
                param.Set(value ?? string.Empty);
            }
        }

        private static ElementId FindDashLinePatternId(Document doc)
        {
            LinePatternElement? dashPattern = new FilteredElementCollector(doc)
                .OfClass(typeof(LinePatternElement))
                .Cast<LinePatternElement>()
                .FirstOrDefault(lp =>
                    lp.Name.Equals("Dash", StringComparison.OrdinalIgnoreCase) ||
                    lp.Name.IndexOf("Dash", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    lp.Name.Contains("虛線"));

            return dashPattern?.Id ?? ElementId.InvalidElementId;
        }

        private static ElementId? TryCreatePathMidpointTag(Document doc, ViewPlan viewPlan, PathOfTravel path)
        {
            try
            {
                XYZ midPoint = GetPathMidpoint(path);
                IndependentTag? tag = IndependentTag.Create(
                    doc,
                    viewPlan.Id,
                    new Reference(path),
                    false,
                    TagMode.TM_ADDBY_CATEGORY,
                    TagOrientation.Horizontal,
                    midPoint);

                return tag?.Id;
            }
            catch
            {
                // 若專案尚未載入移動路徑標籤族群，忽略標籤建立失敗，不中斷整體檢核流程
                return null;
            }
        }

        private static XYZ GetPathMidpoint(PathOfTravel path)
        {
            IList<Curve>? curves = path.GetCurves();
            if (curves == null || curves.Count == 0)
            {
                return (path.PathStart + path.PathEnd) * 0.5;
            }

            double totalLength = curves.Sum(c => c.Length);
            double halfLength = totalLength * 0.5;
            double accumulated = 0.0;

            foreach (Curve curve in curves)
            {
                if (accumulated + curve.Length >= halfLength && curve.Length > 1e-6)
                {
                    double normalizedParam = (halfLength - accumulated) / curve.Length;
                    normalizedParam = Math.Max(0.0, Math.Min(1.0, normalizedParam));
                    return curve.Evaluate(normalizedParam, true);
                }
                accumulated += curve.Length;
            }

            return curves[curves.Count / 2].Evaluate(0.5, true);
        }

        /// <summary>
        /// 針對逃生路徑的每個轉折線段提取長度，並對長度 >= minSegmentFeet (預設 10cm) 的線段建立 Revit 原生線性尺寸標註 (Dimension)。
        /// </summary>
        private static (List<double> SegmentLengthsMeters, List<long> SegmentDimensionIds, List<string> SegmentLengthsDisplay) CreatePathSegmentDimensions(
            Document doc,
            ViewPlan viewPlan,
            PathOfTravel path,
            double planElevation,
            double minSegmentFeet,
            bool dimensionSegments,
            bool isCompliant)
        {
            var segmentLengthsMeters = new List<double>();
            var segmentDimensionIds = new List<long>();
            var segmentLengthsDisplay = new List<string>(); // deviation from source (2026-12-09 live-test fix): project-unit strings

            IList<Curve>? curves = path.GetCurves();
            if (curves == null || curves.Count == 0)
            {
                return (segmentLengthsMeters, segmentDimensionIds, segmentLengthsDisplay);
            }

            GraphicsStyle? invisibleStyle = dimensionSegments ? TryFindInvisibleLineStyle(doc) : null;
            OverrideGraphicSettings dimOgs = new OverrideGraphicSettings();
            dimOgs.SetProjectionLineColor(isCompliant ? new Color(0, 170, 60) : new Color(220, 20, 20));

            double tickHalfLen = 0.25; // 垂直隱形參考短線半長（約 75mm）

            foreach (Curve curve in curves)
            {
                if (curve == null || curve.Length <= 1e-6)
                    continue;

                double segMeters = Math.Round(
                    UnitUtils.ConvertFromInternalUnits(curve.Length, UnitTypeId.Meters), 2);
                segmentLengthsMeters.Add(segMeters);
                segmentLengthsDisplay.Add(FormatProjectLength(doc, curve.Length));

                // 過濾小於 10cm (minSegmentFeet) 的微小轉折碎線段，或未啟用分段標註時跳過
                if (!dimensionSegments || curve.Length < minSegmentFeet)
                    continue;

                try
                {
                    XYZ p0 = curve.GetEndPoint(0);
                    XYZ p1 = curve.GetEndPoint(1);
                    XYZ start = new XYZ(p0.X, p0.Y, planElevation);
                    XYZ end = new XYZ(p1.X, p1.Y, planElevation);

                    double planarLength = start.DistanceTo(end);
                    if (planarLength < minSegmentFeet)
                        continue;

                    XYZ dir = (end - start).Normalize();
                    XYZ perp = new XYZ(-dir.Y, dir.X, 0);
                    if (perp.GetLength() <= 1e-6)
                    {
                        perp = XYZ.BasisY;
                    }
                    else
                    {
                        perp = perp.Normalize();
                    }

                    // 於轉折線段兩端建立垂直於線段方向的微短參考 DetailCurve（套用 <Invisible lines> 隱藏線樣式）
                    DetailCurve dc1 = doc.Create.NewDetailCurve(
                        viewPlan,
                        Line.CreateBound(start - perp * tickHalfLen, start + perp * tickHalfLen));
                    DetailCurve dc2 = doc.Create.NewDetailCurve(
                        viewPlan,
                        Line.CreateBound(end - perp * tickHalfLen, end + perp * tickHalfLen));

                    if (invisibleStyle != null)
                    {
                        try
                        {
                            dc1.LineStyle = invisibleStyle;
                            dc2.LineStyle = invisibleStyle;
                        }
                        catch
                        {
                            // 若線樣式套用失敗則忽略
                        }
                    }

                    ReferenceArray refArray = new ReferenceArray();
                    refArray.Append(dc1.GeometryCurve.Reference);
                    refArray.Append(dc2.GeometryCurve.Reference);

                    // 尺寸線直接建立於逃生路徑轉折線段上
                    Line dimLine = Line.CreateBound(start, end);
                    Dimension? dim = doc.Create.NewDimension(viewPlan, dimLine, refArray);
                    if (dim != null)
                    {
                        viewPlan.SetElementOverrides(dim.Id, dimOgs);
                        segmentDimensionIds.Add(dim.Id.GetIdValue());
                    }
                }
                catch
                {
                    // 單一線段標註失敗不中斷整體檢核與其餘線段標註
                }
            }

            return (segmentLengthsMeters, segmentDimensionIds, segmentLengthsDisplay);
        }

        private static GraphicsStyle? TryFindInvisibleLineStyle(Document doc)
        {
            try
            {
                Category? invisibleCat = Category.GetCategory(doc, BuiltInCategory.OST_InvisibleLines);
                GraphicsStyle? style = invisibleCat?.GetGraphicsStyle(GraphicsStyleType.Projection);
                if (style != null)
                    return style;

                Category? linesCat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                if (linesCat != null)
                {
                    foreach (Category subCat in linesCat.SubCategories)
                    {
                        string name = subCat.Name ?? string.Empty;
                        if (name.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("不可見", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("隱藏", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return subCat.GetGraphicsStyle(GraphicsStyleType.Projection);
                        }
                    }
                }
            }
            catch
            {
                // 忽略查詢例外
            }

            return null;
        }
    }
}
