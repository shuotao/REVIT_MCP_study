import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 收編自 Rumi-3653 fork 的四支工具：calculate_concrete_quantity、create_callout_view、
 * preview_comments_from_cad、backfill_comments_from_cad。尚未經本專案 Revit 實機驗證。
 *
 * C# 端：
 *   - calculate_concrete_quantity → MCP/Core/Commands/CommandExecutor.ConcreteQuantity.cs
 *   - create_callout_view         → MCP/Core/Commands/CommandExecutor.CalloutView.cs
 *   - *_comments_from_cad         → MCP/Core/CadAnnotationExecutor.cs
 */

const sharedProperties = {
    textLayerName: {
        type: "string",
        description:
            "CAD 圖面上編號文字（C1、B2、S1 等）所在的圖層名稱。" +
            "可先用 get_dwg_column_layers 列出視圖內所有 CAD 圖層再選擇。" +
            "CAD 必須以「連結 (Link CAD)」方式加入；DXF 可直接讀，DWG 需已安裝 ODA File Converter。",
    },
    category: {
        type: "string",
        enum: ["column", "beam", "floor"],
        description:
            "要回填的元件類別：column（結構柱＋建築柱）、beam（結構構架）、floor（樓板）。",
    },
    maxDistanceMm: {
        type: "number",
        default: 1500,
        description:
            "（選填）文字與元件的配對容差（mm），預設 1500。" +
            "文字超出此距離不配對；柱梁編號通常標在構件旁，樓板編號標在版內（版內視為距離 0）。",
    },
    parameterName: {
        type: "string",
        description:
            "（選填）要寫入的實例參數名稱。不指定時寫入內建「備註」(Comments) 參數，語系無關，建議留空。",
    },
} as const;

export const expConcreteCalloutCadTools: Tool[] = [
    {
        name: "calculate_concrete_quantity",
        description:
            "混凝土數量統計（唯讀）：掃描結構體五類（柱 column / 梁 beam / 樓板 floor / 結構牆 structuralWall / 基礎 foundation），" +
            "讀 Revit 幾何淨體積（Volume 參數，已扣接合與開口），依 樓層×品類×類型（含結構材料）分組加總 m³，另回傳逐樓層、逐品類小計。" +
            "口徑依 domain/concrete-quantity-takeoff.md：不含損耗/搭接加成、不依材料過濾（材料只回報供人工確認）、" +
            "樓板與牆預設只算勾「結構」者。exportExcel=true 時另存 xlsx（彙總+明細兩表）到專案資料夾。連結模型元件不在範圍。",
        inputSchema: {
            type: "object",
            properties: {
                categories: {
                    type: "array",
                    items: { type: "string", enum: ["column", "beam", "floor", "structuralWall", "foundation"] },
                    description: "要統計的品類，預設五類全算。",
                },
                levelNames: { type: "array", items: { type: "string" }, description: "可選。只統計這些樓層名稱（依元件所屬樓層/基準樓層判定）。" },
                activeViewOnly: { type: "boolean", description: "只統計目前視圖可見元件。預設 false（整個模型）。", default: false },
                structuralOnly: { type: "boolean", description: "樓板只算勾「結構」者、牆只算勾「結構」者。預設 true；設 false 會把建築樓板/非結構牆也納入。", default: true },
                includeElements: { type: "boolean", description: "回傳逐元件明細（ElementId/樓層/類型/體積）。大模型會很長，預設 false。", default: false },
                exportExcel: { type: "boolean", description: "另存 Excel（彙總表+逐元件明細表）。預設 false。", default: false },
                outputPath: { type: "string", description: "可選。Excel 輸出完整路徑；省略時存到專案 .rvt 所在資料夾，檔名 混凝土數量_時間戳.xlsx。" },
            },
        },
    },
    {
        name: "create_callout_view",
        description: "在父視圖（平面/剖面/立面/詳圖）上建立詳圖索引（Callout）視圖，作為大樣圖的起點。範圍二選一：minPoint/maxPoint（模型座標 mm，會投影到父視圖平面取矩形）或 elementIds（取元素 BoundingBox 外擴 paddingMm）。可指定詳圖類型、比例、名稱、視圖樣版。寫入在 Transaction 內、可 Undo；dryRun=true 只回傳將建立的範圍。觸發條件：使用者提到詳圖索引、callout、大樣、局部放大、出大樣圖。",
        inputSchema: {
            type: "object",
            properties: {
                parentViewId: {
                    type: "number",
                    description: "父視圖 ElementId；省略則用作用中視圖。必須是平面、剖面、立面或詳圖視圖"
                },
                minPoint: {
                    type: "object",
                    description: "範圍角點一（模型座標 mm）。與 maxPoint 成對，和 elementIds 二擇一。平面視圖只看 x/y",
                    properties: { x: { type: "number" }, y: { type: "number" }, z: { type: "number" } },
                    required: ["x", "y"]
                },
                maxPoint: {
                    type: "object",
                    description: "範圍角點二（模型座標 mm）",
                    properties: { x: { type: "number" }, y: { type: "number" }, z: { type: "number" } },
                    required: ["x", "y"]
                },
                elementIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "以這些元素的 BoundingBox 聯集決定範圍（與 minPoint/maxPoint 二擇一）"
                },
                paddingMm: {
                    type: "number",
                    description: "elementIds 模式的外擴距離（mm），預設 300",
                    default: 300
                },
                viewFamilyTypeName: {
                    type: "string",
                    description: "詳圖索引的視圖類型名稱（精確匹配）；省略則用第一個 Detail 類型"
                },
                scale: {
                    type: "number",
                    description: "比例分母，例如 20 代表 1:20；省略則沿用 Revit 預設"
                },
                viewName: {
                    type: "string",
                    description: "新視圖名稱；重名時自動加序號"
                },
                viewTemplateName: {
                    type: "string",
                    description: "要套用的視圖樣版名稱（精確匹配，選填）"
                },
                dryRun: {
                    type: "boolean",
                    description: "true 時只回傳將建立的範圍，不寫入模型。預設 false"
                }
            },
            required: []
        }
    },
    {
        name: "preview_comments_from_cad",
        description:
            "【乾跑預覽】讀取 CAD 文字圖層的編號（C1、B2、S1…），依空間位置配對目前視圖中已建好的柱/梁/樓板，" +
            "回傳「元件 ↔ 編號」對照表、配不到的孤兒文字、沒有編號的元件清單與偵測到的 CAD 單位。" +
            "此工具不修改模型。執行 backfill_comments_from_cad 前必須先呼叫本工具，" +
            "把對照表摘要（配對數、單位、警告）複述給使用者確認後才能寫入。",
        inputSchema: {
            type: "object",
            properties: { ...sharedProperties },
            required: ["textLayerName", "category"],
        },
    },
    {
        name: "backfill_comments_from_cad",
        description:
            "從 CAD 文字圖層批次回填柱/梁/樓板的「備註」編號：配對邏輯與 preview_comments_from_cad 相同，" +
            "並在單一 Transaction 內批次寫入參數（Revit 可一鍵復原）。" +
            "預設不覆蓋已有值的備註（overwrite=false 時略過並回報）。" +
            "執行前必須先跑 preview_comments_from_cad 並取得使用者確認，不可跳過預覽直接寫入。",
        inputSchema: {
            type: "object",
            properties: {
                ...sharedProperties,
                overwrite: {
                    type: "boolean",
                    default: false,
                    description:
                        "（選填）元件備註已有值時是否覆蓋，預設 false（略過並在結果中回報略過數量）。",
                },
            },
            required: ["textLayerName", "category"],
        },
    },
];
