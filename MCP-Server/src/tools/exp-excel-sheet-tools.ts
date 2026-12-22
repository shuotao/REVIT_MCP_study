import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 實驗性：wave T-A（2026-12-22），依 @Jacky820507 的工具提案 #170、#172 由規格實作（無原始碼）。
 *   - update_excel_cells：回寫使用者既有 .xlsx（不改 Revit 模型），方法見 domain/revit-excel-workbook-update.md
 *   - apply_sheet_renumber_map：依對照表重編圖號（兩階段暫存、可互換），方法見 domain/sheet-renumber-and-placeholder.md
 * 未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1。
 */
export const expExcelSheetTools: Tool[] = [
    {
        name: "update_excel_cells",
        description:
            "把數值寫進使用者「既有」的 .xlsx 活頁簿（不改 Revit 模型、不開 Transaction）。以表頭文字定位欄、以 keyColumn 欄的值定位列。dryRun 預設 true：只回傳逐格預覽 {key, column, cell, oldValue, oldFormula, newValue, changed, status} 與 errors，不改檔；使用者確認後才以 dryRun=false 寫入。規則：只支援 .xlsx（.xls／.xlsm 拒絕）；表頭列＝前 30 列中唯一同時含 keyColumn 與所有目標欄名的一列（欄名比對會去頭尾空白並把連續空白／換行視為一個空格，大小寫視為不同；找不到、多列符合或同列欄名重複都報錯）；key 命中 0 列或多列都是錯誤；同一 key＋欄位在 updates 出現多次也是錯誤；不可改寫鍵值欄本身或合併儲存格的非左上角格；目標格含公式一律拒寫，唯一例外是純常數算式（如 =10+4，不含儲存格參照或函數），會標記 replacesConstantFormula。dryRun=false 時只要有任何一筆錯誤就整批不寫；檔案唯讀、被鎖定（例如正在 Excel 開啟）也拒絕；活頁簿含圖表、樞紐分析表、圖片或其他繪圖物件、內嵌物件、表單控制項、交叉分析篩選器時拒寫（ClosedXML 存檔會無聲遺失這些物件）。寫入前在同資料夾建立 <檔名>.bak-yyyyMMdd-HHmmss.xlsx 備份；存檔後重新開檔回讀比對（目標格值、所有其他格的公式與非公式值），不符即以備份還原。markChanges 預設 true：把有變動的格字色改紅。寫入後不重算公式，依賴的公式結果要在 Excel 開啟後才更新。建議流程：先用 read_excel_tables 確認表頭。",
        inputSchema: {
            type: "object",
            properties: {
                filePath: { type: "string", description: "Excel 檔案絕對路徑（.xlsx）" },
                sheetName: { type: "string", description: "目標工作表名稱" },
                keyColumn: { type: "string", description: "作為列身分的欄的「表頭文字」" },
                updates: {
                    type: "array",
                    minItems: 1,
                    description: "要寫入的儲存格清單",
                    items: {
                        type: "object",
                        properties: {
                            key: { type: "string", description: "keyColumn 欄中的值（定位列；數字鍵值以文字表示，如 \"101\"）" },
                            column: { type: "string", description: "目標欄的表頭文字" },
                            value: { type: ["number", "string"], description: "要寫入的值（數字或字串）" },
                        },
                        required: ["key", "column", "value"],
                    },
                },
                dryRun: { type: "boolean", description: "預設 true：只預覽不改檔。確認後傳 false 才寫入。", default: true },
                markChanges: { type: "boolean", description: "預設 true：寫入時把值有變的格子字色改紅。", default: true },
            },
            required: ["filePath", "sheetName", "keyColumn", "updates"],
        },
    },
    {
        name: "apply_sheet_renumber_map",
        description:
            "依明確的 {sheetId, newNumber} 對照表改寫圖號，包在單一 TransactionGroup（一次 Undo 還原）：第一階段把要改的圖紙先改成暫時號（舊號＋tempSuffix＋隨機碼），第二階段再設成最終號，因此 A↔B 互換也能成功；每個交易與群組都檢查 Committed，任一失敗整批回滾。dryRun 預設 true：只回傳逐筆 舊號→新號、unchanged（新號等於現號，不寫）、衝突與錯誤，不改模型。寫入前檢查（任一成立就完全不寫）：對照表內 sheetId 重複、找不到、newNumber 空白或前後有空白或含 tempSuffix；對照表內目標號重複（含 unchanged 項保留的號碼）；目標號被「不在對照表內」的圖紙佔用（含佔位圖紙，回傳佔用者的 ID、圖號、名稱與是否為佔位圖紙）；專案中已有圖號含 tempSuffix（先前中斷的殘留）。圖號衝突以不分大小寫比對（較嚴格）。建議先用 get_all_sheets（含 IsPlaceholder）取得 sheetId，寫入後再以 get_all_sheets 回讀。",
        inputSchema: {
            type: "object",
            properties: {
                mappings: {
                    type: "array",
                    minItems: 1,
                    description: "Sheets to renumber. Each sheetId may appear once; newNumber must be non-empty.",
                    items: {
                        type: "object",
                        properties: {
                            sheetId: { type: "integer", description: "圖紙的 Element ID（get_all_sheets 的 ElementId）" },
                            newNumber: { type: "string", description: "新圖號" },
                        },
                        required: ["sheetId", "newNumber"],
                    },
                },
                dryRun: { type: "boolean", description: "true (default) previews only; set false to write after reviewing the table.", default: true },
                tempSuffix: {
                    type: "string",
                    description: "Marker appended to temporary numbers; also used to detect residue. Must not appear in legitimate sheet numbers.",
                    default: "__tmp",
                },
            },
            required: ["mappings"],
        },
    },
];
