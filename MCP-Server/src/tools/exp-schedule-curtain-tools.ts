/**
 * 實驗性工具：明細表修改、帷幕嵌板樓層同步。
 * 收編自 fork（作者 ChimingLu），尚未經本專案 Revit 實機驗證。
 * 註冊位置：index.ts 的 EXPERIMENTAL_MODULES（需 REVIT_MCP_EXPERIMENTAL=1）。
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const expScheduleCurtainTools: Tool[] = [
    {
        name: "modify_view_schedule",
        description: "修改既有明細表的欄位、格式、排序群組與篩選。可加入／移除欄位、改欄位標題、隱藏、對齊、加總、數字格式（單位、精度、不顯示單位符號）、欄位順序、排序／群組、篩選、逐項列舉、總計、包含連結檔、改名。只傳 scheduleId／scheduleName 不帶其他參數時為唯讀，回傳目前定義。欄位以參數名稱比對，找不到再比對欄位標題；不在表上的欄位會自動加入。sortGroupFields 與 filters 有傳就整組取代（空陣列＝清除）。全部在一個交易內完成，可用 Ctrl+Z 復原。",
        inputSchema: {
            type: "object",
            properties: {
                scheduleId: { type: "number", description: "明細表 ElementId（建議；由 list_schedules 取得）" },
                scheduleName: { type: "string", description: "明細表名稱；先完全比對，再部分比對（部分比對到多張會報錯）" },
                rename: { type: "string", description: "新名稱" },
                addFields: { type: "array", items: { type: "string" }, description: "要加入的欄位（參數名稱）" },
                removeFields: { type: "array", items: { type: "string" }, description: "要移除的欄位" },
                fields: {
                    type: "array",
                    description: "逐欄設定；欄位不在表上時自動加入",
                    items: {
                        type: "object",
                        properties: {
                            field: { type: "string", description: "參數名稱或目前的欄位標題" },
                            heading: { type: "string", description: "欄位標題，例如「面積(㎡)」" },
                            hidden: { type: "boolean", description: "是否隱藏（隱藏欄位仍可用於篩選與排序）" },
                            alignment: { type: "string", enum: ["left", "center", "right"], description: "水平對齊" },
                            total: { type: "boolean", description: "是否計算總計" },
                            format: {
                                type: "object",
                                description: "數字格式；useProjectSettings=true 改回專案設定",
                                properties: {
                                    useProjectSettings: { type: "boolean" },
                                    unit: { type: "string", enum: ["mm", "cm", "m", "m2", "m3", "deg"], description: "顯示單位；省略則沿用目前單位" },
                                    accuracy: { type: "number", description: "精度，例如 0.01" },
                                    showUnitSymbol: { type: "boolean", description: "false＝數字不帶單位符號（單位寫在標題）" },
                                },
                            },
                        },
                        required: ["field"],
                    },
                },
                fieldOrder: { type: "array", items: { type: "string" }, description: "列出的欄位依序排到最前面，其餘維持原順序" },
                sortGroupFields: {
                    type: "array",
                    description: "排序／群組，整組取代；欄位名稱字串，或 {field, descending, showHeader, showFooter, showBlankLine}",
                    items: {
                        anyOf: [
                            { type: "string" },
                            {
                                type: "object",
                                properties: {
                                    field: { type: "string" },
                                    descending: { type: "boolean" },
                                    showHeader: { type: "boolean" },
                                    showFooter: { type: "boolean" },
                                    showBlankLine: { type: "boolean" },
                                },
                                required: ["field"],
                            },
                        ],
                    },
                },
                filters: {
                    type: "array",
                    description: "篩選，整組取代；欄位不在表上時自動加入並隱藏。長度數值以 mm 輸入",
                    items: {
                        type: "object",
                        properties: {
                            field: { type: "string" },
                            operator: { type: "string", enum: ["equals", "not_equals", "contains", "not_contains", "begins_with", "greater_than", "less_than", "has_value", "has_no_value"] },
                            value: { type: "string" },
                        },
                        required: ["field", "operator"],
                    },
                },
                itemized: { type: "boolean", description: "是否逐項列舉每個實體" },
                showGrandTotal: { type: "boolean", description: "是否顯示總計" },
                includeLinkedFiles: { type: "boolean", description: "是否包含連結檔中的元素" },
            },
        },
    },
    {
        name: "sync_curtain_panel_host_level",
        description: "把每片帷幕嵌板（含以基本牆充當的嵌板，例如鋁板）所屬帷幕牆的樓層名稱，寫進嵌板上的指定參數（預設「牆樓層」），讓帷幕板明細表可以依樓層分組。帷幕板品類本身沒有樓層欄位。可重跑：值已相同會跳過，模型更新後再執行一次即可同步。預設 dryRun=true 只回報數量；嵌板位於模型群組內時，該共用參數須設為「值可依群組實體變化」，否則會計入 Failed。一般嵌板寫入所屬帷幕牆的樓層，以基本牆充當的嵌板（鋁板等）寫入它自己的底部約束；都不是推算值。",
        inputSchema: {
            type: "object",
            properties: {
                parameterName: { type: "string", description: "要寫入的嵌板參數名稱（文字或樓層類型），預設「牆樓層」" },
                dryRun: { type: "boolean", description: "true（預設）只預覽數量不寫入；false 才實際寫入" },
                includeHostWall: { type: "boolean", description: "是否也把樓層寫到帷幕牆本身的同名參數，預設 false" },
                levelName: { type: "string", description: "只處理底部約束為此樓層的帷幕牆（選填，可用於分批）" },
            },
        },
    },
];
