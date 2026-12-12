import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const textNoteTools: Tool[] = [
    {
        name: "move_text_notes_in_views",
        description:
            "在多個 DraftingView 中，依文字內容子字串搜尋 TextNote 並批次平移。適用於跨圖面統一調整法規文字位置。",
        inputSchema: {
            type: "object",
            properties: {
                textMatch: {
                    type: "string",
                    description:
                        "要搜尋的 TextNote 文字內容（子字串比對，不區分大小寫）",
                },
                deltaXMm: {
                    type: "number",
                    description:
                        "水平位移量（mm），正值向右、負值向左。預設 0",
                },
                deltaYMm: {
                    type: "number",
                    description:
                        "垂直位移量（mm），正值向上、負值向下。預設 0",
                },
                viewNames: {
                    type: "array",
                    items: { type: "string" },
                    description:
                        "只在指定名稱的 DraftingView 中搜尋（選填，不指定則搜尋全部 DraftingView）",
                },
                dryRun: {
                    type: "boolean",
                    description:
                        "設為 true 時僅搜尋並回報結果，不實際移動。預設 false",
                },
            },
            required: ["textMatch"],
        },
    },
    {
        name: "batch_replace_text",
        description:
            "批次文字替換：在全專案（或指定視圖／樓層）把 TextNote 文字、Room 名稱、Room 編號中的 find 換成 replace，例如「客廳 → 臥室」、舊案圖面改新案案名。TextNote 只替換比對到的那一段，其他文字的粗體、底線等格式保留。預設子字串比對、不分大小寫；wholeMatch=true 只換整段文字完全等於 find 的。dryRun=true（預設）只列出每一筆 Before/After 不寫入；確認後以 dryRun=false 在單一交易寫入，Revit 可一次復原。房間編號替換後若撞號會在 Warnings 提醒。圖紙名稱、圖框與專案資訊參數不在範圍內。",
        inputSchema: {
            type: "object",
            properties: {
                find: { type: "string", description: "要找的文字（不可為空）。" },
                replace: { type: "string", description: "換成的文字；空字串＝刪除比對到的文字。" },
                targets: {
                    type: "array",
                    items: { type: "string", enum: ["textNote", "roomName", "roomNumber"] },
                    description: "要替換的對象。省略＝三種都做。",
                },
                wholeMatch: {
                    type: "boolean",
                    description: "true＝整段文字完全等於 find 才換（「客廳」不會動到「客廳走道」）。",
                    default: false,
                },
                matchCase: { type: "boolean", description: "區分英文大小寫。", default: false },
                viewIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "只換這些視圖（含圖紙、製圖視圖）裡的 TextNote。省略＝全專案。不影響 Room。",
                },
                levelNames: {
                    type: "array",
                    items: { type: "string" },
                    description: "只換這些樓層的 Room。省略＝全部樓層。不影響 TextNote。",
                },
                dryRun: {
                    type: "boolean",
                    description: "true（預設）＝只列出 Changes，不寫入。",
                    default: true,
                },
            },
            required: ["find", "replace"],
        },
    },
];
