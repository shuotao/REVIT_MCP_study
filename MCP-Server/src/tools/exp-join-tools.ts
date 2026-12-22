import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 實驗性：幾何接合配對 join_elements（寫入）／get_join_status（唯讀）（harvest wave H5）。
 * 合併自 7alexhuang-ux 的 join_elements／get_join_status（相鄰未接合配對的自動接合、成因診斷）與
 * CWLIN 的 join_geometry（明確配對、嚴格驗證、冪等、dryRun 試算後回滾並驗證、提交後逐對驗證）；
 * 刻意不註冊 join_geometry。穩定的 unjoin_element_joins／rejoin_wall_joins／join_element_geometry 不變。
 * 未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1。
 */
export const expJoinTools: Tool[] = [
    {
        name: "get_join_status",
        description:
            "檢查元素配對的幾何接合狀態（唯讀，不開 Transaction）。輸入二擇一：pairs（明確配對，最多 500 對）或 elementIds（兩兩全配對，上限 60 個元素；省略則用目前選取）。逐對回報是否已接合、誰切誰、BoundingBox 間距、階段是否相同、是否有共同材料，並給出「接合了線卻沒消失」的成因判定（未接合／階段不同／材料不同／不共平面屬正常）。",
        inputSchema: {
            type: "object",
            properties: {
                pairs: {
                    type: "array",
                    maxItems: 500,
                    items: {
                        type: "object",
                        properties: {
                            elementIdA: { type: "number", description: "第一個元素的 Element ID" },
                            elementIdB: { type: "number", description: "第二個元素的 Element ID" },
                        },
                        required: ["elementIdA", "elementIdB"],
                    },
                    description: "要檢查的明確配對（與 elementIds 二擇一）",
                },
                elementIds: { type: "array", items: { type: "number" }, description: "要檢查的 Element ID 列表（選填，省略且無 pairs = 目前選取）" },
            },
        },
    },
    {
        name: "join_elements",
        description:
            "對元素做幾何接合 (JoinGeometry)。輸入二擇一：pairs（明確配對 [{elementIdA, elementIdB}]，最多 500 對；任一對無效整批拒絕且不改模型；atomic 預設 true＝任一對失敗整批回滾），或 elementIds／目前選取（上限 60 個元素；只接合『外框相接且尚未接合』的配對，atomic 預設 false＝失敗的配對被略過、其餘照做）。已接合者回報 AlreadyJoined 不重做。dryRun 預設 true：實際接合並提交驗證（AreElementsJoined）後整組回滾並確認回滾，回報 WouldJoin；設 dryRun=false 才實際套用，套用後同樣逐對驗證。單一交易群組，可用 Revit 復原。建議先用 get_join_status 檢查。",
        inputSchema: {
            type: "object",
            properties: {
                pairs: {
                    type: "array",
                    maxItems: 500,
                    items: {
                        type: "object",
                        properties: {
                            elementIdA: { type: "number", description: "第一個元素的 Element ID" },
                            elementIdB: { type: "number", description: "第二個元素的 Element ID" },
                        },
                        required: ["elementIdA", "elementIdB"],
                    },
                    description: "要接合的明確配對（與 elementIds 二擇一）",
                },
                elementIds: { type: "array", items: { type: "number" }, description: "要接合的 Element ID 列表（選填，省略且無 pairs = 目前選取）" },
                atomic: { type: "boolean", description: "任一對失敗是否整批回滾。pairs 模式預設 true，elementIds／選取模式預設 false" },
                dryRun: { type: "boolean", description: "預設 true：試算後回滾；設 false 才實際套用", default: true },
            },
        },
    },
];
