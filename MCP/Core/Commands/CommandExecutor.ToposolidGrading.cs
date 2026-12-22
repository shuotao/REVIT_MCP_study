#if REVIT2024_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCP.Core.Grading;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        /// <summary>
        /// 將樓板底面投影套用至 Toposolid 設計副本，並計算挖填方。
        /// </summary>
        private object GradeToposolidToFloors(JObject parameters)
        {
            var stopwatch = Stopwatch.StartNew();
            var timeline = new GradingTimeline();
            var request = new GradingRequest
            {
                ToposolidId = parameters["toposolidId"]?.Value<long>() ?? 0,
                FloorIds = parameters["floorIds"]?.Values<long>().ToArray() ?? new long[0],
                Mode = parameters["mode"]?.Value<string>() ?? "footprint_only",
                TargetFace = parameters["targetFace"]?.Value<string>() ?? "bottom",
                // 預設自動設定階段：一般使用者的地形建立於「新建」階段，
                // 整地需要它成為既有地貌；除非明確傳入 false，工具自動調整。
                AllowPhaseSetup = parameters["allowPhaseSetup"]?.Value<bool>() ?? true,
                UpdateExisting = parameters["updateExisting"]?.Value<bool>() ?? false,
                OffsetDistanceMeters = parameters["offsetDistance"]?.Value<double?>(),
                SlopeRatio = parameters["slopeRatio"]?.Value<string>(),
                MaxExtensionMeters = parameters["maxExtension"]?.Value<double?>(),
                LooseFactor = parameters["looseFactor"]?.Value<double?>(),
                CompactionFactor = parameters["compactionFactor"]?.Value<double?>()
            };
            request.Validate();

            var settings = TransitionSettings.FromRequest(request);
            var warnings = new List<string>();
            var failuresPreprocessor = new GradingFailuresPreprocessor();
            var doc = _uiApp.ActiveUIDocument.Document;
            IToposolidGradingAdapter adapter = new RevitToposolidGradingAdapter(timeline);
            var schemeName = parameters["schemeName"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(schemeName))
            {
                schemeName = $"方案{adapter.CountSchemeRecords(doc) + 1}";
            }

            // V2.1（2026-07-07）：多方案須共用同一份原地形。若使用者選到的是某方案的成果地形
            // （原地形被拆除隱藏而誤選），自動改用登記簿記的原地形當來源，避免方案疊加。
            var sourceSummaries = RevitToposolidGradingAdapter.ReadSchemeRecords(doc)
                .Select(JObject.Parse)
                .Select(r => new SchemeSourceSummary(
                    r.Value<long>("DesignToposolidId"),
                    r.Value<long>("OriginalToposolidId"),
                    r.Value<string>("SchemeName")))
                .ToList();
            var sourceResolution = GradingSourceResolver.Resolve(sourceSummaries, request.ToposolidId);
            if (sourceResolution.Redirected)
            {
                warnings.Add(
                    $"偵測到選取的是方案「{sourceResolution.RedirectedFromScheme}」的成果地形，" +
                    $"已自動改用原地形（ID {sourceResolution.SourceId}）作為整地來源，確保各方案從同一份原地形出發。");
                request.ToposolidId = sourceResolution.SourceId;
            }

            Toposolid original;
            IReadOnlyList<Floor> floors;
            IReadOnlyList<FloorFootprint> footprints;
            using (timeline.Measure("元素驗證"))
            {
                original = adapter.ValidateToposolid(doc, request.ToposolidId);
                floors = adapter.ValidateFloors(doc, request.FloorIds);
            }

            using (timeline.Measure("樓板底面擷取"))
            {
                footprints = adapter.ExtractBottomFootprints(floors);
            }

            Toposolid design = null!;
            string associationId = null!;
            GradingOutcome outcome = null!;
            EarthworkLedger ledger = null;
            var cutCubicMeters = 0.0;
            var fillCubicMeters = 0.0;

            using (var group = new TransactionGroup(doc, "樓板投影整地"))
            {
                try
                {
                    if (group.Start() != TransactionStatus.Started)
                    {
                        throw new InvalidOperationException("無法啟動樓板投影整地交易群組。");
                    }

                    using (var setupTransaction = new Transaction(doc, "建立整地設計副本"))
                    {
                        GradingFailuresPreprocessor.Attach(setupTransaction, failuresPreprocessor);
                        if (setupTransaction.Start() != TransactionStatus.Started)
                        {
                            throw new InvalidOperationException("無法啟動建立整地設計副本交易。");
                        }

                        using (timeline.Measure("設計副本與階段設定"))
                        {
                            design = adapter.CreateDesignCopy(doc, original, request.AllowPhaseSetup);
                            associationId = adapter.WriteAssociation(
                                doc,
                                design,
                                request.ToposolidId,
                                request.FloorIds);
                        }

                        using (timeline.Measure("交易一提交"))
                        {
                            if (setupTransaction.Commit() != TransactionStatus.Committed)
                            {
                                throw new InvalidOperationException("建立整地設計副本交易未能提交。");
                            }
                        }
                    }

                    using (var gradingTransaction = new Transaction(doc, "套用樓板投影並計算挖填方"))
                    {
                        GradingFailuresPreprocessor.Attach(gradingTransaction, failuresPreprocessor);
                        if (gradingTransaction.Start() != TransactionStatus.Started)
                        {
                            throw new InvalidOperationException("無法啟動套用樓板投影交易。");
                        }

                        outcome = adapter.ApplyGrading(
                            doc, original, design, footprints, settings, warnings);
                        using (timeline.Measure("整地後重生"))
                        {
                            doc.Regenerate();
                        }

                        using (timeline.Measure("CUT/FILL 讀取"))
                        {
                            (cutCubicMeters, fillCubicMeters) = adapter.ReadCutFill(design);
                        }

                        using (timeline.Measure("交易二提交"))
                        {
                            if (gradingTransaction.Commit() != TransactionStatus.Committed)
                            {
                                throw new InvalidOperationException("套用樓板投影交易未能提交。");
                            }
                        }
                    }

                    // 交易一、二的可忽略警告已被消化，先併入警告清單，讓登記簿記到完整警告。
                    foreach (var dismissed in failuresPreprocessor.DismissedWarnings.Distinct())
                    {
                        warnings.Add($"已自動略過 Revit 警告：{dismissed}");
                    }

                    using (var recordTransaction = new Transaction(doc, "寫入整地方案登記"))
                    {
                        GradingFailuresPreprocessor.Attach(recordTransaction, failuresPreprocessor);
                        if (recordTransaction.Start() != TransactionStatus.Started)
                        {
                            throw new InvalidOperationException("無法啟動寫入整地方案登記交易。");
                        }

                        using (timeline.Measure("方案登記與標籤"))
                        {
                            ledger = request.LooseFactor.HasValue
                                ? EarthworkLedger.Compute(
                                    cutCubicMeters,
                                    fillCubicMeters,
                                    request.LooseFactor.Value,
                                    request.CompactionFactor.Value)
                                : null;
                            var record = new GradingSchemeRecord
                            {
                                AssociationId = associationId,
                                SchemeName = schemeName,
                                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                                DocumentTitle = doc.Title,
                                Mode = request.Mode,
                                OffsetDistanceMeters = request.OffsetDistanceMeters,
                                SlopeRatio = request.SlopeRatio,
                                MaxExtensionMeters = settings.Mode == GradingMode.SlopeTransition
                                    ? settings.MaxExtensionMeters
                                    : (double?)null,
                                OriginalToposolidId = request.ToposolidId,
                                DesignToposolidId = design.Id.GetIdValue(),
                                FloorIds = request.FloorIds,
                                CutCubicMeters = cutCubicMeters,
                                FillCubicMeters = fillCubicMeters,
                                NetCubicMeters = fillCubicMeters - cutCubicMeters,
                                MaxCutDepthMeters = FeetToMeters(outcome.MaxCutDepthFeet),
                                MaxFillHeightMeters = FeetToMeters(outcome.MaxFillHeightFeet),
                                DisturbedAreaSquareMeters =
                                    GradingSquareFeetToSquareMeters(outcome.DisturbedAreaSquareFeet),
                                DisturbedAreaIsApproximate = outcome.DisturbedAreaIsApproximate,
                                FloorMetrics = BuildFloorMetrics(floors, footprints),
                                Warnings = warnings.ToArray(),
                                ElevationBasis = "專案內部原點起算（公尺）",
                                Ledger = ledger,
                                EdgePolicies = BuildEdgePolicySnapshots(floors),
                                FloorSnapshots = BuildFloorSnapshots(footprints)
                            };
                            adapter.WriteSchemeRecord(
                                doc, design, JsonConvert.SerializeObject(record), associationId);
                            var commentsParameter = design.get_Parameter(
                                BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                            if (commentsParameter != null && !commentsParameter.IsReadOnly)
                            {
                                commentsParameter.Set($"RevitMCP {schemeName}");
                            }
                        }

                        using (timeline.Measure("交易三提交"))
                        {
                            if (recordTransaction.Commit() != TransactionStatus.Committed)
                            {
                                throw new InvalidOperationException("寫入整地方案登記交易未能提交。");
                            }
                        }
                    }

                    using (timeline.Measure("交易群組彙整"))
                    {
                        if (group.Assimilate() != TransactionStatus.Committed)
                        {
                            throw new InvalidOperationException("樓板投影整地交易群組未能完整提交。");
                        }
                    }
                }
                catch (Exception exception)
                {
                    if (group.GetStatus() == TransactionStatus.Started)
                    {
                        group.RollBack();
                    }

                    // 失敗也要留下效能與原因記錄，供逐次修正。
                    WriteGradingPerformanceRecord(new
                    {
                        Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        Document = doc.Title,
                        Success = false,
                        Error = exception.Message,
                        request.Mode,
                        request.ToposolidId,
                        FloorIds = request.FloorIds,
                        TotalMilliseconds = stopwatch.ElapsedMilliseconds,
                        Stages = timeline.Stages
                            .Select(stage => new { stage.Name, stage.ElapsedMilliseconds })
                            .ToArray()
                    });

                    throw;
                }
            }

            var result = new GradingResult
            {
                OriginalToposolidId = request.ToposolidId,
                DesignToposolidId = design.Id.GetIdValue(),
                FloorIds = request.FloorIds,
                CutCubicMeters = cutCubicMeters,
                FillCubicMeters = fillCubicMeters,
                ModifiedPointCount = outcome.ModifiedPointCount,
                AssociationId = associationId,
                Warnings = warnings
            };

            var timing = new
            {
                TotalMilliseconds = stopwatch.ElapsedMilliseconds,
                Stages = timeline.Stages
                    .Select(stage => new { stage.Name, stage.ElapsedMilliseconds })
                    .ToArray()
            };

            WriteGradingPerformanceRecord(new
            {
                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Document = doc.Title,
                Success = true,
                Error = (string)null,
                request.Mode,
                request.ToposolidId,
                FloorIds = request.FloorIds,
                DesignToposolidId = result.DesignToposolidId,
                result.ModifiedPointCount,
                result.CutCubicMeters,
                result.FillCubicMeters,
                Timing = timing
            });

            return new
            {
                result.OriginalToposolidId,
                result.DesignToposolidId,
                result.FloorIds,
                request.Mode,
                SchemeName = schemeName,
                MaxCutDepthMeters = FeetToMeters(outcome.MaxCutDepthFeet),
                MaxFillHeightMeters = FeetToMeters(outcome.MaxFillHeightFeet),
                DisturbedAreaSquareMeters = GradingSquareFeetToSquareMeters(outcome.DisturbedAreaSquareFeet),
                outcome.DisturbedAreaIsApproximate,
                Ledger = ledger,
                result.CutCubicMeters,
                result.FillCubicMeters,
                result.NetCubicMeters,
                result.ModifiedPointCount,
                result.AssociationId,
                result.Warnings,
                Timing = timing,
                Message = $"樓板投影整地完成（{request.Mode}）。"
            };
        }

        private static double FeetToMeters(double feet)
        {
            return UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters);
        }

        private static double GradingSquareFeetToSquareMeters(double squareFeet)
        {
            return UnitUtils.ConvertFromInternalUnits(squareFeet, UnitTypeId.SquareMeters);
        }

        /// <summary>一片樓板全部朝下面的外框離散點板底高程極值（斜板、多面板各面都納入）。</summary>
        private static (double MinZ, double MaxZ) BottomZRange(FloorFootprint footprint)
        {
            var minZ = double.MaxValue;
            var maxZ = double.MinValue;
            foreach (var region in footprint.SplitRegions())
            {
                foreach (var point in region.OuterLoop)
                {
                    var z = region.BottomElevationAt(point.X, point.Y);
                    if (double.IsNaN(z) || double.IsInfinity(z))
                    {
                        continue;
                    }

                    minZ = Math.Min(minZ, z);
                    maxZ = Math.Max(maxZ, z);
                }
            }

            return (minZ, maxZ);
        }

        /// <summary>建立每片控制樓板的登記指標（面積讀內建參數、板底高程掃邊界離散點取極值）。</summary>
        private static IReadOnlyList<FloorMetric> BuildFloorMetrics(
            IReadOnlyList<Floor> floors,
            IReadOnlyList<FloorFootprint> footprints)
        {
            var metrics = new List<FloorMetric>(footprints.Count);
            for (var index = 0; index < footprints.Count; index++)
            {
                var footprint = footprints[index];
                var floor = floors[index];
                var (minZ, maxZ) = BottomZRange(footprint);

                var areaParameter = floor.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                var areaSquareMeters = areaParameter != null && areaParameter.HasValue
                    ? UnitUtils.ConvertFromInternalUnits(areaParameter.AsDouble(), UnitTypeId.SquareMeters)
                    : 0.0;
                var heightOffsetParameter = floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                metrics.Add(new FloorMetric
                {
                    FloorId = footprint.FloorId,
                    AreaSquareMeters = areaSquareMeters,
                    BottomZMinMeters = FeetToMeters(minZ),
                    BottomZMaxMeters = FeetToMeters(maxZ),
                    HeightOffsetMeters = heightOffsetParameter != null && heightOffsetParameter.HasValue
                        ? (double?)FeetToMeters(heightOffsetParameter.AsDouble())
                        : null
                });
            }

            return metrics;
        }

        /// <summary>V3-S2：把各板本次生效的邊坡率政策快照進登記簿（無政策的板不列）。</summary>
        private static IReadOnlyList<FloorEdgePolicySnapshot> BuildEdgePolicySnapshots(
            IReadOnlyList<Floor> floors)
        {
            var snapshots = new List<FloorEdgePolicySnapshot>();
            foreach (var floor in floors)
            {
                var stored = FloorEdgePolicyStore.Read(floor);
                if (stored.Count == 0)
                {
                    continue;
                }

                snapshots.Add(new FloorEdgePolicySnapshot
                {
                    FloorId = floor.Id.GetIdValue(),
                    Policies = stored
                        .Select(policy => new EdgePolicySnapshot
                        {
                            SlopeRatio = policy.SlopeRatio,
                            LengthMeters = Math.Round(
                                UnitUtils.ConvertFromInternalUnits(policy.Length, UnitTypeId.Meters), 2)
                        })
                        .ToList()
                });
            }

            return snapshots.Count > 0 ? snapshots : null;
        }

        /// <summary>v5：把方案建立當下的樓板輪廓與板底高程存成快照，供比較圖裁切與方案回顯使用。</summary>
        private static IReadOnlyList<FloorGeometrySnapshot> BuildFloorSnapshots(
            IReadOnlyList<FloorFootprint> footprints)
        {
            var snapshots = new List<FloorGeometrySnapshot>(footprints.Count);
            foreach (var footprint in footprints)
            {
                var (minZ, maxZ) = BottomZRange(footprint);

                snapshots.Add(new FloorGeometrySnapshot
                {
                    FloorId = footprint.FloorId,
                    BottomZMinMeters = FeetToMeters(minZ),
                    BottomZMaxMeters = FeetToMeters(maxZ),
                    OuterLoopMeters = footprint.OuterLoop
                        .Select(point => new FloorSnapshotPoint
                        {
                            XMeters = FeetToMeters(point.X),
                            YMeters = FeetToMeters(point.Y)
                        })
                        .ToList()
                });
            }

            return snapshots;
        }

        /// <summary>
        /// 附加一筆整地效能記錄至 %APPDATA%\RevitMCP\grading-performance.jsonl。
        /// 記錄僅供優化參考，寫入失敗不得影響整地流程。
        /// </summary>
        private static void WriteGradingPerformanceRecord(object record)
        {
            try
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "RevitMCP");
                Directory.CreateDirectory(directory);
                File.AppendAllText(
                    Path.Combine(directory, "grading-performance.jsonl"),
                    JsonConvert.SerializeObject(record) + Environment.NewLine);
            }
            catch
            {
            }
        }
    }
}
#endif
