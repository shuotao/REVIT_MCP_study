/**
 * 視圖樣板篩選器覆寫同步工具
 * 讀取 / 複製視圖樣板中篩選器的投影/表面與切割圖形覆寫
 * 對應 domain/view-template-filter-override-sync.md
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const templateFilterTools: Tool[] = [
    {
        name: "get_template_filter_overrides",
        description: "讀取指定視圖樣板中篩選器的圖形覆寫細節（投影/表面線與填實圖案、切割線與填實圖案、透明度、半色調、可見性）。唯讀，可用於複製前的來源預覽與核對。省略 filterNames 時回傳該樣板所有篩選器。",
        inputSchema: {
            type: "object",
            properties: {
                templateId: {
                    type: "number",
                    description: "視圖樣板的 Element ID（須為 IsTemplate 的視圖，可用 get_view_templates 取得）",
                },
                filterNames: {
                    type: "array",
                    items: { type: "string" },
                    description: "要讀取的篩選器名稱清單（選填，省略則回傳全部）",
                },
            },
            required: ["templateId"],
        },
    },
    {
        name: "copy_template_filter_overrides",
        description: "把來源視圖樣板中指定篩選器的圖形覆寫（投影/表面、切割、可見性）複製到一或多個目標樣板，達到樣板一致化。目標樣板尚未套用該篩選器時會先加入再套覆寫；已套用時依 overwriteExisting 決定覆寫或跳過。支援 dryRun 預覽。限同專案（篩選器與圖案/線型需為同一批 ElementId）。",
        inputSchema: {
            type: "object",
            properties: {
                sourceTemplateId: {
                    type: "number",
                    description: "來源視圖樣板的 Element ID",
                },
                filterNames: {
                    type: "array",
                    items: { type: "string" },
                    description: "要複製的篩選器名稱清單（至少一個）",
                },
                targetTemplateIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "目標視圖樣板的 Element ID 清單（可多個；等於來源者會自動略過）",
                },
                overwriteExisting: {
                    type: "boolean",
                    description: "目標已有同一篩選器時是否覆寫其覆寫值。預設 true",
                    default: true,
                },
                copyVisibility: {
                    type: "boolean",
                    description: "是否一併複製篩選器的可見/隱藏狀態。預設 true",
                    default: true,
                },
                dryRun: {
                    type: "boolean",
                    description: "只回報將新增/覆寫/跳過什麼、不實際寫入。預設 false",
                    default: false,
                },
            },
            required: ["sourceTemplateId", "filterNames", "targetTemplateIds"],
        },
    },
];
