import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * DWG 翻模稽核工具：以 DWG 為基準，檢查 create_columns_from_dwg / create_beams_from_dwg /
 * create_grids_from_dwg 建出來的柱、樑、網格線是否齊全且正確。
 *
 * 對應 C# 端 handler: MCP/Core/DwgAuditExecutor.cs
 * 比對核心: bridge/python/skills/dwg_audit_worker.py（ezdxf 獨立讀原始 DXF/DWG，不共用翻模工具的萃取程式）
 * 對應 CommandExecutor.cs case: audit_dwg_import
 */
export const dwgAuditTools: Tool[] = [
    {
        name: "audit_dwg_import",
        description:
            "以 DWG 為基準稽核柱、樑、網格線的翻模結果。" +
            "用獨立的 ezdxf 萃取器重讀目前平面視圖中連結 CAD 的原始檔，" +
            "和本樓層、CAD 範圍內的結構柱／建築柱、結構樑、網格線逐一配對，列出缺漏、多出、位置偏差、尺寸不符、寬深對調、型別或軸號不符。" +
            "不修改模型；差異寫成 issues.csv（每列帶 DXF handle、ElementId 與空白 verdict 欄供人工判定）。\n" +
            "前置：CAD 須以「連結」加入（匯入的讀不到原始檔）；本機要有 Python 3 與 ezdxf（py -3 -m pip install ezdxf），" +
            "DWG 另需 ODA File Converter，DXF 不需要。\n" +
            "判讀：回傳 summary 每類附「dwg N、revit M、paired K」分母；outcome 為 audited 才可逐筆判讀。" +
            "outcome 為 failed 表示某類萃取到 0 個（多半是圖層名給錯，layersAvailable 有圖層清單）；" +
            "為 withheld 表示 CAD 連結疑似錯位，逐筆差異不輸出，先修正連結位置。",
        inputSchema: {
            type: "object",
            properties: {
                columnLayer: {
                    type: "string",
                    description: "柱輪廓圖層（與 create_columns_from_dwg 的 layerName 相同）。三個構件圖層至少給一個，沒給的那類標記「未稽核」",
                },
                beamLayer: {
                    type: "string",
                    description: "樑輪廓（雙線）圖層",
                },
                gridLayer: {
                    type: "string",
                    description: "網格線圖層",
                },
                columnTextLayer: {
                    type: "string",
                    description: "（選填）柱號文字圖層；給了才比對柱號與型別名",
                },
                beamTextLayer: {
                    type: "string",
                    description: "（選填）樑號文字圖層；給了才比對樑號與型別名",
                },
                gridTextLayer: {
                    type: "string",
                    description: "（選填）軸號泡泡文字圖層；給了才比對軸號與 Grid 名稱",
                },
                cadId: {
                    type: "number",
                    description: "（選填）CAD 連結的 ElementId。視圖內只有一支連結時可省略；有多支時必填，否則報錯並列出可選的 id",
                },
                elementIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "（選填）只稽核這些 ElementId 的柱、樑、網格線；省略則收本樓層、CAD 範圍內全部",
                },
                outputDir: {
                    type: "string",
                    description: "（選填）issues.csv 與 input.json 的輸出資料夾；預設 文件\\RevitMCP\\dwg-audit\\<時間>",
                },
                unitScaleMm: {
                    type: "number",
                    description: "（選填）每個圖面單位等於幾 mm，用來覆寫 $INSUNITS；省略時依 $INSUNITS，無單位時自動試 mm/cm/m",
                },
            },
        },
    },
    {
        name: "export_dwg_size_table",
        description:
            "把連結 CAD 上的結構尺寸表轉成 CSV，供人審核後給翻模用。" +
            "讀目前平面視圖中連結 CAD 的尺寸表圖層（「編號／尺寸」表頭，柱／大梁／小梁三區；認得逗號清單、a1~a4 範圍、「其餘 X開頭」、" +
            "逗號結尾接下一列、「單位：cm」），輸出一編號一列的 CSV（類別,編號,寬mm,深mm,來源；範圍展開、「其餘」保留一列）。" +
            "不修改模型。回傳 rows、unit、skipped（略過的基礎／板厚等區段）與 unparsed（讀不懂的列，要人看）。\n" +
            "流程：匯出 → 人打開 CSV 核對、補上表上漏列的編號（例：大梁,WG3,600,900,人工補）→ " +
            "把 CSV 路徑交給 create_columns_from_dwg / create_beams_from_dwg 的 sizeTableCsv。\n" +
            "已存在的 CSV 預設不覆寫（可能已被人補過），確定要重匯出才給 overwrite=true。DWG 需要 ODA File Converter，DXF 不需要。",
        inputSchema: {
            type: "object",
            properties: {
                tableLayer: {
                    type: "string",
                    description: "尺寸表所在的 CAD 圖層，例如 K-尺寸表",
                },
                cadId: {
                    type: "number",
                    description: "（選填）CAD 連結的 ElementId；視圖內只有一支連結時可省略",
                },
                outputPath: {
                    type: "string",
                    description: "（選填）CSV 輸出完整路徑；預設 文件\\RevitMCP\\size-tables\\<CAD 檔名>.csv",
                },
                overwrite: {
                    type: "boolean",
                    description: "（選填）CSV 已存在時是否覆寫，預設 false（避免蓋掉人工修改）",
                },
            },
            required: ["tableLayer"],
        },
    },
];
