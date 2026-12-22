// -----------------------------------------------------------------------------
// 圖紙 PDF 批次匯出與修訂（Revision）工具
//
// 本檔的作法移植自 Rirychh/revit-mcp（https://github.com/Rirychh/revit-mcp）的
// addin/Handlers/SheetHandler.cs、AnnotateHandler.cs 與 ViewPlane.cs，並改寫成本專案的
// CommandExecutor partial / RevitCommandRequest 慣例（WebSocket 分派、PascalCase 回傳、
// dryRun 預設 true、TransactionHelper）。原始碼的授權聲明如下，依 MIT 條款保留：
//
//   MIT License
//   Copyright (c) 2026 Rita (Rirychh)
//
//   Permission is hereby granted, free of charge, to any person obtaining a copy
//   of this software and associated documentation files (the "Software"), to deal
//   in the Software without restriction, including without limitation the rights
//   to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
//   copies of the Software, and to permit persons to whom the Software is
//   furnished to do so, subject to the following conditions:
//
//   The above copyright notice and this permission notice shall be included in all
//   copies or substantial portions of the Software.
//
//   THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
//   IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
//   FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
//   AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
//   LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
//   OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
//   SOFTWARE.
//
// 與原作的差異（移植時的決定，不是原作的行為）：
//   1. 預檢參數由 apply（預設 false）改為 dryRun（預設 true），與本專案其他寫入工具一致。
//   2. write_revision_notes 不讀 %LOCALAPPDATA%\revit-mcp\naming.json；
//      圖框修訂欄座標一律由呼叫端以 titleBlocks 參數傳入。
//   3. export_sheets_pdf 要求 folder 為絕對路徑，並在匯出後確認檔案確實存在。
// -----------------------------------------------------------------------------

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
    public partial class CommandExecutor
    {
        #region 圖紙 PDF 匯出與修訂

        private const double SheetRevMmPerFoot = 304.8;

        /// <summary>修訂欄寫入位置設定（mm，相對圖框插入點）。</summary>
        private class SheetRevTitleBlockSlot
        {
            public double X;
            public double Y;
            public double Dy;
            public int Chars;
            public int MaxLines;
        }

        private class SheetRevPdfPlanItem
        {
            public ViewSheet Sheet;
            public string FileName;
        }

        private class SheetRevNotePlanItem
        {
            public ViewSheet Sheet;
            public XYZ Origin;
            public SheetRevTitleBlockSlot Slot;
            public List<string> Lines;
        }

        private class SheetRevCloudPlanItem
        {
            public RevisionCloud Cloud;
            public View View;
            public string Note;
            public BoundingBoxXYZ Box;
        }

        /// <summary>dryRun 預設 true：沒帶參數就只預檢，不改模型也不寫檔。</summary>
        private static bool SheetRevIsDryRun(JObject parameters)
        {
            JToken token = parameters["dryRun"];
            return token == null || token.Type == JTokenType.Null ? true : token.Value<bool>();
        }

        /// <summary>圖號 → 圖紙（略過預留位置圖紙；圖號重複時取第一張）。</summary>
        private static Dictionary<string, ViewSheet> SheetRevSheetsByNumber(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => !s.IsPlaceholder)
                .GroupBy(s => s.SheetNumber)
                .ToDictionary(g => g.Key, g => g.First());
        }

        /// <summary>
        /// 找文字類型。有指定名稱就必須找到（找不到回 null，由呼叫端報錯）；
        /// 沒指定則取專案第一個文字類型。
        /// </summary>
        private static TextNoteType SheetRevFindTextType(Document doc, string name)
        {
            List<TextNoteType> all = new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .ToList();

            if (string.IsNullOrWhiteSpace(name))
                return all.FirstOrDefault();

            return all.FirstOrDefault(t => t.Name == name);
        }

        private static string SheetRevTypeName(Element element)
        {
            if (element == null) return "";
            Parameter p = element.get_Parameter(BuiltInParameter.SYMBOL_NAME_PARAM);
            string name = p != null ? p.AsString() : null;
            return !string.IsNullOrEmpty(name) ? name : (element.Name ?? "");
        }

        /// <summary>視圖平面的深度基準：平面視圖用所屬樓層高程，其餘用視圖原點。</summary>
        private static XYZ SheetRevDepth(View view)
        {
            ViewPlan plan = view as ViewPlan;
            if (plan != null && plan.GenLevel != null)
                return new XYZ(0, 0, plan.GenLevel.Elevation);
            return view.Origin;
        }

        /// <summary>
        /// 視圖平面座標 uv（mm；u＝視圖右方、v＝視圖上方，以視圖 Origin 為原點）→ 模型點。
        /// 視深方向沿用 depthFrom 的位置。圖紙上 uv 就是圖紙 mm。
        /// </summary>
        private static XYZ SheetRevToModel(View view, double uMm, double vMm, XYZ depthFrom)
        {
            double w = (depthFrom - view.Origin).DotProduct(view.ViewDirection);
            return view.Origin
                + view.RightDirection * (uMm / SheetRevMmPerFoot)
                + view.UpDirection * (vMm / SheetRevMmPerFoot)
                + view.ViewDirection * w;
        }

        /// <summary>
        /// 依欄寬換行：半形字算 0.6 格、全形字算 1 格；優先在「、，,；;」之後斷行。
        /// </summary>
        private static List<string> SheetRevWrap(string note, int limit)
        {
            var lines = new List<string>();
            string current = "";
            double width = 0;
            int lastBreak = -1;

            foreach (char ch in note ?? "")
            {
                current += ch;
                width += ch < 128 ? 0.6 : 1.0;
                if ("、，,；;".IndexOf(ch) >= 0) lastBreak = current.Length;

                if (width > limit)
                {
                    if (lastBreak > 0)
                    {
                        lines.Add(current.Substring(0, lastBreak));
                        current = current.Substring(lastBreak);
                    }
                    else
                    {
                        lines.Add(current.Substring(0, current.Length - 1));
                        current = ch.ToString();
                    }
                    width = current.Sum(c => c < 128 ? 0.6 : 1.0);
                    lastBreak = -1;
                }
            }

            if (current != "") lines.Add(current);
            return lines.Select(l => l.Trim()).Where(l => l != "").ToList();
        }

        /// <summary>
        /// 依圖號批次輸出 PDF，每張圖紙一個檔，檔名「圖號{separator}圖名.pdf」。
        /// 使用 Revit 原生 PDF 匯出（PDFExportOptions，Revit 2022+）。
        /// dryRun 預設 true：只回報會輸出哪些檔、哪些會略過，不寫任何檔案。
        /// </summary>
        private object ExportSheetsPdf(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;

            bool dryRun = SheetRevIsDryRun(parameters);
            string folder = parameters["folder"]?.Value<string>() ?? "";
            string separator = parameters["separator"]?.Value<string>() ?? "_";
            bool overwrite = parameters["overwrite"]?.Value<bool>() ?? false;

            List<string> numbers = ((parameters["sheetNumbers"] as JArray) ?? new JArray())
                .Select(t => t.Value<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            if (string.IsNullOrWhiteSpace(folder))
                throw new Exception("需要 folder（輸出資料夾的絕對路徑）。");
            if (!Path.IsPathRooted(folder))
                throw new Exception($"folder 必須是絕對路徑（收到「{folder}」）。");
            if (numbers.Count == 0)
                throw new Exception("需要 sheetNumbers（圖號清單，可先用 get_all_sheets 查）。");

            Dictionary<string, ViewSheet> map = SheetRevSheetsByNumber(doc);
            char[] invalid = Path.GetInvalidFileNameChars();
            var plan = new List<SheetRevPdfPlanItem>();
            var skipped = new List<string>();
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string number in numbers)
            {
                ViewSheet sheet;
                if (!map.TryGetValue(number, out sheet))
                {
                    skipped.Add($"{number}：找不到圖紙");
                    continue;
                }

                string raw = sheet.SheetNumber + separator + sheet.Name;
                string fileName = new string(raw.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
                string fullPath = Path.Combine(folder, fileName + ".pdf");

                if (!seenFiles.Add(fileName))
                {
                    skipped.Add($"{number}：檔名「{fileName}.pdf」與本批另一張圖紙相同");
                    continue;
                }
                if (File.Exists(fullPath) && !overwrite)
                {
                    skipped.Add($"{number}：檔案已存在（overwrite=false）");
                    continue;
                }

                plan.Add(new SheetRevPdfPlanItem { Sheet = sheet, FileName = fileName });
            }

            if (dryRun)
            {
                return new
                {
                    DryRun = true,
                    Folder = folder,
                    ToExportCount = plan.Count,
                    ToExport = plan.Select(p => p.FileName + ".pdf").ToList(),
                    Skipped = skipped,
                    Message = "預檢完成，尚未輸出任何檔案。確認清單後帶 dryRun=false 執行。"
                };
            }

            Directory.CreateDirectory(folder);

            var exported = new List<object>();
            var failed = new List<string>();

            foreach (SheetRevPdfPlanItem item in plan)
            {
                string fullPath = Path.Combine(folder, item.FileName + ".pdf");
                try
                {
                    var options = new PDFExportOptions
                    {
                        Combine = true,
                        FileName = item.FileName
                    };

                    bool ok = doc.Export(folder, new List<ElementId> { item.Sheet.Id }, options);

                    if (ok && File.Exists(fullPath))
                    {
                        exported.Add(new
                        {
                            SheetNumber = item.Sheet.SheetNumber,
                            File = item.FileName + ".pdf",
                            SizeKb = Math.Round(new FileInfo(fullPath).Length / 1024.0, 1)
                        });
                    }
                    else if (ok)
                    {
                        failed.Add($"{item.Sheet.SheetNumber}：Export 回報成功，但找不到輸出檔 {item.FileName}.pdf");
                    }
                    else
                    {
                        failed.Add($"{item.Sheet.SheetNumber}：Export 回傳 false");
                    }
                }
                catch (Exception ex)
                {
                    failed.Add($"{item.Sheet.SheetNumber}：{ex.Message}");
                }
            }

            return new
            {
                DryRun = false,
                Folder = folder,
                ExportedCount = exported.Count,
                Exported = exported,
                Failed = failed,
                Skipped = skipped
            };
        }

        /// <summary>
        /// 列出專案所有修訂：順序、描述、日期、發佈狀態與各自的雲形線數量。唯讀。
        /// </summary>
        private object ListRevisions()
        {
            Document doc = _uiApp.ActiveUIDocument.Document;

            Dictionary<IdType, int> cloudCounts = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_RevisionClouds)
                .WhereElementIsNotElementType()
                .OfType<RevisionCloud>()
                .GroupBy(c => c.RevisionId.GetIdValue())
                .ToDictionary(g => g.Key, g => g.Count());

            var revisions = new FilteredElementCollector(doc)
                .OfClass(typeof(Revision))
                .Cast<Revision>()
                .OrderBy(r => r.SequenceNumber)
                .Select(r =>
                {
                    int count;
                    cloudCounts.TryGetValue(r.Id.GetIdValue(), out count);
                    return new
                    {
                        ElementId = r.Id.GetIdValue(),
                        Sequence = r.SequenceNumber,
                        Description = r.Description,
                        Date = r.RevisionDate,
                        IssuedBy = r.IssuedBy,
                        IssuedTo = r.IssuedTo,
                        Issued = r.Issued,
                        CloudCount = count
                    };
                })
                .ToList();

            return new
            {
                Count = revisions.Count,
                Revisions = revisions
            };
        }

        /// <summary>
        /// 在圖紙或 2D 視圖畫矩形修訂雲形線，掛到既有修訂（revisionId）或新建一筆（newRevision）。
        /// rectsUv 每個元素為 [u0, v0, u1, v1]（視圖平面 mm；圖紙上即圖紙 mm）。
        /// 已發佈（Issued）的修訂不能再加雲形線。dryRun 預設 true。
        /// </summary>
        private object CreateRevisionClouds(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = SheetRevIsDryRun(parameters);

            IdType viewIdValue = parameters["viewId"]?.Value<IdType>() ?? 0;
            View view = doc.GetElement(viewIdValue.ToElementId()) as View;
            if (view == null || view.IsTemplate || view is View3D)
                throw new Exception("viewId 必須是圖紙或 2D 視圖（不可為視圖樣板或 3D 視圖）。");

            var rects = new List<double[]>();
            foreach (JToken token in (parameters["rectsUv"] as JArray) ?? new JArray())
            {
                JArray arr = token as JArray;
                if (arr == null || arr.Count != 4) continue;
                rects.Add(arr.Select(x => x.Value<double>()).ToArray());
            }
            if (rects.Count == 0)
                throw new Exception("rectsUv 必須是 [[u0,v0,u1,v1], ...]（mm；圖紙上是圖紙 mm）。");

            foreach (double[] r in rects)
            {
                if (Math.Abs(r[0] - r[2]) < 1e-6 || Math.Abs(r[1] - r[3]) < 1e-6)
                    throw new Exception($"矩形 [{r[0]}, {r[1]}, {r[2]}, {r[3]}] 的寬或高為 0，無法建立雲形線。");
            }

            Revision revision = null;
            JObject newRevision = parameters["newRevision"] as JObject;
            string newDescription = newRevision != null ? (newRevision["description"]?.Value<string>() ?? "") : "";

            if (newRevision == null)
            {
                IdType revisionIdValue = parameters["revisionId"]?.Value<IdType>() ?? 0;
                revision = doc.GetElement(revisionIdValue.ToElementId()) as Revision;
                if (revision == null)
                    throw new Exception("需要 revisionId（既有修訂，用 list_revisions 查），或以 newRevision 新建一筆。");
                if (revision.Issued)
                    throw new Exception($"修訂「{revision.Description}」已發佈，不能再加雲形線。");
            }
            else if (string.IsNullOrWhiteSpace(newDescription))
            {
                throw new Exception("newRevision 需要 description。");
            }

            string revisionLabel = revision != null ? revision.Description : "新修訂：" + newDescription;

            if (dryRun)
            {
                return new
                {
                    DryRun = true,
                    View = view.Name,
                    CloudCount = rects.Count,
                    Revision = revisionLabel,
                    Message = "預檢完成，尚未修改模型。確認後帶 dryRun=false 執行。"
                };
            }

            var createdIds = new List<IdType>();
            IdType resultRevisionId;

            using (Transaction t = TransactionHelper.Begin(doc, "MCP 建立修訂雲形線"))
            {
                t.Start();

                if (revision == null)
                {
                    revision = Revision.Create(doc);
                    revision.Description = newDescription;
                    string date = newRevision["date"]?.Value<string>();
                    string issuedBy = newRevision["issuedBy"]?.Value<string>();
                    string issuedTo = newRevision["issuedTo"]?.Value<string>();
                    if (date != null) revision.RevisionDate = date;
                    if (issuedBy != null) revision.IssuedBy = issuedBy;
                    if (issuedTo != null) revision.IssuedTo = issuedTo;
                }
                resultRevisionId = revision.Id.GetIdValue();

                XYZ depth = SheetRevDepth(view);
                foreach (double[] r in rects)
                {
                    double u0 = Math.Min(r[0], r[2]), u1 = Math.Max(r[0], r[2]);
                    double v0 = Math.Min(r[1], r[3]), v1 = Math.Max(r[1], r[3]);
                    XYZ[] corners =
                    {
                        SheetRevToModel(view, u0, v0, depth),
                        SheetRevToModel(view, u1, v0, depth),
                        SheetRevToModel(view, u1, v1, depth),
                        SheetRevToModel(view, u0, v1, depth)
                    };

                    var curves = new List<Curve>();
                    for (int k = 0; k < 4; k++)
                        curves.Add(Line.CreateBound(corners[k], corners[(k + 1) % 4]));

                    RevisionCloud cloud = RevisionCloud.Create(doc, view, revision.Id, curves);
                    createdIds.Add(cloud.Id.GetIdValue());
                }

                TransactionHelper.CommitOrThrow(t);
            }

            return new
            {
                DryRun = false,
                View = view.Name,
                RevisionId = resultRevisionId,
                Revision = revisionLabel,
                CloudCount = createdIds.Count,
                CloudIds = createdIds
            };
        }

        /// <summary>
        /// 在指定修訂的每個雲形線右上角外側加文字＋直線引線；文字依雲形線所在圖紙的圖號取 notes。
        /// 雲形線「備註」已有內容者視為已標註而略過；標註後會把說明寫入備註作為記號。
        /// dryRun 預設 true。
        /// </summary>
        private object AnnotateRevisionClouds(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = SheetRevIsDryRun(parameters);

            IdType revisionIdValue = parameters["revisionId"]?.Value<IdType>() ?? 0;
            Revision revision = doc.GetElement(revisionIdValue.ToElementId()) as Revision;
            if (revision == null)
                throw new Exception($"找不到修訂 {revisionIdValue}。用 list_revisions 查。");

            string textTypeName = parameters["textTypeName"]?.Value<string>();
            TextNoteType textType = SheetRevFindTextType(doc, textTypeName);
            if (textType == null)
                throw new Exception(string.IsNullOrWhiteSpace(textTypeName)
                    ? "專案裡沒有任何文字類型。"
                    : $"找不到文字類型「{textTypeName}」。");

            double offsetMm = parameters["offsetMm"]?.Value<double>() ?? 4;

            var notes = new Dictionary<string, string>();
            JObject notesObject = parameters["notes"] as JObject;
            if (notesObject != null)
            {
                foreach (JProperty p in notesObject.Properties())
                    notes[p.Name] = p.Value.Type == JTokenType.Null ? "" : (p.Value.Value<string>() ?? "");
            }
            if (notes.Count == 0)
                throw new Exception("需要 notes（{圖號: 說明}）。");

            // 視圖 → 所在圖紙的圖號（一個視圖只會放在一張圖紙上）
            var viewToSheetNumber = new Dictionary<IdType, string>();
            foreach (Viewport vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
            {
                ViewSheet host = doc.GetElement(vp.SheetId) as ViewSheet;
                IdType key = vp.ViewId.GetIdValue();
                if (host != null && !viewToSheetNumber.ContainsKey(key))
                    viewToSheetNumber[key] = host.SheetNumber;
            }

            List<RevisionCloud> clouds = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_RevisionClouds)
                .WhereElementIsNotElementType()
                .OfType<RevisionCloud>()
                .Where(c => c.RevisionId == revision.Id)
                .ToList();

            var plan = new List<SheetRevCloudPlanItem>();
            var skipped = new List<string>();

            foreach (RevisionCloud cloud in clouds)
            {
                View ownerView = doc.GetElement(cloud.OwnerViewId) as View;
                if (ownerView == null) continue;

                Parameter comment = cloud.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (comment != null && !string.IsNullOrWhiteSpace(comment.AsString()))
                {
                    skipped.Add($"{ownerView.Name}：已標註過");
                    continue;
                }

                string sheetNumber = null;
                ViewSheet asSheet = ownerView as ViewSheet;
                if (asSheet != null)
                    sheetNumber = asSheet.SheetNumber;
                else
                    viewToSheetNumber.TryGetValue(ownerView.Id.GetIdValue(), out sheetNumber);

                if (sheetNumber == null)
                {
                    skipped.Add($"{ownerView.Name}：視圖未放在圖紙上");
                    continue;
                }

                string note;
                if (!notes.TryGetValue(sheetNumber, out note) || string.IsNullOrEmpty(note))
                {
                    skipped.Add($"{sheetNumber}（{ownerView.Name}）：圖號不在 notes 清單");
                    continue;
                }

                BoundingBoxXYZ box = cloud.get_BoundingBox(ownerView);
                if (box == null)
                {
                    skipped.Add($"{ownerView.Name}：取不到雲形線外框");
                    continue;
                }

                plan.Add(new SheetRevCloudPlanItem { Cloud = cloud, View = ownerView, Note = note, Box = box });
            }

            if (dryRun)
            {
                return new
                {
                    DryRun = true,
                    Revision = revision.Description,
                    TextType = textType.Name,
                    CloudCount = clouds.Count,
                    ToAnnotateCount = plan.Count,
                    Items = plan.Select(p => new
                    {
                        CloudId = p.Cloud.Id.GetIdValue(),
                        View = p.View.Name,
                        Note = p.Note
                    }).ToList(),
                    Skipped = skipped,
                    Message = "預檢完成，尚未修改模型。確認後帶 dryRun=false 執行。"
                };
            }

            var created = new List<object>();

            using (Transaction t = TransactionHelper.Begin(doc, "MCP 雲形線變更標註"))
            {
                t.Start();

                foreach (SheetRevCloudPlanItem item in plan)
                {
                    View v = item.View;
                    int scale = v is ViewSheet ? 1 : Math.Max(1, v.Scale);
                    XYZ right = v.RightDirection;
                    XYZ up = v.UpDirection;
                    XYZ diagonal = item.Box.Max - item.Box.Min;

                    XYZ[] candidates =
                    {
                        item.Box.Min,
                        item.Box.Max,
                        item.Box.Min + right * diagonal.DotProduct(right),
                        item.Box.Min + up * diagonal.DotProduct(up)
                    };
                    XYZ corner = candidates
                        .OrderByDescending(p => p.DotProduct(right) + p.DotProduct(up))
                        .First();

                    double offset = offsetMm * scale / SheetRevMmPerFoot;
                    TextNote textNote = TextNote.Create(
                        doc, v.Id, corner + right * offset + up * offset * 2, item.Note, textType.Id);

                    Leader leader = textNote.AddLeader(TextNoteLeaderTypes.TNLT_STRAIGHT_L);
                    leader.End = corner;

                    Parameter comment = item.Cloud.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                    if (comment != null && !comment.IsReadOnly) comment.Set(item.Note);

                    created.Add(new
                    {
                        CloudId = item.Cloud.Id.GetIdValue(),
                        TextNoteId = textNote.Id.GetIdValue(),
                        View = v.Name
                    });
                }

                TransactionHelper.CommitOrThrow(t);
            }

            return new
            {
                DryRun = false,
                Revision = revision.Description,
                AnnotatedCount = created.Count,
                Items = created,
                Skipped = skipped
            };
        }

        /// <summary>
        /// 把修正說明寫進各圖紙圖框的「修訂內容」欄（新增 TextNote，自動換行）。
        /// 寫入位置由 titleBlocks 參數提供：{ 圖框類型名: { x, y, dy, chars, maxLines } }（mm，相對圖框插入點）。
        /// 修訂欄已有文字、圖框類型沒設定座標、或超過行數上限的圖紙會略過並說明原因。dryRun 預設 true。
        /// </summary>
        private object WriteRevisionNotes(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = SheetRevIsDryRun(parameters);

            string textTypeName = parameters["textTypeName"]?.Value<string>();
            TextNoteType textType = SheetRevFindTextType(doc, textTypeName);
            if (textType == null)
                throw new Exception(string.IsNullOrWhiteSpace(textTypeName)
                    ? "專案裡沒有任何文字類型。"
                    : $"找不到文字類型「{textTypeName}」。");

            var slots = new Dictionary<string, SheetRevTitleBlockSlot>();
            JObject slotObject = parameters["titleBlocks"] as JObject;
            if (slotObject != null)
            {
                foreach (JProperty p in slotObject.Properties())
                {
                    JObject o = p.Value as JObject;
                    if (o == null) continue;
                    var slot = new SheetRevTitleBlockSlot
                    {
                        X = o["x"]?.Value<double>() ?? 119,
                        Y = o["y"]?.Value<double>() ?? 42.5,
                        Dy = o["dy"]?.Value<double>() ?? 9.8,
                        Chars = o["chars"]?.Value<int>() ?? 18,
                        MaxLines = o["maxLines"]?.Value<int>() ?? 3
                    };
                    if (slot.Chars < 1 || slot.MaxLines < 1 || slot.Dy <= 0)
                        throw new Exception($"titleBlocks「{p.Name}」的 chars、maxLines 必須 ≥ 1，dy 必須 > 0。");
                    slots[p.Name] = slot;
                }
            }
            if (slots.Count == 0)
                throw new Exception("需要 titleBlocks（{圖框類型名: {x, y, dy, chars, maxLines}}，mm，相對圖框插入點）。圖框類型名可用 get_titleblocks 查。");

            JArray items = (parameters["items"] as JArray) ?? new JArray();
            if (items.Count == 0)
                throw new Exception("需要 items（[{sheetNumber, text}]）。");

            Dictionary<string, ViewSheet> map = SheetRevSheetsByNumber(doc);
            var plan = new List<SheetRevNotePlanItem>();
            var skipped = new List<string>();

            foreach (JToken token in items)
            {
                string number = token["sheetNumber"]?.Value<string>() ?? "";
                string text = token["text"]?.Value<string>() ?? "";

                ViewSheet sheet;
                if (!map.TryGetValue(number, out sheet))
                {
                    skipped.Add($"{number}：找不到圖紙");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(text))
                {
                    skipped.Add($"{number}：text 是空的");
                    continue;
                }

                FamilyInstance titleBlock = new FilteredElementCollector(doc, sheet.Id)
                    .OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .WhereElementIsNotElementType()
                    .FirstOrDefault() as FamilyInstance;
                if (titleBlock == null)
                {
                    skipped.Add($"{number}：沒有圖框");
                    continue;
                }

                string typeName = SheetRevTypeName(doc.GetElement(titleBlock.GetTypeId()));
                SheetRevTitleBlockSlot slot;
                if (!slots.TryGetValue(typeName, out slot))
                {
                    skipped.Add($"{number}：圖框「{typeName}」未設定座標（請在 titleBlocks 加上這個類型）");
                    continue;
                }

                LocationPoint location = titleBlock.Location as LocationPoint;
                XYZ origin = location != null ? location.Point : XYZ.Zero;

                // 修訂欄範圍內已有文字就不重複寫
                double x0 = origin.X + (slot.X - 7) / SheetRevMmPerFoot;
                double x1 = origin.X + (slot.X + slot.Chars * 4.5) / SheetRevMmPerFoot;
                double y1 = origin.Y + (slot.Y + 3.5) / SheetRevMmPerFoot;
                double y0 = origin.Y + (slot.Y - slot.Dy * slot.MaxLines) / SheetRevMmPerFoot;

                TextNote existing = new FilteredElementCollector(doc, sheet.Id)
                    .OfClass(typeof(TextNote))
                    .Cast<TextNote>()
                    .FirstOrDefault(n => n.Coord.X >= x0 && n.Coord.X <= x1 && n.Coord.Y >= y0 && n.Coord.Y <= y1);
                if (existing != null)
                {
                    skipped.Add($"{number}：修訂欄已有文字「{existing.Text.Trim()}」");
                    continue;
                }

                List<string> lines = SheetRevWrap(text, slot.Chars);
                if (lines.Count > slot.MaxLines)
                {
                    skipped.Add($"{number}：換行後 {lines.Count} 行，超過上限 {slot.MaxLines} 行");
                    continue;
                }

                plan.Add(new SheetRevNotePlanItem { Sheet = sheet, Origin = origin, Slot = slot, Lines = lines });
            }

            if (dryRun)
            {
                return new
                {
                    DryRun = true,
                    TextType = textType.Name,
                    ToWriteCount = plan.Count,
                    ToWrite = plan.Select(p => new
                    {
                        SheetNumber = p.Sheet.SheetNumber,
                        Lines = p.Lines
                    }).ToList(),
                    Skipped = skipped,
                    Message = "預檢完成，尚未修改模型。確認後帶 dryRun=false 執行。"
                };
            }

            int noteCount = 0;

            using (Transaction t = TransactionHelper.Begin(doc, "MCP 圖框修正說明"))
            {
                t.Start();

                foreach (SheetRevNotePlanItem item in plan)
                {
                    for (int i = 0; i < item.Lines.Count; i++)
                    {
                        var position = new XYZ(
                            item.Origin.X + item.Slot.X / SheetRevMmPerFoot,
                            item.Origin.Y + (item.Slot.Y - item.Slot.Dy * i) / SheetRevMmPerFoot,
                            0);
                        TextNote.Create(doc, item.Sheet.Id, position, item.Lines[i], textType.Id);
                        noteCount++;
                    }
                }

                TransactionHelper.CommitOrThrow(t);
            }

            return new
            {
                DryRun = false,
                TextType = textType.Name,
                SheetCount = plan.Count,
                TextNoteCount = noteCount,
                Skipped = skipped
            };
        }

        #endregion
    }
}
