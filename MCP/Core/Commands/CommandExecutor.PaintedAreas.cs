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
    /// <summary>
    /// 讀取元件面上的「油漆」（Document.Paint 塗上的材料）面積。唯讀，不開 Transaction。
    ///
    /// 兩種算法並列回傳：
    ///   FaceSumM2        = 逐面 IsPainted / GetPaintedMaterial，加總 Face.Area（透明、有明細）
    ///   GetMaterialAreaM2 = Element.GetMaterialArea(matId, true)（官方值，文件沒寫算法）
    /// 兩者相差 DiffM2，用來驗證「油漆面積＝塗過的面加總」這個推論。
    /// </summary>
    public partial class CommandExecutor
    {
        private object GetPaintedAreas(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool includeFaces = parameters["includeFaces"]?.Value<bool>() ?? false;
            int maxElements = parameters["maxElements"]?.Value<int?>() ?? 2000;

            // 範圍：elementIds > 目前選取 > 整份文件
            string scope;
            List<Element> candidates;
            var idArray = parameters["elementIds"] as JArray;
            if (idArray != null && idArray.Count > 0)
            {
                scope = "elementIds";
                candidates = idArray
                    .Select(t => doc.GetElement(t.Value<IdType>().ToElementId()))
                    .Where(e => e != null)
                    .ToList();
            }
            else
            {
                var selIds = _uiApp.ActiveUIDocument.Selection.GetElementIds();
                if (selIds.Count > 0)
                {
                    scope = "selection";
                    candidates = selIds.Select(id => doc.GetElement(id)).Where(e => e != null).ToList();
                }
                else
                {
                    scope = "document";
                    candidates = new FilteredElementCollector(doc)
                        .WhereElementIsNotElementType()
                        .ToElements()
                        .ToList();
                }
            }

            var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            var elementResults = new List<object>();
            var totals = new Dictionary<long, (string Name, double FaceSum, double MatArea, int Faces, int Elements)>();
            int scanned = 0, skippedErrors = 0;
            bool truncated = false;

            foreach (Element elem in candidates)
            {
                // 先用 GetMaterialIds(true) 快篩：沒有油漆材料的元件不讀幾何
                ICollection<ElementId> paintIds;
                try { paintIds = elem.GetMaterialIds(true); }
                catch { continue; }
                if (paintIds == null || paintIds.Count == 0) continue;

                if (elementResults.Count >= maxElements) { truncated = true; break; }
                scanned++;

                var perMat = new Dictionary<long, (double FaceSum, int Faces)>();
                var faceRows = new List<object>();
                // 診斷：FaceSum 為 0 時分辨是「沒列出面」「IsPainted 丟例外」還是「IsPainted 全 false」
                GeometryElement geom = elem.get_Geometry(options);
                var geomTypes = geom == null
                    ? new List<string>()
                    : geom.Cast<GeometryObject>().Select(o => o.GetType().Name).ToList();
                int facesSeen = 0, threw = 0, notPainted = 0;
                string firstError = null;
                try
                {
                    foreach (Face face in EnumeratePaintFaces(geom))
                    {
                        facesSeen++;
                        bool painted;
                        try { painted = doc.IsPainted(elem.Id, face); }
                        catch (Exception fex)
                        {
                            threw++;
                            if (firstError == null) firstError = fex.GetType().Name + ": " + fex.Message;
                            continue; // 不屬於這個元件的面（例如族群實例幾何）會丟例外
                        }
                        if (!painted) { notPainted++; continue; }

                        ElementId matId = doc.GetPaintedMaterial(elem.Id, face);
                        long key = matId.GetIdValue();
                        perMat.TryGetValue(key, out var acc);
                        perMat[key] = (acc.FaceSum + face.Area, acc.Faces + 1);

                        if (includeFaces)
                        {
                            faceRows.Add(new
                            {
                                MaterialId = key,
                                AreaM2 = Math.Round(ToM2(face.Area), 4),
                                Normal = face is PlanarFace pf
                                    ? new { X = Math.Round(pf.FaceNormal.X, 3), Y = Math.Round(pf.FaceNormal.Y, 3), Z = Math.Round(pf.FaceNormal.Z, 3) }
                                    : null
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    skippedErrors++;
                    elementResults.Add(new { ElementId = elem.Id.GetIdValue(), Error = ex.Message });
                    continue;
                }

                var paints = new List<object>();
                foreach (ElementId matId in paintIds)
                {
                    long key = matId.GetIdValue();
                    string matName = doc.GetElement(matId)?.Name ?? "(未知材料)";
                    double matArea = 0;
                    try { matArea = elem.GetMaterialArea(matId, true); } catch { }
                    perMat.TryGetValue(key, out var acc);

                    paints.Add(new
                    {
                        MaterialId = key,
                        MaterialName = matName,
                        FaceCount = acc.Faces,
                        FaceSumM2 = Math.Round(ToM2(acc.FaceSum), 4),
                        GetMaterialAreaM2 = Math.Round(ToM2(matArea), 4),
                        DiffM2 = Math.Round(ToM2(acc.FaceSum - matArea), 4)
                    });

                    totals.TryGetValue(key, out var t);
                    totals[key] = (matName, t.FaceSum + acc.FaceSum, t.MatArea + matArea, t.Faces + acc.Faces, t.Elements + 1);
                }

                elementResults.Add(new
                {
                    ElementId = elem.Id.GetIdValue(),
                    Category = elem.Category?.Name,
                    Name = elem.Name,
                    Paints = paints,
                    Faces = includeFaces ? faceRows : null,
                    Diag = new
                    {
                        GeometryObjects = geomTypes,
                        FacesSeen = facesSeen,
                        IsPaintedThrew = threw,
                        NotPainted = notPainted,
                        FirstError = firstError,
                        DefaultOptions = DiagDefaultOptions(doc, elem)
                    }
                });
            }

            return new
            {
                Success = true,
                DocumentTitle = doc.Title,
                Scope = scope,
                CandidateCount = candidates.Count,
                PaintedElementCount = scanned,
                ErrorCount = skippedErrors,
                Truncated = truncated,
                Unit = "m²",
                ByMaterial = totals.Select(kv => new
                {
                    MaterialId = kv.Key,
                    MaterialName = kv.Value.Name,
                    ElementCount = kv.Value.Elements,
                    FaceCount = kv.Value.Faces,
                    FaceSumM2 = Math.Round(ToM2(kv.Value.FaceSum), 3),
                    GetMaterialAreaM2 = Math.Round(ToM2(kv.Value.MatArea), 3),
                    DiffM2 = Math.Round(ToM2(kv.Value.FaceSum - kv.Value.MatArea), 4)
                }).OrderByDescending(x => x.FaceSumM2).ToList(),
                Elements = elementResults
            };
        }

        /// <summary>診斷用：改用預設 Options（不 ComputeReferences）重跑一次，看結果是否不同。</summary>
        private static object DiagDefaultOptions(Document doc, Element elem)
        {
            int seen = 0, threw = 0, painted = 0;
            string firstError = null;
            try
            {
                foreach (Face face in EnumeratePaintFaces(elem.get_Geometry(new Options())))
                {
                    seen++;
                    try { if (doc.IsPainted(elem.Id, face)) painted++; }
                    catch (Exception ex)
                    {
                        threw++;
                        if (firstError == null) firstError = ex.GetType().Name + ": " + ex.Message;
                    }
                }
            }
            catch (Exception ex) { firstError = "enumerate: " + ex.Message; }
            return new { FacesSeen = seen, IsPaintedThrew = threw, Painted = painted, FirstError = firstError };
        }

        private static double ToM2(double internalArea) =>
            UnitUtils.ConvertFromInternalUnits(internalArea, UnitTypeId.SquareMeters);

        /// <summary>
        /// 元件自身 Solid 的面＋族群實例的實例幾何面。
        /// 實例面不一定能 IsPainted（會丟例外），由呼叫端 catch 掉。
        /// </summary>
        private static IEnumerable<Face> EnumeratePaintFaces(GeometryElement geom)
        {
            if (geom == null) yield break;
            foreach (GeometryObject obj in geom)
            {
                if (obj is Solid solid && solid.Faces.Size > 0)
                {
                    foreach (Face f in solid.Faces)
                    {
                        // 分割面（Split Face）的油漆塗在區域上，主面 IsPainted 會是 false；
                        // GetRegions 回傳主面剩餘部分＋各分割區域，取代原面以免重複計算
                        if (f.HasRegions)
                        {
                            foreach (Face r in f.GetRegions()) yield return r;
                        }
                        else yield return f;
                    }
                }
                else if (obj is GeometryInstance gi)
                {
                    foreach (Face f in EnumeratePaintFaces(gi.GetInstanceGeometry())) yield return f;
                }
            }
        }
    }
}
