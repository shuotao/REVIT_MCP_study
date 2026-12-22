// 實驗性收編（wave H6，2026-12-22）：@jw1210 fork 的 create_section_by_line（依平面線段建立剖面）。
// 未經本專案 Revit 實機驗證，只在 REVIT_MCP_EXPERIMENTAL=1 時註冊。C# 端：MCP/Core/Commands/CommandExecutor.SectionByLine.cs。
import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const expSectionByLineTools: Tool[] = [
    {
        name: "create_section_by_line",
        title: "依平面線段建立剖面",
        description:
            "依平面上一條線段（startMm→endMm，世界座標＝內部原點，mm）建立剖面視圖，不必貼著牆：剖切面就在這條線上，" +
            "lookSide=left 看沿 start→end 走時的左手邊（視圖裡 start 在左、end 在右），right 看右手邊（end 在左、start 在右）。" +
            "zMinMm/zMaxMm＝裁剪框上下（世界 Z，mm），depthMm＝視景深度（從剖切面往看的方向，預設 1000），extendMm＝裁剪框左右各多留。" +
            "likeViewId 給一個既有剖面時，沿用它的剖面類型、視圖樣板、比例，copyParameters 可再複製它的指定參數（例如分組參數）；" +
            "viewTemplateId / viewFamilyTypeId / scale / parameterOverrides 可個別覆寫（viewTemplateId 給 0 = 不套樣板）。" +
            "建議先 dryRun:true 把方向、範圍給使用者確認；實建後回傳 readBack（視圖實際方向與裁剪框世界座標）供驗證。",
        inputSchema: {
            type: "object",
            properties: {
                startMm: {
                    type: "object",
                    properties: { x: { type: "number" }, y: { type: "number" } },
                    required: ["x", "y"],
                    description: "剖面線起點（世界座標 mm）",
                },
                endMm: {
                    type: "object",
                    properties: { x: { type: "number" }, y: { type: "number" } },
                    required: ["x", "y"],
                    description: "剖面線終點（世界座標 mm）",
                },
                lookSide: { type: "string", enum: ["left", "right"], description: "看哪一側（沿 start→end 走時的左手或右手），預設 left" },
                zMinMm: { type: "number", description: "裁剪框底（世界 Z，mm）" },
                zMaxMm: { type: "number", description: "裁剪框頂（世界 Z，mm）" },
                depthMm: { type: "number", description: "視景深度（mm），預設 1000" },
                extendMm: { type: "number", description: "裁剪框左右各多留（mm），預設 0" },
                viewName: { type: "string", description: "視圖名稱（不能跟既有的重複）" },
                likeViewId: { type: "number", description: "照樣剖面視圖 ID（沿用剖面類型、視圖樣板、比例）" },
                viewFamilyTypeId: { type: "number", description: "剖面類型 ID（選填，覆寫 likeViewId 的）" },
                viewTemplateId: { type: "number", description: "視圖樣板 ID（選填；0 = 不套樣板）" },
                scale: { type: "number", description: "比例（如 50 = 1:50），選填" },
                copyParameters: { type: "array", items: { type: "string" }, description: "從 likeViewId 複製的參數名稱，例如 [\"FU_專案視圖\"]" },
                parameterOverrides: { type: "object", description: "直接指定的視圖參數 {名稱: 值}" },
                dryRun: { type: "boolean", description: "true＝只回報方向與範圍，不建立。預設 false" },
            },
            required: ["startMm", "endMm", "zMinMm", "zMaxMm", "viewName"],
        },
    },
];
