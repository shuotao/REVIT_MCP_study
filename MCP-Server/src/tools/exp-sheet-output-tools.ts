import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 實驗性：圖紙放置與匯出（harvest wave H5）。
 * place_views_on_sheets 是兩個 fork 實作的合併版（7alexhuang-ux 的批次 placements＋moveExisting，
 * CWLIN 的明細表放置、無座標時依圖框等分、拒絕已放在其他圖紙的視圖）；刻意不註冊單數的 place_views_on_sheet。
 * export_sheets 來自 7alexhuang-ux。未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1。
 */
export const expSheetOutputTools: Tool[] = [
    {
        name: "place_views_on_sheets",
        description:
            "批次將視圖或明細表放到圖紙上（支援多張圖紙）。每筆 placement 為 { viewId, sheetId, xMm?, yMm?, leftMm?, topMm? }：給 xMm/yMm（圖紙座標 mm，需成對）就放在該處；都沒給時，同一張圖紙上未指定位置的視圖會在圖框寬度內由左至右等分、垂直置中；明細表未指定座標時以圖框左上角內縮 leftMm/topMm（預設 15）放置。已在同張圖紙上的視圖預設略過（moveExisting=true 才移動）；已放在其他圖紙的模型視圖會拒絕並說明在哪張圖紙。單筆失敗不影響其他筆。dryRun=true 會實際試放後回滾，只回報結果不改模型。",
        inputSchema: {
            type: "object",
            properties: {
                placements: {
                    type: "array",
                    minItems: 1,
                    maxItems: 300,
                    items: {
                        type: "object",
                        properties: {
                            sheetId: { type: "number", description: "目標圖紙 Element ID" },
                            viewId: { type: "number", description: "要放置的視圖或明細表 Element ID" },
                            xMm: { type: "number", description: "圖紙座標 X（mm）；與 yMm 成對，省略則自動配置" },
                            yMm: { type: "number", description: "圖紙座標 Y（mm）；與 xMm 成對，省略則自動配置" },
                            leftMm: { type: "number", description: "僅明細表：距圖框左緣 mm（未給 xMm/yMm 時使用，預設 15）" },
                            topMm: { type: "number", description: "僅明細表：距圖框上緣 mm（未給 xMm/yMm 時使用，預設 15）" },
                        },
                        required: ["sheetId", "viewId"],
                    },
                    description: "視圖與圖紙的配置清單（最多 300 筆）",
                },
                moveExisting: {
                    type: "boolean",
                    description: "視圖或明細表已在同張圖紙上時，是否移動到指定位置。預設 false（略過）",
                },
                dryRun: {
                    type: "boolean",
                    description: "true = 試放後回滾，只回報會建立／移動／拒絕哪些。預設 false",
                },
            },
            required: ["placements"],
        },
    },
    {
        name: "export_sheets",
        description: "將指定 Revit 圖紙批次匯出為 PDF、DWG，支援依圖紙編號或 Element ID 選取、合併 PDF 與既有 DWG 匯出設定。",
        inputSchema: {
            type: "object",
            properties: {
                outputFolder: { type: "string", description: "輸出資料夾的絕對路徑" },
                sheetIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "要匯出的圖紙 Element ID 清單（與 sheetNumbers 擇一或合併）",
                },
                sheetNumbers: {
                    type: "array",
                    items: { type: "string" },
                    description: "要匯出的圖紙編號清單（與 sheetIds 擇一或合併）",
                },
                formats: {
                    type: "array",
                    items: { type: "string", enum: ["pdf", "dwg"] },
                    description: "輸出格式；預設同時輸出 PDF 與 DWG",
                },
                combinePdf: { type: "boolean", description: "是否合併為單一 PDF。預設 true" },
                combinedPdfName: { type: "string", description: "合併 PDF 檔名；預設 Sheets_Export.pdf" },
                dwgSetupName: { type: "string", description: "Revit 既有 DWG 匯出設定名稱；省略時使用預設設定" },
                overwrite: { type: "boolean", description: "是否覆寫既有同名輸出。預設 false" },
            },
            required: ["outputFolder"],
        },
    },
];
