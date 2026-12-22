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
        #region 依平面線段建立剖面（JW 本機修改 2026-12-12）

        // 座標一律世界座標（內部原點）mm。剖面線＝平面上 start→end 的線段，
        // 剖切面就在這條線上，往 lookSide 那一側看 depthMm 深。
        // lookSide = left：沿 start→end 走時看左手邊，視圖裡 start 在左、end 在右；
        // lookSide = right：看右手邊，視圖裡 end 在左、start 在右。

        // 這三個原本借用 StairAnnotations.cs／SheetCreate.cs 的 JW 版本；那兩檔 2026-12-08 改用作者收編版（名稱已改），
        // 所以合併作者新版時（2026-12-12）搬到這裡，不去動作者的檔。
        private const double JwFt = 304.8;

        private static long JwId(ElementId id) => id == null ? -1 : (long)id.GetIdValue();

        private static bool JwSetParam(Parameter tp, JToken value)
        {
            switch (tp.StorageType)
            {
                case StorageType.String: return tp.Set(value.Type == JTokenType.Null ? "" : value.ToString());
                case StorageType.Integer: return tp.Set(value.Value<int>());
                case StorageType.Double:
                    return value.Type == JTokenType.String ? tp.SetValueString(value.Value<string>()) : tp.Set(value.Value<double>());
                default: return false;
            }
        }

        private static XYZ JwXY(JToken t, string what)
        {
            if (!(t is JObject o) || o["x"] == null || o["y"] == null) throw new Exception($"{what} 必須是 {{x, y}}（mm）");
            return new XYZ(o["x"].Value<double>() / JwFt, o["y"].Value<double>() / JwFt, 0);
        }

        /// <summary>
        /// 依平面上一條線段建立剖面視圖：指定看的方向、上下範圍（世界 Z）、視景深度；
        /// 可照 likeViewId 沿用剖面類型、視圖樣板、比例與指定參數。dryRun 只回報。
        /// </summary>
        private object CreateSectionByLine(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;

            XYZ p0 = JwXY(parameters["startMm"], "startMm");
            XYZ p1 = JwXY(parameters["endMm"], "endMm");
            XYZ d = p1 - p0;
            double lenFt = d.GetLength();
            if (lenFt < 100 / JwFt) throw new Exception("剖面線太短（小於 100 mm）");
            d = d.Normalize();

            string lookSide = (parameters["lookSide"]?.Value<string>() ?? "left").ToLowerInvariant();
            if (lookSide != "left" && lookSide != "right") throw new Exception("lookSide 只接受 left 或 right");

            if (parameters["zMinMm"] == null || parameters["zMaxMm"] == null) throw new Exception("zMinMm 與 zMaxMm 必填（世界座標 Z，mm）");
            double zMin = parameters["zMinMm"].Value<double>() / JwFt;
            double zMax = parameters["zMaxMm"].Value<double>() / JwFt;
            if (zMax - zMin < 100 / JwFt) throw new Exception("zMaxMm 必須比 zMinMm 大 100 mm 以上");

            double depthMm = parameters["depthMm"]?.Value<double>() ?? 1000;
            if (depthMm <= 0) throw new Exception("depthMm 必須大於 0");
            double extendMm = parameters["extendMm"]?.Value<double>() ?? 0;
            if (extendMm < 0) throw new Exception("extendMm 不可小於 0");

            string viewName = parameters["viewName"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(viewName)) throw new Exception("viewName 必填");
            bool nameTaken = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Any(v => !v.IsTemplate && v.Name == viewName);
            if (nameTaken) throw new Exception($"視圖名稱「{viewName}」已經有了");

            // 照樣視圖
            ViewSection like = null;
            IdType likeId = parameters["likeViewId"]?.Value<IdType>() ?? 0;
            if (likeId > 0)
                like = doc.GetElement(likeId.ToElementId()) as ViewSection ?? throw new Exception($"likeViewId {likeId} 不是剖面視圖");

            // 剖面類型
            ElementId vftId;
            IdType vftIn = parameters["viewFamilyTypeId"]?.Value<IdType>() ?? 0;
            if (vftIn > 0) vftId = vftIn.ToElementId();
            else if (like != null) vftId = like.GetTypeId();
            else vftId = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                    .FirstOrDefault(x => x.ViewFamily == ViewFamily.Section)?.Id
                    ?? throw new Exception("專案裡找不到剖面類型");
            if (!(doc.GetElement(vftId) is ViewFamilyType vft) || vft.ViewFamily != ViewFamily.Section)
                throw new Exception($"viewFamilyTypeId {vftId.GetIdValue()} 不是剖面類型");

            // 視圖樣板
            ElementId templateId = ElementId.InvalidElementId;
            JToken tIn = parameters["viewTemplateId"];
            if (tIn != null && tIn.Type != JTokenType.Null)
            {
                IdType t = tIn.Value<IdType>();
                if (t > 0)
                {
                    templateId = t.ToElementId();
                    if (!(doc.GetElement(templateId) is View tv) || !tv.IsTemplate) throw new Exception($"viewTemplateId {t} 不是視圖樣板");
                }
            }
            else if (like != null) templateId = like.ViewTemplateId;

            int? scale = parameters["scale"]?.Value<int>() ?? (like != null ? like.Scale : (int?)null);

            // 要複製的參數
            var paramPlan = new List<string>();
            var paramValues = new List<KeyValuePair<string, JToken>>();
            if (parameters["copyParameters"] is JArray copyNames)
            {
                if (like == null) throw new Exception("copyParameters 要配 likeViewId");
                foreach (var n in copyNames.Select(x => x.Value<string>()))
                {
                    Parameter sp = like.LookupParameter(n);
                    if (sp == null) { paramPlan.Add($"{n}：照樣視圖上沒有這個參數，略過"); continue; }
                    JToken val = sp.StorageType == StorageType.String ? (JToken)(sp.AsString() ?? "")
                        : sp.StorageType == StorageType.Integer ? sp.AsInteger()
                        : sp.StorageType == StorageType.Double ? sp.AsDouble()
                        : null;
                    if (val == null) { paramPlan.Add($"{n}：參數型別不支援，略過"); continue; }
                    paramValues.Add(new KeyValuePair<string, JToken>(n, val));
                    paramPlan.Add($"{n} = {val}（照 {like.Name}）");
                }
            }
            if (parameters["parameterOverrides"] is JObject ov)
                foreach (var pp in ov.Properties())
                {
                    paramValues.RemoveAll(kv => kv.Key == pp.Name);
                    paramValues.Add(new KeyValuePair<string, JToken>(pp.Name, pp.Value));
                    paramPlan.Add($"{pp.Name} = {pp.Value}");
                }

            // 剖面框（ViewSection.CreateSection 的輸入，2026-12-12 實測）：
            //   BasisZ＝看的方向（往模型裡看），框的 Z 小的一側是剖切面（近端），Z 大的一側是遠裁剪；
            //   視圖右方＝-BasisX；建好後 View.ViewDirection＝-BasisZ（朝向觀看者）。
            //   第一版把 BasisZ 當成朝向觀看者，結果方向相反、剖切面落在遠端。
            XYZ viewDir = lookSide == "left" ? XYZ.BasisZ.CrossProduct(d) : d.CrossProduct(XYZ.BasisZ);  // 看的方向
            XYZ rightDir = viewDir.CrossProduct(XYZ.BasisZ);                                            // 視圖右方
            XYZ basisX = rightDir.Negate();
            XYZ basisZ = viewDir;
            XYZ mid = (p0 + p1) / 2.0;
            double midZ = (zMin + zMax) / 2.0;
            double halfW = lenFt / 2.0 + extendMm / JwFt;
            double halfH = (zMax - zMin) / 2.0;

            var tr = Transform.Identity;
            tr.Origin = new XYZ(mid.X, mid.Y, midZ);
            tr.BasisX = basisX;
            tr.BasisY = XYZ.BasisZ;
            tr.BasisZ = basisZ;
            var box = new BoundingBoxXYZ
            {
                Transform = tr,
                Min = new XYZ(-halfW, -halfH, 0),
                Max = new XYZ(halfW, halfH, depthMm / JwFt),
            };

            XYZ leftEnd = mid - rightDir * halfW, rightEnd = mid + rightDir * halfW;
            Func<XYZ, object> mm3 = v => new { x = Math.Round(v.X * JwFt, 1), y = Math.Round(v.Y * JwFt, 1), z = Math.Round(v.Z * JwFt, 1) };
            Func<XYZ, object> dir3 = v => new { x = Math.Round(v.X, 4), y = Math.Round(v.Y, 4), z = Math.Round(v.Z, 4) };
            var planInfo = new
            {
                viewName,
                lineLengthMm = Math.Round(lenFt * JwFt, 1),
                cropWidthMm = Math.Round(halfW * 2 * JwFt, 1),
                zRangeMm = new { min = Math.Round(zMin * JwFt, 1), max = Math.Round(zMax * JwFt, 1) },
                depthMm,
                viewDirection = dir3(viewDir),
                viewLeftEndMm = mm3(leftEnd),
                viewRightEndMm = mm3(rightEnd),
                originMm = mm3(tr.Origin),
                basisX = dir3(basisX),
                basisZ = dir3(basisZ),
                viewFamilyType = vft.Name,
                viewTemplate = templateId == ElementId.InvalidElementId ? "（無）" : $"{doc.GetElement(templateId)?.Name} ({templateId.GetIdValue()})",
                scale,
                parameters = paramPlan,
            };

            if (dryRun) return new { dryRun = true, plan = planInfo };

            ViewSection sv;
            var paramResults = new List<string>();
            using (Transaction t = TransactionHelper.Begin(doc, "依線段建立剖面"))
            {
                t.Start();
                sv = ViewSection.CreateSection(doc, vftId, box);
                sv.Name = viewName;
                if (scale.HasValue) sv.Scale = scale.Value;            // 先設比例；樣板若控制比例會再蓋掉
                if (templateId != ElementId.InvalidElementId) sv.ViewTemplateId = templateId;
                sv.CropBoxActive = true;
                foreach (var kv in paramValues)
                {
                    Parameter p = sv.LookupParameter(kv.Key);
                    if (p == null) { paramResults.Add($"{kv.Key}：視圖上沒有這個參數"); continue; }
                    if (p.IsReadOnly) { paramResults.Add($"{kv.Key}：唯讀（可能被視圖樣板控制）"); continue; }
                    paramResults.Add(JwSetParam(p, kv.Value) ? $"{kv.Key} = {kv.Value}" : $"{kv.Key}：寫入失敗");
                }
                t.Commit();
            }

            // 讀回
            BoundingBoxXYZ cb = sv.CropBox;
            Transform ct = cb.Transform;
            return new
            {
                success = true,
                viewId = JwId(sv.Id),
                viewName = sv.Name,
                scale = sv.Scale,
                viewTemplateId = JwId(sv.ViewTemplateId),
                parameters = paramResults,
                plan = planInfo,
                readBack = new
                {
                    viewDirection = dir3(sv.ViewDirection.Negate()),   // 換成「看的方向」，跟 plan.viewDirection 同義
                    rightDirection = dir3(sv.RightDirection),
                    cropMinWorldMm = mm3(ct.OfPoint(cb.Min)),
                    cropMaxWorldMm = mm3(ct.OfPoint(cb.Max)),
                    cropWidthMm = Math.Round((cb.Max.X - cb.Min.X) * JwFt, 1),
                    cropHeightMm = Math.Round((cb.Max.Y - cb.Min.Y) * JwFt, 1),
                    farClipMm = Math.Round((cb.Max.Z - cb.Min.Z) * JwFt, 1),
                },
            };
        }

        #endregion
    }
}
