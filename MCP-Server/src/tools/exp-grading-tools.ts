import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 實驗性：整地方案／挖填方／坵塊坡度工具（收編自 fork 7alexhuang-ux，harvest wave H5）。
 * 這些工具的 C# 實作在 MCP/Core/Commands/CommandExecutor.Grading*.cs 等檔案，
 * 依賴 grade_toposolid_to_floors 建立的整地方案登記簿（Toposolid / ExtensibleStorage）。
 * 未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1。
 * 與穩定工具重疊的 place_views_on_sheet / export_sheets_pdf 不在此處註冊（由 exp-sheet-output-tools 與其他波次處理）。
 */
export const expGradingTools: Tool[] = [
    {
        name: "solve_balanced_elevation",
        description:
            "平衡高程反求：以二分法試算控制樓板的統一升降量，使整地淨土方逼近目標（預設 0＝挖填平衡）。提供鬆實方係數時，求解基準自動改為實質淨土方（FILL/壓實係數−CUT）；未提供則為自然方淨值（FILL−CUT），回傳的 netBasis 欄位標明採用哪一種。每次試算完整跑整地管線後回滾、不留痕；apply=true 且收斂時把偏移寫入樓板並落成方案（含登記簿）。",
        inputSchema: {
            type: "object",
            properties: {
                toposolidId: {
                    type: "integer",
                    description: "要整地的 Toposolid 元素 ID",
                },
                floorIds: {
                    type: "array",
                    minItems: 1,
                    items: { type: "integer" },
                    description: "作為整地範圍來源的樓板元素 ID；至少提供一筆",
                },
                mode: {
                    type: "string",
                    enum: ["footprint_only", "offset_transition", "slope_transition"],
                    default: "footprint_only",
                    description: "整地模式（同 grade_toposolid_to_floors）",
                },
                offsetDistance: {
                    type: "number",
                    exclusiveMinimum: 0,
                    description: "offset_transition 模式的外延距離（公尺）",
                },
                slopeRatio: {
                    type: "string",
                    description: "slope_transition 模式的目標坡度，格式 1:n（例如 1:12）",
                },
                maxExtension: {
                    type: "number",
                    exclusiveMinimum: 0,
                    description: "slope_transition 模式的放坡延伸上限（公尺），預設 20",
                },
                targetNetCubicMeters: {
                    type: "number",
                    default: 0,
                    description: "目標淨土方（m³，負值＝餘土）；預設 0 求挖填平衡。基準依是否提供鬆實方係數而定：有係數＝實質淨方 FILL/壓實係數−CUT，無係數＝自然方淨值 FILL−CUT",
                },
                toleranceCubicMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    default: 10,
                    description: "收斂容差（m³）；淨土方與目標差距小於此值即停",
                },
                maxAdjustMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    default: 10,
                    description: "樓板升降試算區間 ±此值（公尺）；區間端點無法夾住目標時誠實回報並中止",
                },
                maxIterations: {
                    type: "integer",
                    minimum: 1,
                    maximum: 30,
                    default: 10,
                    description: "二分法最大迭代次數（每次迭代重跑一次整地試算，約數秒）",
                },
                apply: {
                    type: "boolean",
                    default: false,
                    description: "true 且收斂時：把解出的偏移寫入樓板並落成整地方案；false 僅試算不動模型",
                },
                schemeName: {
                    type: "string",
                    description: "apply=true 時落成方案的名稱；未提供時預設「平衡方案（±X.XX m）」",
                },
                looseFactor: {
                    type: "number",
                    exclusiveMinimum: 0,
                    description: "鬆方係數（與 compactionFactor 成對）。提供後求解基準改為實質淨土方，並傳遞給落成方案；本身只影響運土鬆方帳，不影響平衡解",
                },
                compactionFactor: {
                    type: "number",
                    exclusiveMinimum: 0,
                    description: "壓實係數（與 looseFactor 成對）。提供後平衡目標改以 FILL/壓實係數−CUT 計算，並傳遞給落成方案",
                },
            },
            required: ["toposolidId", "floorIds"],
        },
    },
    {
        name: "list_grading_schemes",
        description:
            "列出目前模型的整地方案登記簿：每筆含方案名稱、時間、模式與參數、元素 ID、CUT/FILL/淨土方、最大挖深/填高、擾動面積、樓板指標與警告。",
        inputSchema: {
            type: "object",
            properties: {},
        },
    },
    {
        name: "export_grading_comparison",
        description:
            "把整地方案登記簿匯出為 Excel 比較表（.xlsx，一列一方案，含鬆實方三本帳欄位與方案截圖）；未指定 outputPath 時存於專案目錄。",
        inputSchema: {
            type: "object",
            properties: {
                outputPath: {
                    type: "string",
                    description: "輸出檔完整路徑（.xlsx）；未提供時預設專案目錄＋時間戳檔名",
                },
                includeScreenshots: {
                    type: "boolean",
                    default: true,
                    description:
                        "是否嵌入方案截圖（來自 create_grading_scheme_view 的記錄）；無截圖的方案顯示提示文字",
                },
            },
        },
    },
    {
        name: "create_grading_scheme_view",
        description:
            "為整地方案建立鎖定 3D 視圖：保留模型內容，但只顯示本方案設計地形與本方案控制樓板，隱藏原地形、其他方案設計地形與其他方案樓板變體；鎖定方位（可放 Spot Elevation）、可選匯出 PNG 截圖；視圖 ID 與截圖路徑回寫方案記錄，視圖即方案書籤。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "方案的設計地形元素 ID（記錄掛在其上）",
                },
                exportPng: {
                    type: "boolean",
                    default: true,
                    description: "是否同時匯出視圖 PNG 截圖",
                },
                outputPath: {
                    type: "string",
                    description: "截圖輸出完整路徑（.png）；未提供時預設專案目錄＋「整地-{方案名}.png」",
                },
            },
            required: ["designToposolidId"],
        },
    },
    {
        name: "create_cutfill_heatmap",
        description:
            "挖填熱區圖：在方案視圖上以 AVF 為設計地形頂面著色，值＝原地形Z−設計Z（公尺，正=挖紅、負=填藍）。僅視覺化定位挖填集中區，土方量以登記簿為準。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "方案的設計地形元素 ID",
                },
                viewId: {
                    type: "integer",
                    description: "要著色的視圖 ID；未提供時用方案記錄的 SchemeViewId（需先建方案視圖）",
                },
                sampleStepMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    default: 2,
                    description: "取樣網格步距（公尺）",
                },
            },
            required: ["designToposolidId"],
        },
    },
    {
        name: "create_slope_heatmap",
        description:
            "坡度熱區圖：在方案視圖上以 AVF 為設計地形頂面依「台灣水土保持技術規範六級坡」著色（一級坡≤5%…六級坡>55%，離散色帶）。坡度由面法線求得；僅視覺化，坡度統計權威值以正式計算書為準。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "方案的設計地形元素 ID",
                },
                viewId: {
                    type: "integer",
                    description: "要著色的視圖 ID；未提供時用方案記錄的 SchemeViewId（需先建方案視圖）",
                },
                sampleStepMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    default: 2,
                    description: "取樣網格步距（公尺）",
                },
            },
            required: ["designToposolidId"],
        },
    },
    {
        name: "create_grading_extent_lines",
        description:
            "整地範圍線：在方案視圖建模型線環標示「動過地的範圍」。footprint 只畫樓板投影邊界；offset/slope 另畫外圈放坡外緣（坡腳線，圓角）。純標示，擾動面積以登記簿為準。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "方案的設計地形元素 ID",
                },
                viewId: {
                    type: "integer",
                    description: "要畫範圍線的視圖 ID；未提供時用方案記錄的 SchemeViewId",
                },
            },
            required: ["designToposolidId"],
        },
    },
    {
        name: "annotate_grading_scheme",
        description:
            "整地方案標高標註：在鎖定 3D 方案視圖為控制樓板頂面（中心＋角點內縮 300mm）與設計地形 daylight 取樣點建立 Spot Elevation；逐點容錯並回報成敗數。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "方案的設計地形元素 ID",
                },
                viewId: {
                    type: "integer",
                    description: "標註載體視圖 ID；未提供時用方案記錄的 SchemeViewId",
                },
                annotateFloors: {
                    type: "boolean",
                    default: true,
                    description: "是否標註控制樓板頂面（中心與角點）",
                },
                annotateDaylight: {
                    type: "boolean",
                    default: false,
                    description: "是否標註設計地形沿樓板邊界的取樣點（銜接模式的放坡起點）",
                },
            },
            required: ["designToposolidId"],
        },
    },
    {
        name: "restore_grading_scheme",
        description:
            "方案還原：把方案記錄的樓板「自標高偏移」寫回模型（僅支援樓板高程不同型方案；輪廓不同型會拒絕並引導 Design Option）；可選重跑整地落成新方案。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "要還原的方案設計地形元素 ID",
                },
                rerunGrading: {
                    type: "boolean",
                    default: false,
                    description: "寫回樓板高程後是否以原參數重跑整地（落成「{方案名}-還原重跑」新方案）",
                },
            },
            required: ["designToposolidId"],
        },
    },
    {
        name: "export_earthwork_gridsheet",
        description:
            "方格法土方計算書：固定格徑對原/設計地形取樣，輸出原GL、設計GL、挖填深三張矩陣工作表與總表；方格法加總與 Revit 正式 CUT/FILL 並列、差額（離散誤差）誠實揭露。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "方案的設計地形元素 ID",
                },
                cellSizeMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    default: 10,
                    description: "方格格徑（公尺）；台灣水保計畫常用 10m 方格",
                },
                outputPath: {
                    type: "string",
                    description: "輸出檔完整路徑（.xlsx）；未提供時預設專案目錄＋時間戳檔名",
                },
            },
            required: ["designToposolidId"],
        },
    },
    {
        name: "get_parcel_contour_layers",
        description:
            "坵塊法前置：列出目前平面視圖中各 DWG 圖層的曲線數量，供辨認哪一層是等高線（曲線數多者通常為等高線層）。等高線來源一律為 DWG 圖層。方法見 domain/parcel-slope-analysis.md。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: {
                    type: "integer",
                    description: "目標平面視圖 ID；未提供時使用作用中視圖",
                },
            },
            required: [],
        },
    },
    {
        name: "preview_parcel_slope",
        description:
            "坵塊法平均坡度計算（只算不畫）：依建築技術規則建築設計施工編第261條，劃 ≤25m 正方格坵塊，數等高線與坵塊四邊交點數 n，以 S(%)=n×3.14×h/(8×L)×100 求各格平均坡度，再依第262條分段（>30% 限空地、>55% 不得計入法定空地）。先用本工具確認參數與統計合理，再用 create_parcel_slope_map 繪圖。",
        inputSchema: {
            type: "object",
            properties: {
                layerName: {
                    type: "string",
                    description: "等高線所在的 DWG 圖層名稱（用 get_parcel_contour_layers 查）",
                },
                contourIntervalMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    description:
                        "h：等高線「首曲線」間距（公尺）。公式的關鍵輸入，必須向使用者確認實際圖面值，不得猜測或沿用預設。若首曲線與計曲線同層會多計交點。",
                },
                cellSizeMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    maximum: 25,
                    default: 25,
                    description:
                        "L：坵塊單邊邊長（公尺）。法定上限 25m（第261條），超過即拒絕執行。注意 L 是單邊長，不是四邊總和。",
                },
                rotationDegrees: {
                    type: "number",
                    default: 0,
                    description:
                        "坵塊網格旋轉角（度，逆時針為正），用於對齊基地主軸減少破格。旋轉中心為網格範圍中心。不同角度會得到不同逐格坡度，須標註於圖面。",
                },
                viewId: {
                    type: "integer",
                    description: "目標平面視圖 ID；未提供時使用作用中視圖",
                },
            },
            required: ["layerName", "contourIntervalMeters"],
        },
    },
    {
        name: "create_parcel_slope_map",
        description:
            "產生坵塊圖：執行坵塊法計算並在平面視圖畫出坵塊網格線，每格中央標註編號／交點數 n／平均坡度 S%，受第262條限制者加標示並上色（30~55% 橘、>55% 紅）。注意：工具不自動劃分均質區、不輸出可否開發建築之結論（§262 但書需人工判讀地形）。",
        inputSchema: {
            type: "object",
            properties: {
                layerName: {
                    type: "string",
                    description: "等高線所在的 DWG 圖層名稱",
                },
                contourIntervalMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    description: "h：等高線「首曲線」間距（公尺），必須由使用者確認",
                },
                cellSizeMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    maximum: 25,
                    default: 25,
                    description: "L：坵塊單邊邊長（公尺），法定上限 25m",
                },
                rotationDegrees: {
                    type: "number",
                    default: 0,
                    description: "坵塊網格旋轉角（度）",
                },
                textSizeMm: {
                    type: "number",
                    exclusiveMinimum: 0,
                    default: 2,
                    description: "格內標註文字高度（mm），用於挑選最接近的文字類型",
                },
                viewId: {
                    type: "integer",
                    description: "目標平面視圖 ID；未提供時使用作用中視圖",
                },
            },
            required: ["layerName", "contourIntervalMeters"],
        },
    },
    {
        name: "check_grading_parcel_limits",
        description:
            "把坵塊法（第261/262條）算出的限建坵塊疊到整地方案的控制樓板上，檢查樓板壓到多少「限空地」（30~55%）與「不得計入法定空地」（>55%）面積。只回幾何事實（哪塊樓板、壓到哪幾格、各多少平方公尺、該格坡度與分級），不輸出可否開發建築之結論（§262 但書需人工判讀地形）。坵塊法每次即時重算（不讀快取），坵塊參數與 preview_parcel_slope／create_parcel_slope_map 同名可沿用。drawOverlay=true 時會在整地方案的 3D 方案視圖畫出被壓到的限建坵塊外框（限空地橘線、不計入空地紅線）並標註面積，重跑會先清除本方案先前的疊圖。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "整地方案的設計 Toposolid 元素 ID（方案登記簿所在的地形）",
                },
                layerName: {
                    type: "string",
                    description: "等高線所在的 DWG 圖層名稱（用 get_parcel_contour_layers 查）",
                },
                contourIntervalMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    description:
                        "h：等高線「首曲線」間距（公尺）。公式的關鍵輸入，必須向使用者確認實際圖面值，不得猜測或沿用預設。",
                },
                cellSizeMeters: {
                    type: "number",
                    exclusiveMinimum: 0,
                    maximum: 25,
                    default: 25,
                    description: "L：坵塊單邊邊長（公尺），法定上限 25m（第261條）",
                },
                rotationDegrees: {
                    type: "number",
                    default: 0,
                    description: "坵塊網格旋轉角（度，逆時針為正），須與坵塊法原次計算一致才能得到可比較的結果",
                },
                parcelViewId: {
                    type: "integer",
                    description:
                        "坵塊法讀 DWG 等高線用的平面視圖 ID；選填，未提供時使用作用中平面視圖。應填與呼叫 preview_parcel_slope／create_parcel_slope_map 當次相同的平面視圖，確保讀到同一份等高線。注意：這不是整地方案的 3D 方案視圖（見 viewId）。",
                },
                drawOverlay: {
                    type: "boolean",
                    default: false,
                    description:
                        "true 才在整地方案的 3D 方案視圖畫出被壓到的限建坵塊外框並標註面積；預設 false 只計算不畫。",
                },
                viewId: {
                    type: "integer",
                    description:
                        "drawOverlay=true 時的目標 3D 方案視圖 ID；未提供時使用方案登記簿的 SchemeViewId（需先執行 create_grading_scheme_view）。",
                },
                labelTextSizeMm: {
                    type: "number",
                    exclusiveMinimum: 0,
                    default: 3,
                    description: "drawOverlay=true 時的面積標籤文字高度（mm）",
                },
            },
            required: ["designToposolidId", "layerName", "contourIntervalMeters"],
        },
    },
    {
        name: "create_grading_presentation",
        description:
            "整地各別出圖：對登記簿每個方案建方案視圖＋挖填熱區＋坡度熱區＋範圍線＋標高，一案一張排圖，合併匯出 PDF 並匯出 Excel。titleBlockId=-1 代表空白圖紙；未指定時自動找 A0/第一個圖框，找不到也會用空白圖紙，不因缺圖框中止。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidIds: {
                    type: "array",
                    items: { type: "integer" },
                    description: "只出這些方案的設計地形 ID；未提供時出登記簿全部方案",
                },
                titleBlockId: {
                    type: "integer",
                    description: "圖框類型 ID；-1=無圖框空白圖紙；未提供時取 A0/第一個可用圖框，若無圖框則自動空白",
                },
                export: {
                    type: "boolean",
                    default: true,
                    description: "是否於出圖後批次匯出 PDF",
                },
                outputPath: {
                    type: "string",
                    description: "PDF 輸出檔完整路徑；未提供時預設專案目錄＋時間戳檔名",
                },
                excelOutputPath: {
                    type: "string",
                    description: "Excel 輸出檔完整路徑（.xlsx）；未提供時依 PDF 路徑或專案目錄自動命名",
                },
            },
        },
    },
    {
        name: "create_grading_comparison_sheet",
        description:
            "整地方案總比較圖紙（C-00c）：一欄一方案（3D/坡度熱區/正剖面/剖面立體），底部方案比較明細表（挖方/填方/淨土方/挖填總量/最大挖深填高/擾動面積/鬆實方三本帳），並輸出 PDF 與 Excel。剖面與剖立體優先依方案建立時的樓板幾何快照裁切到樓板及周邊整地變化。titleBlockId=-1 代表空白圖紙；未指定時自動找 A0/第一個圖框，找不到也會用空白圖紙，不因缺圖框中止。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidIds: {
                    type: "array",
                    items: { type: "integer" },
                    description: "只比較這些方案的設計地形 ID；未提供時取登記簿全部方案",
                },
                titleBlockId: {
                    type: "integer",
                    description: "圖框類型 ID；-1=無圖框空白圖紙；未提供時取 A0/第一個可用圖框，若無圖框則自動空白",
                },
                scheduleStyle: {
                    type: "string",
                    enum: ["custom", "native"],
                    default: "custom",
                    description:
                        "比較表樣式：custom=自訂排版表格（分組底色/雙線組界/+餘-缺格式）；native=Revit 內建明細表（可於專案內持續編輯）。不論選哪個，內建明細表都會建立並維護。",
                },
                export: {
                    type: "boolean",
                    default: true,
                    description: "是否於出圖後匯出 PDF",
                },
                outputPath: {
                    type: "string",
                    description: "PDF 輸出檔完整路徑；未提供時預設專案目錄+時間戳檔名",
                },
                excelOutputPath: {
                    type: "string",
                    description: "Excel 輸出檔完整路徑（.xlsx）；未提供時依 PDF 路徑或專案目錄自動命名",
                },
            },
        },
    },
    {
        name: "remove_grading_scheme",
        description:
            "刪除整地方案（破壞性，須 confirm=true）：刪設計地形與方案相關視圖、移除登記簿記錄；登記簿清空時解除原地形的拆除階段設定。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "要刪除方案的設計地形元素 ID",
                },
                confirm: {
                    type: "boolean",
                    description: "破壞性操作確認，必須為 true",
                },
            },
            required: ["designToposolidId", "confirm"],
        },
    },
    {
        name: "set_floor_elevations",
        description:
            "V3 板高程/斜板：批次設定控制樓板——平板偏移（offsetMeters）、斜板（slope：低側邊參考點 x/y 公尺＋slopeRatio 1:n，低側邊維持原高其餘抬升）、還原平板（reset）。逐板容錯。",
        inputSchema: {
            type: "object",
            properties: {
                floors: {
                    type: "array",
                    description: "每片板一項：{floorId, offsetMeters?} 或 {floorId, slope:{x,y,slopeRatio}} 或 {floorId, reset:true}",
                    items: {
                        type: "object",
                        properties: {
                            floorId: { type: "integer", description: "樓板元素 ID" },
                            offsetMeters: { type: "number", description: "平板自標高偏移（公尺）" },
                            slope: {
                                type: "object",
                                description: "斜板：低側邊參考點（公尺，專案內部原點座標）＋坡率",
                                properties: {
                                    x: { type: "number" },
                                    y: { type: "number" },
                                    slopeRatio: { type: "string", description: "1:n，例 1:12" },
                                },
                                required: ["x", "y", "slopeRatio"],
                            },
                            reset: { type: "boolean", description: "還原平板（清除 SlabShape 變形）" },
                        },
                        required: ["floorId"],
                    },
                },
            },
            required: ["floors"],
        },
    },
    {
        name: "set_floor_edge_slope",
        description:
            "V3 邊坡率政策：以 (x,y) 公尺座標指定樓板最近的一條邊界邊用例外放坡坡率（如臨路無障礙 1:12），其餘邊用整地時預設坡率；政策存於樓板、放坡（slope_transition）時生效並快照進登記簿。clear=true 清空該板政策。",
        inputSchema: {
            type: "object",
            properties: {
                floorId: { type: "integer", description: "樓板元素 ID" },
                x: { type: "number", description: "邊參考點 x（公尺，專案內部原點座標；點在目標邊附近即可，3m 內）" },
                y: { type: "number", description: "邊參考點 y（公尺）" },
                slopeRatio: { type: "string", description: "例外坡率 1:n，例 1:12" },
                clear: { type: "boolean", description: "true＝清空該板全部邊政策（忽略 x/y/slopeRatio）" },
            },
            required: ["floorId"],
        },
    },
    {
        name: "generate_grading_analysis",
        description:
            "產生分析圖：對單一方案一次備妥各別出圖／比較出圖都需要的視覺內容——方案視圖、挖填熱區、坡度熱區、範圍線、標高標註，另加方案專屬的正剖面＋剖面立體。已建立過就沿用更新，沒有就新建（比照 create_grading_scheme_view 的邏輯）。產生結果的視圖 ID 與時間戳回寫方案記錄（AnalysisGeneratedAt 等），供方案總覽判斷「已產生／尚未產生」狀態。注意：本工具目前不會讓 create_grading_presentation／create_grading_comparison_sheet 自動重用這裡建立的視圖，兩者仍會各自建立自己需要的視圖。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "方案的設計地形元素 ID",
                },
            },
            required: ["designToposolidId"],
        },
    },
    {
        name: "duplicate_floor_draft",
        description:
            "樓板草稿複製：複製指定樓板，並在目前視圖隱藏原本的樓板（僅該視圖，不影響其他視圖），方便在複製出來的樓板上調整下一個方案的範圍/形狀。這是準備下一版樓板草稿的暫存動作，不寫入整地方案登記簿。",
        inputSchema: {
            type: "object",
            properties: {
                floorIds: {
                    type: "array",
                    minItems: 1,
                    items: { type: "integer" },
                    description: "要複製的樓板元素 ID；至少提供一筆",
                },
            },
            required: ["floorIds"],
        },
    },
    {
        name: "show_grading_terrain",
        description:
            "整地檢視：在專用「整地檢視」3D 視圖顯示指定地形（原地形或某方案成果），保留樓板等現有元素、隱藏其他地形，視圖標題含編號＋名稱。designToposolidId 省略或 0＝顯示原地形（拆除前）。",
        inputSchema: {
            type: "object",
            properties: {
                designToposolidId: {
                    type: "integer",
                    description: "要顯示的方案設計地形 ID；省略或 0 代表顯示原地形（拆除前）",
                },
            },
        },
    },
];
