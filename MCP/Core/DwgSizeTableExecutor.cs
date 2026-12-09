using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// export_dwg_size_table：把連結 CAD 上的「結構尺寸表」轉成 CSV，給人審過再交給翻模工具。
    ///
    /// 唯讀：不開 Transaction，只寫外部 CSV。解析在 bridge/python/skills/size_table_worker.py（有單元測試）；
    /// 這裡只負責挑連結、取原始檔路徑、決定輸出位置、啟動 worker。已存在的 CSV 不覆寫，除非 overwrite=true：
    /// 那份檔案可能已經被人補過（實際圖面曾有尺寸表漏列一個梁編號）。
    /// </summary>
    public static class DwgSizeTableExecutor
    {
        const string WorkerName = "size_table_worker.py";
        const int WorkerTimeoutMs = 300000;   // DWG 要先經 ODA 轉檔

        public static object ExportDwgSizeTable(Document doc, JObject p)
        {
            var vp = doc.ActiveView as ViewPlan;
            if (vp == null) throw new Exception("請在平面視圖中執行（要讀視圖內的 CAD 連結）");

            string layer = p["tableLayer"]?.Value<string>()?.Trim();
            if (string.IsNullOrEmpty(layer)) throw new Exception("必須提供 tableLayer（尺寸表所在的圖層）");

            var cad = DwgAuditExecutor.PickCad(doc, vp, p["cadId"]);
            string cadPath = DwgAuditExecutor.GetCadFilePath(doc, cad)
                ?? throw new Exception("讀不到 CAD 連結的原始檔路徑（檔案可能已移動或刪除）");

            string outPath = p["outputPath"]?.Value<string>()?.Trim();
            if (string.IsNullOrEmpty(outPath))
                outPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "RevitMCP", "size-tables", Path.GetFileNameWithoutExtension(cadPath) + ".csv");
            bool overwrite = p["overwrite"]?.Value<bool>() ?? false;

            string worker = DwgAuditExecutor.FindWorker(WorkerName)
                ?? throw new Exception($"找不到 {WorkerName}（DLL 同層、repo 的 bridge/python/skills、%APPDATA%\\RevitMCP 都沒有）");

            string args = $"export \"{cadPath}\" \"{layer}\" \"{outPath}\"" + (overwrite ? " --overwrite" : "");
            var run = PythonWorker.Run(worker, args, WorkerTimeoutMs);

            JObject result;
            try { result = JObject.Parse(run.Stdout); }
            catch (Exception)
            {
                string tail = string.IsNullOrWhiteSpace(run.Stderr) ? run.Stdout : run.Stderr;
                throw new Exception($"worker 沒有回傳 JSON（{run.Python}，exit {run.ExitCode}）：" + (tail ?? "").Trim());
            }
            if (result["success"]?.Value<bool>() != true)
                throw new Exception($"尺寸表匯出失敗（{run.Python}）：" + result["error"]?.Value<string>());

            result["cadId"] = cad.Id.GetIdValue();
            result["cadPath"] = cadPath;
            result["python"] = run.Python;
            result["next"] = "請打開 CSV 核對（尤其 unparsed 與表上漏列的編號），補好後把路徑交給 "
                           + "create_columns_from_dwg / create_beams_from_dwg 的 sizeTableCsv";
            return result;
        }
    }
}
