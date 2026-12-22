import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 實驗性：族群載入與預覽圖（harvest wave H5）。
 * load_family 是兩個 fork 實作的合併版（7alexhuang-ux 的 load_family＋typeNames，CWLIN 的 load_family_from_path：
 * targetProject、status、每個類型的長度參數、放置方式說明）；刻意不註冊 load_family_from_path。
 * export_family_previews 來自 7alexhuang-ux。未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1。
 */
export const expFamilyTools: Tool[] = [
    {
        name: "load_family",
        description:
            "從磁碟上的 .rfa 載入族群到已開啟的專案（Document.LoadFamily，不開族群編輯器）。familyPath 由呼叫端提供絕對路徑。可用 typeNames 只載入指定類型（LoadFamilySymbol）。專案內已有同名族群（Revit 以檔名為族群名）時預設沿用、不視為失敗（status='already_loaded'）；overwrite=true 才從檔案重新載入（status='reloaded'），overwriteParameterValues=true 另外以檔案值覆蓋既有類型參數值（僅在 overwrite=true 時有效）。Revit 判定內容相同未載入時 status='unchanged'。targetProject（標題或完整路徑）指定目標專案，省略時用作用中專案，作用中是族群檔時只有一個開啟專案才自動選用；目標不是作用中文件時預設不切換（activateProject=true 才切換，放置工具都作用在作用中文件；從未存檔的專案無法切換，會列在 Warnings）。回傳 FamilyId、FamilyName、Category、PlacementType（OneLevelBased／OneLevelBasedHosted＝需 hostId／WorkPlaneBased）、HostingBehavior、Symbols（每個類型含 ElementId、Name、IsActive、LengthParams＝類型層級長度參數 mm）。",
        inputSchema: {
            type: "object",
            properties: {
                familyPath: {
                    type: "string",
                    description: ".rfa 族群檔的絕對路徑（由使用者提供）。",
                },
                typeNames: {
                    type: "array",
                    items: { type: "string" },
                    description: "只載入這些類型名稱。省略 = 載入整個族群的所有類型",
                },
                overwrite: {
                    type: "boolean",
                    description: "專案內已有同名族群時是否從檔案重新載入。預設 false＝沿用既有族群",
                    default: false,
                },
                overwriteParameterValues: {
                    type: "boolean",
                    description: "只在 overwrite=true 時有效：以檔案中的類型參數值覆蓋專案既有值。預設 false",
                    default: false,
                },
                targetProject: {
                    type: "string",
                    description: "選填。已開啟專案的標題（有無 .rvt 皆可）或完整路徑。省略時用作用中專案，或唯一開啟的專案",
                },
                activateProject: {
                    type: "boolean",
                    description: "目標專案不是作用中文件時，載入後是否切換過去。預設 false",
                    default: false,
                },
            },
            required: ["familyPath"],
        },
    },
    {
        name: "export_family_previews",
        description:
            "匯出 Revit 族群（.rfa）每個類型的預覽圖：平面、立面、3D（Realistic）各一張 PNG，並在 outputDir 寫 manifest.json。族群以獨立族群文件開啟並於結束後不存檔關閉，不會載入或修改目前專案。單一類型或單一族群失敗只記錄並繼續。適用於在網頁上檢視植栽等族群在 Revit 內的實際樣貌。",
        inputSchema: {
            type: "object",
            properties: {
                familyPaths: {
                    type: "array",
                    items: { type: "string" },
                    description: ".rfa 族群檔的絕對路徑清單",
                },
                outputDir: { type: "string", description: "輸出資料夾（不存在會建立）" },
                pixelSize: { type: "number", default: 800, description: "輸出圖片長邊像素，預設 800" },
                typeFilter: { type: "string", description: "選填；只匯出類型名稱包含此字串的類型" },
            },
            required: ["familyPaths", "outputDir"],
        },
    },
];
