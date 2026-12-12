import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const openingTypeTools: Tool[] = [
    {
        name: "create_opening_types",
        description:
            "批次建立門/窗『型別』（FamilySymbol）：複製指定的種子型別（seed）→ 命名 → 設定寬×高。輸入寬高單位為公分（cm），內部自動換算為 Revit 英尺。**只建立型別，絕不在模型中放置任何門窗實體**。可重複執行（idempotent）：同一族群中已存在同名型別則略過。適合把 CAD 門窗表的『編號→寬×高』一次生成整套型別，供後續 door-window-legend-tools 產生門窗圖例使用。寬或高任一參數設定不到即回滾該筆並列入 failed（不留尺寸錯一半的型別）。回傳 created / skipped / failed 三個清單。",
        inputSchema: {
            type: "object",
            properties: {
                items: {
                    type: "array",
                    description: "要建立的型別清單，每筆對應一個門或窗型別。",
                    items: {
                        type: "object",
                        properties: {
                            typeName: {
                                type: "string",
                                description: "新型別名稱（如 D1f、W11）。",
                            },
                            category: {
                                type: "string",
                                enum: ["door", "window"],
                                description: "門或窗：door=門（OST_Doors）、window=窗（OST_Windows）。",
                            },
                            seedFamilyName: {
                                type: "string",
                                description: "種子族群名稱（要複製的來源 Family）。可先用 list_family_symbols 查詢可用族群。",
                            },
                            seedTypeName: {
                                type: "string",
                                description: "種子型別名稱（該 Family 下要複製的來源 Type）。",
                            },
                            widthCm: {
                                type: "number",
                                description: "寬度，單位公分（cm）。",
                            },
                            heightCm: {
                                type: "number",
                                description: "高度，單位公分（cm）。",
                            },
                        },
                        required: [
                            "typeName",
                            "category",
                            "seedFamilyName",
                            "seedTypeName",
                            "widthCm",
                            "heightCm",
                        ],
                    },
                },
            },
            required: ["items"],
        },
    },
    {
        name: "renumber_opening_type_marks",
        description:
            "門窗類型標記依尺寸重編：只改『類型標記』（Type Mark），類型名稱不動。門類別編 D、窗類別編 W；族群名或類型名含 dwKeywords（預設「門連窗」與「DW」；DW 這類純英數關鍵字前後不可緊接英文字母，DW2 算、Sandwich 不算）的編 DW。各前綴各自從 startNumber 起算，寬度由小到大，同寬再比高度，同尺寸依類型名。只編主模型中有實體的類型；沒有實體的類型只列出、不編號。寬高讀不到的類型列為 noSize 不編。會回報與未重編類型既有標記撞號的 Collisions。預設 dryRun 只列出新舊標記對照。可接在 create_opening_types 之後。",
        inputSchema: {
            type: "object",
            properties: {
                categories: {
                    type: "array",
                    items: { type: "string", enum: ["door", "window"] },
                    description: "要重編的類別，預設門與窗都編。",
                },
                dwKeywords: {
                    type: "array",
                    items: { type: "string" },
                    default: ["門連窗", "DW"],
                    description:
                        "族群名或類型名含任一關鍵字（不分大小寫）即編為門連窗前綴。純英數關鍵字（如 DW）命中處前後不可緊接英文字母：DW2、dw-6 算，Sandwich、Shadow 不算。給了就整組取代預設值。",
                },
                doorPrefix: { type: "string", default: "D", description: "門的前綴。" },
                windowPrefix: { type: "string", default: "W", description: "窗的前綴。" },
                doorWindowPrefix: { type: "string", default: "DW", description: "門連窗的前綴。" },
                startNumber: { type: "integer", minimum: 1, default: 1, description: "每個前綴的起始號。" },
                dryRun: { type: "boolean", default: true, description: "true 只預覽；false 才寫入類型標記。" },
            },
        },
    },
];
