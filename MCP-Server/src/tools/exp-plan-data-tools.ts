// 實驗性收編（wave H6，2026-12-22）：@jw1210 fork 的 PDF 平面轉 Revit（preview_plan_data／create_floor_from_plan_data）。
// 方法：domain/pdf-plan-to-model.md。未經本專案 Revit 實機驗證，只在 REVIT_MCP_EXPERIMENTAL=1 時註冊。
import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * PDF 平面轉 Revit：AI 讀平面圖寫成 plan_data.json，這兩支工具檢查並一次建好一整層。
 * 方法與規則：domain/pdf-plan-to-model.md；格式與疊圖預覽：scripts/plan_data/。
 */

const planSource = {
    planDataPath: {
        type: "string",
        description: "plan_data.json 的完整路徑（UTF-8）。與 planData 擇一；一般用這個，JSON 放在案子資料夾的 PDF 旁邊",
    },
    planData: {
        type: "object",
        description: "直接傳入 plan_data 物件（與 planDataPath 擇一）。格式見 scripts/plan_data/plan_data.schema.json",
    },
    levelName: {
        type: "string",
        minLength: 1,
        description: "樓層名稱（選填）。給了就蓋過 JSON 的 level；兩者都沒有時用目前樓層平面的樓層。名稱需與 Revit 完全相同，找不到就報錯，不會改用別的樓層",
    },
};

export const expPlanDataTools: Tool[] = [
    {
        name: "preview_plan_data",
        description:
            "檢查 plan_data.json（AI 讀 PDF 平面圖寫出的軸網、柱、牆、門窗、樓板、房間座標，mm）並對照目前專案，不改模型、不開交易。" +
            "回傳：正規化後各類構件數、收點與 T 形接頭、略過的項目、尺寸衝突、推測構件（risks）；每個圖面代號要用的專案類型與來源（typeResolution）；" +
            "unresolvedTypes＝type_map 沒對到、專案也沒有同名的類型，附厚度／寬度最接近的建議（suggestions），建議要讓使用者選過再寫進 JSON 的 type_map，不可自行採用。" +
            "unresolvedTypes 為空、使用者看過疊圖預覽之後，才呼叫 create_floor_from_plan_data。方法見 domain/pdf-plan-to-model.md。",
        inputSchema: {
            type: "object",
            properties: { ...planSource },
        },
    },
    {
        name: "create_floor_from_plan_data",
        description:
            "依 plan_data.json 一次建好一整層：軸網、柱、牆（中心線定位）、門窗（窗依 sill_height_mm 設窗台高）、樓板、房間與房間標籤。" +
            "每個構件各自一筆交易，失敗或 Revit 報錯的那一個回滾並列在 skipped，其餘保留；全部包在一個交易群組，Revit 裡按一次復原（Ctrl+Z）整層撤銷。" +
            "類型一律照 type_map 或專案內完全同名的類型；有任何對不上就整批不建並列出（先用 preview_plan_data 看建議、請使用者選定寫進 type_map）。" +
            "樓層必須已存在，不會自動新增。dryRun 預設 true：只回報會建什麼，不改模型；使用者同意後才傳 dryRun=false。" +
            "回傳 created（元件 Id）、skipped（原因）、rooms（模型面積與圖面 area_m2 比對）、windows（讀回的窗台高）。方法見 domain/pdf-plan-to-model.md。",
        inputSchema: {
            type: "object",
            properties: {
                ...planSource,
                dryRun: {
                    type: "boolean",
                    default: true,
                    description: "true（預設）只檢查並回報會建什麼；false 才真的建",
                },
            },
        },
    },
];
