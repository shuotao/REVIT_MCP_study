import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 實驗性：面積計畫批次工具（wave T-B，proposal #173，規格作者 @Jacky820507；依規格實作，非收編程式碼）。
 * 方法定義於 domain/area-scheme-management.md（衝突時以該檔為準）。C#：MCP/Core/Commands/CommandExecutor.AreaPlanTools.cs，
 * 純邏輯：MCP/Core/AreaPlanLogic.cs（tests/RevitMCP.Tests.AreaPlan 離線測試）。
 * 未經 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1。
 *
 * 標註：get_area_plans_status 由 get_ 前綴得 readOnlyHint=true；export_area_list 在 annotations.ts OVERRIDE 標為唯讀
 * （只寫新的外部 .xlsx，不開交易）；delete_areas 列入 DESTRUCTIVE_NAMES。其餘為非破壞性寫入。
 */

const planSelector = {
    areaPlanViewId: { type: "integer", description: "面積平面（Area Plan）視圖 ElementId。優先於方案／樓層。" },
    areaSchemeId: { type: "integer", description: "面積方案 ElementId（搭配 levelId 或 levelName）。" },
    areaSchemeName: { type: "string", description: "面積方案名稱（搭配 levelId 或 levelName）。" },
    levelId: { type: "integer", description: "面積平面所在樓層 ElementId。" },
    levelName: { type: "string", description: "面積平面所在樓層名稱（完全相同才算）。" },
};

const dryRunProp = {
    type: "boolean",
    default: true,
    description: "預設 true：只預覽、不改模型。看過預覽並經使用者同意後才設 false。",
};

export const expAreaPlanTools: Tool[] = [
    {
        name: "get_area_plans_status",
        description:
            "面積方案與面積平面的唯讀健檢（不開交易）。每個 Area 依固定優先序歸類：Unplaced（未放置，但仍計入明細表）> NotEnclosed（已放置但面積 0）> Redundant（Revit「同區域多個面積」警告，以失敗定義 GUID 比對、不比對警告文字）> OtherWarning > Ok。回傳 Schemes[{SchemeId, SchemeName, IsGrossBuildingArea, DistinctAreas, StatusCounts, Levels[], Plans[]}]。同方案同樓層的多張面積平面看到同一批 Area：計數請看 DistinctAreas（相異 ElementId），Plans[].AreasSeenInThisPlan 不可相加。includeAreaDetails=true 時逐筆列出非 Ok 的 Area 與 Revit 警告原文。面積單位 m²。",
        inputSchema: {
            type: "object",
            properties: {
                areaSchemeName: { type: "string", description: "只看這個面積方案；省略＝全部。" },
                includeAreaDetails: { type: "boolean", default: false, description: "列出非 Ok 的 Area 與警告。" },
            },
        },
    },
    {
        name: "place_areas_from_rooms",
        description:
            "依面積平面所在樓層的房間放置 Area（可附標籤）。種子點優先用房間位置點（先驗證在房間內），否則用掃描線最寬區間中點（不用形心）；種子點已落在既有 Area 內的房間略過，重跑為 no-op。編號與既有 Area（同方案）或本批互相重複者擋下，不自動改號。每次（含 dryRun）都先在必定回滾的交易群組中試放並量測：未圍出面積或觸發 Revit「同區域多個面積」警告（GUID 比對）者移出寫入清單。numberSource=sequence 時依種子點位置（上→下、左→右，分排容差 1000 mm）給號；只要有任一筆被擋就拒絕寫入（會斷號）。numberSource/nameSource=none 會嘗試清空編號／名稱，Revit 拒絕則該筆失敗。標籤放在種子點，不做避讓。寫入：單一交易群組、全有全無，提交狀態必須為 Committed。",
        inputSchema: {
            type: "object",
            properties: {
                ...planSelector,
                roomIds: { type: "array", items: { type: "integer" }, description: "只處理這些房間（必須在面積平面的樓層上）。省略＝該樓層全部房間。" },
                numberSource: { type: "string", enum: ["room", "sequence", "none"], default: "room" },
                sequencePrefix: { type: "string", description: "numberSource=sequence 的前綴；{level} 會換成樓層名稱。" },
                sequenceStart: { type: "integer", default: 1, description: "序號起始值。" },
                sequenceDigits: { type: "integer", default: 0, description: "序號補零寬度。" },
                nameSource: { type: "string", enum: ["room", "fixed", "none"], default: "room" },
                fixedName: { type: "string", description: "nameSource=fixed 的 Area 名稱。" },
                addTags: { type: "boolean", default: true, description: "在種子點放面積標籤。" },
                dryRun: dryRunProp,
            },
        },
    },
    {
        name: "renumber_areas",
        description:
            "重編面積方案中 Area 的編號（可限單一面積平面或指定樓層），先預覽舊號 → 新號。排序：position（預設；rows＝依列分組上→下、列內左→右，columns＝依欄分組左→右、欄內上→下；分組錨點取該組第一個成員，容差 rowToleranceMm）／number／name／area（大→小）。未放置的 Area 不會被丟掉，依編號自然序排在最後。編號比較採 NFKC、去空白、大寫後的自然排序（A2 在 A10 前）。新號在本批內重複、或被本次範圍外的同方案 Area 占用 → 整批拒絕（跨樓層每層重起時請在 prefix 使用 {level}）。某筆的新號目前被同批另一筆持有（互換）時自動走兩階段（先改暫時編號再改最終編號）。單一交易、全有全無。",
        inputSchema: {
            type: "object",
            properties: {
                areaPlanViewId: planSelector.areaPlanViewId,
                areaSchemeId: planSelector.areaSchemeId,
                areaSchemeName: planSelector.areaSchemeName,
                levelIds: { type: "array", items: { type: "integer" }, description: "限這些樓層（搭配 areaSchemeId／areaSchemeName）。省略＝全部樓層。" },
                sortBy: { type: "string", enum: ["position", "number", "name", "area"], default: "position" },
                positionOrder: { type: "string", enum: ["rows", "columns"], default: "rows" },
                rowToleranceMm: { type: "number", default: 1000, description: "sortBy=position 的分列／分欄容差（mm）。" },
                restartPerLevel: { type: "boolean", default: true, description: "每個樓層從 start 重新起號；false＝依樓層高程連號。" },
                prefix: { type: "string", description: "編號前綴；{level} 會換成樓層名稱。" },
                start: { type: "integer", default: 1 },
                digits: { type: "integer", default: 0, description: "補零寬度。" },
                dryRun: dryRunProp,
            },
        },
    },
    {
        name: "create_area_boundaries_from_rooms",
        description:
            "依房間邊界在面積平面上畫面積邊界線。使用 BoundarySegment 的真實曲線（弧仍為弧），以 Z 平移移到草圖平面。視圖中已有的相同線段（起點、沿長度一半的中點、終點以 1 mm 量化、方向正規化）與本批重複者略過；短於 Revit 最短曲線容差者略過；不刪除既有線。回傳 Summary {ToCreate, SkippedExisting, SkippedDuplicateInBatch, SkippedTooShort, SkippedRooms} 與逐房明細。寫入：單一交易、全有全無。",
        inputSchema: {
            type: "object",
            properties: {
                ...planSelector,
                roomIds: { type: "array", items: { type: "integer" }, description: "只處理這些房間（必須在面積平面的樓層上）。省略＝該樓層全部房間。" },
                boundaryLocation: { type: "string", enum: ["finish", "center", "coreCenter", "coreBoundary"], default: "finish" },
                dryRun: dryRunProp,
            },
        },
    },
    {
        name: "copy_areas_to_area_plan",
        description:
            "把 Area 與邊界線複製到同樓層、不同方案的面積平面。Area 的方案唯讀，所以是先在目標畫線、再於線內放 Area。拒絕不同樓層或同方案。可重跑：目標已有相同邊界線（三點 1 mm 量化、方向正規化）者略過；來源 Area 的種子點已落在目標方案既有 Area 內者略過；編號與目標方案既有編號重複者擋下。預覽（dryRun）在必定回滾的交易群組中把畫線＋放面積＋量測整件事做完再回滾；複製後仍未圍出或觸發同區域多個面積警告者移出。複製編號、名稱與 extraParameterNames 指定的參數（目標沒有或唯讀則該筆失敗）。寫入：單一交易群組、全有全無。",
        inputSchema: {
            type: "object",
            properties: {
                sourceViewId: { type: "integer", description: "來源面積平面 ElementId。" },
                targetViewId: { type: "integer", description: "目標面積平面 ElementId（同樓層、不同方案）。" },
                copy: { type: "string", enum: ["both", "lines", "areas"], default: "both" },
                extraParameterNames: { type: "array", items: { type: "string" }, description: "另外要複製的參數名稱（例如使用者自訂的戶別、分類參數）。" },
                addTags: { type: "boolean", default: true, description: "在目標放面積標籤。" },
                dryRun: dryRunProp,
            },
            required: ["sourceViewId", "targetViewId"],
        },
    },
    {
        name: "delete_areas",
        description:
            "刪除 Area（破壞性；可選連同面積邊界線）。mode=duplicates：依 Revit 自己的「同區域多個面積」警告（GUID 比對）分組，有共同成員的組合併；組內恰一筆有編號或名稱就保留它，兩筆以上有資料則整組不動，都沒有資料則保留 ElementId 最小者。mode=all：清空 areaPlanViewIds 列出的面積平面（同方案同樓層的 Area，可選連同該視圖的邊界線；刪除順序先面積後線，已不存在的 id 視為完成）。計數一律為相異 ElementId，不把各平面看到的數量相加。刪除會遺失編號、名稱與分類參數：實際刪除 Area 必須提供 backupPath（新的 .xlsx，既有檔拒絕），並在刪除前先寫備份（固定欄位＋該 Area 所有有值參數）；備份失敗則什麼都不刪。單一交易、全有全無。",
        inputSchema: {
            type: "object",
            properties: {
                mode: { type: "string", enum: ["duplicates", "all"], description: "duplicates：Revit 重複面積警告群組。all：列出的面積平面中的全部。" },
                areaSchemeName: { type: "string", description: "mode=duplicates：只處理這個方案。" },
                areaPlanViewIds: { type: "array", items: { type: "integer" }, description: "mode=all：面積平面 ElementId（必填）。" },
                deleteAreas: { type: "boolean", default: true, description: "mode=all：刪除 Area。" },
                deleteBoundaryLines: { type: "boolean", default: false, description: "mode=all：也刪除面積邊界線（在 Area 之後）。" },
                backupPath: { type: "string", description: "刪除前備份用的新 .xlsx 絕對路徑。實際刪除 Area 時必填；既有檔拒絕。" },
                dryRun: dryRunProp,
            },
            required: ["mode"],
        },
    },
    {
        name: "export_area_list",
        description:
            "唯讀匯出面積清單（不開交易、不改模型）。每個面積方案一張工作表，另加彙總表（各方案各樓層的 Area 數與面積合計），兩者出自同一批紀錄，計數為相異 ElementId；面積 m²、周長 m 由 Revit 內部單位以 UnitUtils 換算。狀態分類與 get_area_plans_status 相同。outputPath 必須是新的 .xlsx 絕對路徑（既有檔拒絕）；省略則只回 JSON。includeFormulas=true 時沿用 create_floor_area_formula 的同一套判形、化簡（1 mm）、四捨五入與對帳規則（只認矩形與三角形；弧邊、內環、其他形狀列為無法列式但保留該列與 Revit 面積及原因），依「戶別 × 分類」分組，代號序號跨戶別連續；分類→字母可用 categoryLetters 覆寫，未對應的分類自動給穩定字母。梯形不支援（列為無法列式）。棟別／戶別／分類參數名稱由使用者指定，沒有預設。",
        inputSchema: {
            type: "object",
            properties: {
                areaSchemeNames: { type: "array", items: { type: "string" }, description: "只匯出這些面積方案；省略＝全部。" },
                outputPath: { type: "string", description: "新的 .xlsx 絕對路徑；省略則只回 JSON。" },
                columns: {
                    type: "array",
                    items: { type: "string", enum: ["Level", "Number", "Name", "AreaM2", "PerimeterM", "AreaType", "Status", "Warnings", "ElementId", "Building", "Unit", "Category"] },
                    description: "要匯出的欄位；預設全部（Building/Unit/Category 只在有指定參數名稱時預設加入）。",
                },
                includeRecords: { type: "boolean", default: true, description: "在 JSON 回傳逐筆 Records。" },
                includeFormulas: { type: "boolean", default: false, description: "加上列式工作表與 FormulaRows。" },
                buildingParameterName: { type: "string", description: "存放棟別的 Area 參數名稱（使用者指定，無預設）。" },
                unitParameterName: { type: "string", description: "存放戶別的 Area 參數名稱（使用者指定，無預設）。" },
                categoryParameterName: { type: "string", description: "存放分類的 Area 參數名稱（使用者指定，無預設）。" },
                categoryLetters: { type: "object", additionalProperties: { type: "string" }, description: "分類 → 代號字母覆寫，例如 {\"居室\":\"H\"}。" },
                boundaryLocation: { type: "string", enum: ["finish", "center", "coreCenter", "coreBoundary"], default: "center", description: "列式用的邊界位置。" },
                decimals: { type: "integer", default: 2 },
                angleToleranceDeg: { type: "number", default: 1 },
                areaToleranceM2: { type: "number", default: 0.05, description: "列式對帳容差（m²），必須大於 0。" },
            },
        },
    },
];
