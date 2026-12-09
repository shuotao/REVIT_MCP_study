/**
 * 互動點選工具 — 所有 Profile
 *
 *   pick_points   — 讓使用者在 Revit 作用視圖點位置，回傳 mm 座標
 *   pick_elements — 讓使用者在 Revit 點選元件（單選／多選，可限品類），回傳元件資訊
 *
 * 兩者都會「停在 Revit 等使用者點」：Node 端逾時 300 秒（revit-tools.ts INTERACTIVE_COMMANDS），
 * 等待期間其他 MCP 命令排隊。只讀，不改模型也不改選取集。C# 端：CommandExecutor.Pick.cs。
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";

const WAIT_NOTE =
    "呼叫後會停在 Revit 等使用者點選，最多等 300 秒；呼叫前先告訴使用者要切到 Revit 視窗點什麼。" +
    "等待期間其他 Revit 命令會排隊。使用者按 ESC 取消。逾時後 Revit 仍在點選狀態，之後點的結果不會回傳，請使用者按 ESC 離開。";

export const pickTools: Tool[] = [
    {
        name: "pick_points",
        description:
            "讓使用者在 Revit 作用視圖點選一或多個位置，回傳點的座標（mm，Revit 內部座標，可直接餵給其他吃 mm 座標的工具）。" +
            "用於「在這個封閉區域裡點一下」「從這裡量到那裡」這類需要使用者指定位置的流程。" +
            "需要平面、剖面、立面或製圖視圖（3D 視圖要先設工作平面）。" +
            WAIT_NOTE +
            "回傳 Status：complete（點完）／partial（指定點數前按 ESC，只回傳已點的）／cancelled（一點都沒點）。",
        inputSchema: {
            type: "object",
            properties: {
                count: {
                    type: "integer",
                    minimum: 1,
                    maximum: 100,
                    description: "要點幾個點。省略 = 一直點到使用者按 ESC（最多 100 點）。",
                },
                snap: {
                    type: "boolean",
                    default: true,
                    description: "是否啟用物件鎖點（端點、中點、交點、中心、垂直、最近點等）。",
                },
                prompt: {
                    type: "string",
                    description: "顯示在 Revit 狀態列的提示，例如「請點選要計算面積的房間內部」。程式會自動附上第幾點。",
                },
            },
            required: [],
        },
    },
    {
        name: "pick_elements",
        description:
            "讓使用者在 Revit 點選元件，回傳 Id、名稱、品類、族群／類型、樓層與點選位置（mm）。" +
            "single 點一個就結束；multiple 可連續點或框選，按選項列的「完成」結束。可用 categories 限制只能點某些品類。" +
            "不會改變 Revit 目前的選取集；只想讀使用者「已經選好」的東西請用 get_selected_elements。" +
            WAIT_NOTE,
        inputSchema: {
            type: "object",
            properties: {
                mode: {
                    type: "string",
                    enum: ["single", "multiple"],
                    default: "single",
                    description: "single = 點一個元件；multiple = 點多個，按「完成」結束。",
                },
                categories: {
                    type: "array",
                    items: { type: "string" },
                    description:
                        "只允許點選這些品類。可用內建名稱（OST_Walls 或 Walls）或專案內顯示名稱（牆）。省略 = 不限品類。名稱查不到會直接報錯，可先用 list_categories 查。",
                },
                prompt: {
                    type: "string",
                    description: "顯示在 Revit 狀態列的提示。",
                },
            },
            required: [],
        },
    },
];
