/**
 * 圖紙 PDF 批次匯出與修訂（Revision）工具
 *
 * 移植自 Rirychh/revit-mcp（https://github.com/Rirychh/revit-mcp，MIT，© 2026 Rita (Rirychh)）的
 * revit_export_sheets_pdf / revit_list_revisions / revit_add_revision_clouds /
 * revit_annotate_revision_clouds / revit_write_revision_notes。
 * 完整授權聲明見 MCP/Core/Commands/CommandExecutor.SheetRevision.cs 檔頭。
 *
 * 與原作的差異：
 *   - 預檢參數由 apply（預設 false）改為 dryRun（預設 true），與本專案其他寫入工具一致。
 *   - write_revision_notes 不讀 naming.json，圖框修訂欄座標一律由 titleBlocks 參數傳入。
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";

const DRY_RUN_DESCRIPTION =
    "預設 true：只回傳計畫，不改模型也不寫檔。確認清單無誤後才帶 false 執行。";

export const expRevisionPdfTools: Tool[] = [
    {
        name: "export_sheets_pdf",
        description:
            "依圖號批次輸出 PDF，每張圖紙一個檔。檔名為「圖號{separator}圖名.pdf」，檔名不合法的字元會換成底線。使用 Revit 原生 PDF 匯出（Revit 2022+），套用各圖紙自己的紙張尺寸。已存在的檔案預設略過（overwrite=false）。張數多時可能需要數分鐘，建議分批。只寫外部檔案，不修改 Revit 模型。",
        inputSchema: {
            type: "object",
            properties: {
                sheetNumbers: {
                    type: "array",
                    items: { type: "string" },
                    description: "要輸出的圖號清單（可先用 get_all_sheets 查）",
                },
                folder: {
                    type: "string",
                    description: "輸出資料夾的絕對路徑（可為網路路徑）；不存在時會在實際執行時建立",
                },
                separator: {
                    type: "string",
                    description: "圖號與圖名之間的分隔字元，預設 \"_\"",
                    default: "_",
                },
                overwrite: {
                    type: "boolean",
                    description: "檔案已存在時是否覆寫，預設 false（略過並回報）",
                    default: false,
                },
                dryRun: { type: "boolean", description: DRY_RUN_DESCRIPTION, default: true },
            },
            required: ["sheetNumbers", "folder"],
        },
    },
    {
        name: "list_revisions",
        description:
            "列出專案所有修訂（Revision）。回傳每筆的 ElementId、順序、描述、日期、發佈者、發佈對象、是否已發佈，以及掛在該修訂下的雲形線數量。",
        inputSchema: { type: "object", properties: {} },
    },
    {
        name: "create_revision_clouds",
        description:
            "在圖紙或 2D 視圖畫矩形修訂雲形線。雲形線掛到既有修訂（revisionId，用 list_revisions 查）或新建一筆修訂（newRevision）；兩者擇一。已發佈的修訂不能再加雲形線。座標為視圖平面 mm：u 向右、v 向上，以視圖原點為準；在圖紙上就是圖紙 mm。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "圖紙或 2D 視圖的 Element ID（不可為視圖樣板或 3D 視圖）" },
                rectsUv: {
                    type: "array",
                    items: {
                        type: "array",
                        items: { type: "number" },
                        minItems: 4,
                        maxItems: 4,
                        description: "[u0, v0, u1, v1]（視圖平面座標 mm）",
                    },
                    minItems: 1,
                    description: "要畫雲形線的矩形清單",
                },
                revisionId: { type: "number", description: "既有修訂的 Element ID（與 newRevision 二擇一）" },
                newRevision: {
                    type: "object",
                    properties: {
                        description: { type: "string", description: "修訂描述（必填）" },
                        date: { type: "string", description: "修訂日期（文字，選填）" },
                        issuedBy: { type: "string", description: "發佈者（選填）" },
                        issuedTo: { type: "string", description: "發佈對象（選填）" },
                    },
                    required: ["description"],
                    description: "新建一筆修訂並把雲形線掛上去（與 revisionId 二擇一）",
                },
                dryRun: { type: "boolean", description: DRY_RUN_DESCRIPTION, default: true },
            },
            required: ["viewId", "rectsUv"],
        },
    },
    {
        name: "annotate_revision_clouds",
        description:
            "在指定修訂的每個雲形線右上角外側加文字與直線引線。文字內容依雲形線所在圖紙的圖號從 notes 取得；視圖沒放在圖紙上、或圖號不在 notes 裡的雲形線會略過並說明原因。雲形線「備註」已有內容者視為已標註而略過；標註後會把說明寫入備註作為記號，重跑不會重複標註。",
        inputSchema: {
            type: "object",
            properties: {
                revisionId: { type: "number", description: "修訂的 Element ID（用 list_revisions 查）" },
                notes: {
                    type: "object",
                    additionalProperties: { type: "string" },
                    description: "{圖號: 說明文字}",
                },
                textTypeName: {
                    type: "string",
                    description: "文字類型名稱；省略時用專案第一個文字類型，有指定但找不到會報錯",
                },
                offsetMm: {
                    type: "number",
                    description: "文字離雲形線角點的圖面距離（mm），預設 4",
                    default: 4,
                },
                dryRun: { type: "boolean", description: DRY_RUN_DESCRIPTION, default: true },
            },
            required: ["revisionId", "notes"],
        },
    },
    {
        name: "write_revision_notes",
        description:
            "把修正說明寫進各圖紙圖框的「修訂內容」欄。做法是在圖紙上新增文字註記（TextNote），依欄寬自動換行並優先在「、，；」處斷行。寫入位置由 titleBlocks 提供：每種圖框類型一組座標（mm，相對圖框插入點）。修訂欄範圍內已有文字、圖框類型沒設定座標、或換行後超過行數上限的圖紙會略過並說明原因。",
        inputSchema: {
            type: "object",
            properties: {
                items: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            sheetNumber: { type: "string", description: "圖號" },
                            text: { type: "string", description: "要寫入修訂欄的說明文字" },
                        },
                        required: ["sheetNumber", "text"],
                    },
                    minItems: 1,
                    description: "要寫入的圖紙與說明清單",
                },
                titleBlocks: {
                    type: "object",
                    additionalProperties: {
                        type: "object",
                        properties: {
                            x: { type: "number", description: "第一行文字的 X（mm，相對圖框插入點）" },
                            y: { type: "number", description: "第一行文字的 Y（mm，相對圖框插入點）" },
                            dy: { type: "number", description: "行距（mm），往下遞減" },
                            chars: { type: "number", description: "每行可容納的全形字數（半形字算 0.6 格）" },
                            maxLines: { type: "number", description: "修訂欄最多幾行" },
                        },
                        required: ["x", "y", "dy", "chars", "maxLines"],
                    },
                    description:
                        "{圖框類型名: {x, y, dy, chars, maxLines}}。圖框類型名可用 get_titleblocks 查（取 Name 欄位）",
                },
                textTypeName: {
                    type: "string",
                    description: "文字類型名稱；省略時用專案第一個文字類型，有指定但找不到會報錯",
                },
                dryRun: { type: "boolean", description: DRY_RUN_DESCRIPTION, default: true },
            },
            required: ["items", "titleBlocks"],
        },
    },
];
