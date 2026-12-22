import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 室內裝修審查圖說工具 — architect, fire-safety Profile
 * C# handlers: CommandExecutor.InteriorReview.cs（命令）+ CommandExecutor.InteriorReviewGeometry.cs（分割幾何）
 * Domain SOP: domain/interior-review-drawings.md
 *
 * 單位慣例：座標輸入/輸出 mm；計算式 m、固定 2 位小數、乘號 `*`；面積計算圖邊長 cm；判定 `.....OK`。
 * 通用文字標註請用既有 create_text_note（已擴充 textNoteTypeName / rotationDeg / horizontalAlignment）。
 */

const ceilingFamilyProps = {
    includeCeilingFamilies: { type: "boolean", description: "非 Ceiling 品類但族群名稱含 ceilingFamilyKeyword（預設「天花」）的元件（例：吊掛金屬網天花，Specialty Equipment）也列入天花計算：以族群名稱分組，取可見實體的平面投影外接矩形（依元件方向）；燈具／設備／消防等品類不納入。預設 true。明列 ID 時，非 Ceiling 元件須符合族群名稱條件。" },
    ceilingFamilyKeyword: { type: "string", description: "非 Ceiling 元件的族群名稱關鍵字，預設「天花」。" },
};

const sweepAngleProp = {
    type: "number",
    description: "選填：強制分割掃描方向（度）。未給則自動依主要邊方向嘗試多個角度；評分＝塊數＋長寬比（>3 加分、短邊 <0.30m 細長塊重罰）＋進位誤差，細長塊與相鄰塊合併後改沿垂直方向重分割，較佳者取代。",
};

const textTypeProps = {
    textNoteTypeName: { type: "string", description: "計算式／檢討文字的 TextNoteType 名稱（完全相符優先，其次包含）。未給用專案預設文字類型。" },
    textNoteTypeId: { type: "number", description: "計算式／檢討文字的 TextNoteType ElementId（優先於名稱）。" },
    textX: { type: "number", description: "計算式／檢討文字左上角 X（mm，視圖座標）。未給則放在圖形右側。" },
    textY: { type: "number", description: "計算式／檢討文字左上角 Y（mm）。未給則與圖形頂端齊。" },
};

const wallCenterlineProps = {
    viewId: { type: "number", description: "平面視圖 ID（裝修後 `xxx - 06-室裝申請`），預設作用中視圖。取此視圖剖切到、Room Bounding 開啟的牆與帷幕牆（依視圖階段，已拆除／未來牆不取）。" },
    excludeTypeNames: { type: "array", items: { type: "string" }, description: "排除的 Wall Type 名稱（完成面／立板等薄型 Type，與隔間牆圖例共用判定紀錄）。比對原名或去掉 typeNameStripRegex 後綴的名稱。" },
    typeNameStripRegex: { type: "string", description: "Type 名稱比對前去除的後綴，預設 `__Wall(Cut|Custom|Gray).*$`（同隔間牆圖例）。" },
    excludeWallIds: { type: "array", items: { type: "number" }, description: "排除的牆或房間分隔線 ElementId。" },
    additionalLines: { type: "array", items: { type: "array", items: { type: "number" } }, description: "Agent 補線 [[x0,y0,x1,y1],…]（m，模型座標）：封閉無牆開口、分隔同一面內的 Room。" },
    includeRoomSeparationLines: { type: "boolean", description: "房間分隔線也當邊界，預設 false（規則只取牆與帷幕牆；無牆開口由 Agent 判斷補線或啟用）。" },
    joinAtColumns: { type: "boolean", description: "牆在柱處斷開時穿過柱自動接合：如 FILLET 兩線延伸取交點；平行錯開的對側牆各延伸至柱中心再以垂直短線接合（不以端點斜接），預設 true。" },
    extendToleranceM: { type: "number", description: "自由端延伸容許距離（m），預設 max(0.3, 最大半牆厚+0.05)。未接合牆的端點沿方向延伸至此距離內最近的牆心線。" },
    cutPlaneOnly: { type: "boolean", description: "只取跨越視圖剖切面高度的牆，預設 true（低於剖切面的矮牆另依 includeLowWalls）。" },
    includeLowWalls: { type: "boolean", description: "cutPlaneOnly 時，底部在本樓層、低於剖切面、高度 ≥ lowWallMinHeightM 且 Room Bounding 的矮牆（挑空女兒牆等）也取牆心線，預設 true；回傳 LowWalls 清單。" },
    lowWallMinHeightM: { type: "number", description: "矮牆最小高度（m，牆頂至樓層），預設 0.6。" },
};

export const expInteriorReviewTools: Tool[] = [
    {
        name: "create_interior_area_plan",
        title: "建立室裝申請面積 Area Plan（牆心線封閉面 → Area）",
        description:
            "Build the faces of a plan view's room-bounding wall / curtain-wall centrelines (columns bridged, same rules as get_view_wall_centerline_faces) and create them as Areas in the Area Plan of the Area Scheme " +
            "`室內裝修執照申請面積` for that level (Area Plan created if missing): area boundary lines on every closed centreline, one Area per face named/numbered from the Room(s) whose location point is inside, " +
            "Area parameter `室裝申請範圍` set from the room (Yes if any room in the face is Yes), and the `室裝_非申請範圍` hatch Filled Region over every non-application Area. " +
            "Use dryRun=true first (lists faces, names, application flags, parameter binding status). 室裝審查 A2 面積計算; then create_area_calculation_drafting_view source=area.",
        inputSchema: {
            type: "object",
            properties: {
                ...wallCenterlineProps,
                areaSchemeName: { type: "string", description: "面積方案名稱，預設 `室內裝修執照申請面積`（找不到即錯誤）。" },
                areaPlanName: { type: "string", description: "新建 Area Plan 的名稱（選填）。" },
                applicationParameterName: { type: "string", description: "Area 的申請範圍 Yes/No 參數，預設 `室裝申請範圍`。" },
                bindApplicationParameter: { type: "boolean", description: "參數未綁定 Areas 時加綁（Instance）。須經使用者同意，預設 false。" },
                faceOverrides: { type: "array", items: { type: "object" }, description: "逐面覆寫 [{faceId, application, name, number, skip}]（Agent 判斷 Mixed 面、無 Room 面）。" },
                skipSliverFaces: { type: "boolean", description: "無 Room 的夾縫面（雙牆之間）不建 Area，預設 true。" },
                replaceExisting: { type: "boolean", description: "該層已有 Area 時刪除既有 Area、面積邊界線、非申請斜線後重建，預設 false（有既有 Area 即停止）。" },
                nonApplicationFilledRegionTypeName: { type: "string", description: "非申請範圍斜線 Filled Region Type，預設 `室裝_非申請範圍`（找不到不自動建立）。" },
                dryRun: { type: "boolean", description: "true = 只回傳計畫，不寫入。" },
            },
        },
    },
    {
        name: "get_view_wall_centerline_faces",
        title: "視圖牆心線封閉面（面積計算用，唯讀）",
        description:
            "Read-only. Collect the wall centrelines of a plan view (walls cut by the view, current view phase; location lines offset to the wall centre), room separation lines and Agent-added lines, " +
            "extend unjoined wall ends to the nearest centreline, split at all intersections and build the closed faces of the planar graph. Each placed Room of the view phase is mapped to the face containing its location point. " +
            "Returns faces (FaceId, area m², rooms, Application/NonApplication/Mixed/NoRoom status, sliver flag, neighbours, wall ids, optional outline), rooms (face, face area vs room wall-centre area, notes), " +
            "SuggestedAreaGroups (contiguous application faces), free ends, extensions, thin walls and excluded walls. The Agent decides how to combine faces (areaGroups) or adds lines, then calls " +
            "create_area_calculation_drafting_view with source=wallCenterline and the same centreline parameters (室裝審查 A2 面積計算).",
        inputSchema: {
            type: "object",
            properties: {
                ...wallCenterlineProps,
                thinWallMaxWidthM: { type: "number", description: "列為薄牆（ThinWalls，供判斷是否排除）的厚度上限，預設 0.05 m。" },
                includeGeometry: { type: "boolean", description: "回傳每個面的外框座標（m），預設 false。" },
            },
        },
    },
    {
        name: "get_room_area_decomposition",
        title: "Room 牆心邊界面積分割（矩形/三角形/梯形/扇形）",
        description:
            "Read rooms' wall-centre boundaries (SpatialElementBoundaryOptions = Center by default) and split each polygon into rectangles / triangles / trapezoids, arcs into sectors (π*r*r*θ/360) or segments. " +
            "Returns per piece: vertices (mm), dimensions (m, 2 decimals), area (㎡, computed from the rounded dimensions so the formula checks on a calculator), and a formula line like `1. 12.00*8.50=102.00`. " +
            "Read-only. Used for 室裝審查 A2 面積計算 / A1 申請面積. See domain/interior-review-drawings.md.",
        inputSchema: {
            type: "object",
            properties: {
                roomIds: { type: "array", items: { type: "number" }, description: "Room ElementId 清單。與 levelName 擇一。" },
                levelName: { type: "string", description: "樓層名稱；取該層所有已放置房間（依房號排序）。" },
                boundaryLocation: {
                    type: "string",
                    enum: ["Center", "Finish", "CoreCenter", "CoreBoundary"],
                    description: "邊界位置，預設 Center（牆心，室裝面積計算規則）。",
                },
                sweepAngleDeg: sweepAngleProp,
                startNumber: { type: "number", description: "分割塊起始編號，預設 1（跨房間連續編號）。" },
            },
        },
    },
    {
        name: "get_ceiling_boundaries",
        title: "讀取天花板邊界並依 Ceiling Type 分組計算",
        description:
            "Read Ceiling element boundaries (Ceiling.SketchId sketch profile, Revit 2022+; falls back to the bottom face edges), filter by `室裝申請範圍`=Yes rooms by default (unless ceilingIds are given), " +
            "and optionally split them into rectangles / triangles / trapezoids / sectors (cancelling opposite pairs and absorbing deductions per Type). " +
            "Results are grouped by Ceiling Type with per-type totals, Drafting View formula lines (`合計：xx.xx㎡`), and sheet-ready formula text (`SheetFormulaText`) for 室裝審查 A3 天花材料數量計算. Read-only.",
        inputSchema: {
            type: "object",
            properties: {
                ceilingIds: { type: "array", items: { type: "number" }, description: "Ceiling（或族群名稱含「天花」的其他品類元件）ElementId 清單。" },
                levelName: { type: "string", description: "樓層名稱（取該層所有天花板）。" },
                viewId: { type: "number", description: "只取此視圖中可見的天花板（可與 levelName 併用）。" },
                contextViewId: { type: "number", description: "選填：圖面方向來源的天花平面視圖（用於左上到右下排序）。" },
                restrictToApplicationRooms: { type: "boolean", description: "只計算與 `室裝申請範圍`=Yes 房間重疊（≥5%）的天花板，未指定 ceilingIds 時預設 true。" },
                ...ceilingFamilyProps,
                roomParameterName: { type: "string", description: "申請範圍房間參數名，預設 `室裝申請範圍`。" },
                phaseName: { type: "string", description: "房間階段名稱（選填）。" },
                cancelOppositePieces: { type: "boolean", description: "同 Type 內移除一加一減相同分塊，預設 true。" },
                includeDecomposition: { type: "boolean", description: "是否回傳分割塊與計算式，預設 true。" },
                sweepAngleDeg: sweepAngleProp,
                startNumber: { type: "number", description: "分割塊起始編號，預設 1。" },
            },
        },
    },
    {
        name: "create_ceiling_quantity_review",
        title: "天花材料數量計算式（依 Type 置於圖紙／天花視圖）",
        description:
            "A3 天花材料數量計算（圖紙呈現文字）：讀取申請範圍內 Ceiling（依邊界分割，省略 Area Plan 與補線），分 Ceiling Type 產出純計算式 Text Note（Type 名稱、各塊算式以 + 串接、自動換行、=合計㎡，不列圓圈編號；Drafting View 不放上圖紙），" +
            "放置於目標 A3 Sheet 或天花平面視圖（並包成 Group `<樓層>_天花材料數量計算`）。先 dryRun=true 預覽。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "目標視圖 ID（A3 ViewSheet 或裝修後 Ceiling Plan），預設作用中視圖。" },
                sourceViewId: { type: "number", description: "讀取天花板及 Crop View 方向的天花平面視圖 ID（當 viewId 為 ViewSheet 時可指定，未給則自動讀取圖紙上的 CeilingPlan 視埠）。" },
                ceilingIds: { type: "array", items: { type: "number" }, description: "選填：指定 Ceiling ElementId。" },
                levelName: { type: "string", description: "選填：樓層名稱。" },
                restrictToApplicationRooms: { type: "boolean", description: "只計算 `室裝申請範圍`=Yes 房間內的天花，未指定 ceilingIds 時預設 true。" },
                ...ceilingFamilyProps,
                roomParameterName: { type: "string", description: "申請範圍房間參數名，預設 `室裝申請範圍`。" },
                phaseName: { type: "string", description: "房間階段名稱（選填）。" },
                cancelOppositePieces: { type: "boolean", description: "同 Type 內移除一加一減相同分塊，預設 true。" },
                sweepAngleDeg: sweepAngleProp,
                textWrapWidthMm: { type: "number", description: "算式每行最大紙面寬度（mm），預設 100（0＝不換行）。" },
                columnGapMm: { type: "number", description: "多欄排列時欄間距（紙面 mm），預設 12。" },
                blockGapMm: { type: "number", description: "各 Type 區塊垂直間距（紙面 mm），預設 6。" },
                maxColumnHeightMm: { type: "number", description: "單欄最大高度（紙面 mm），超過則換至右欄，預設 250。" },
                groupName: { type: "string", description: "Group 名稱，預設 `<樓層>_天花材料數量計算`。" },
                clearExisting: { type: "boolean", description: "重跑前刪除同視圖同名舊 Group，預設 true。" },
                placeTextNote: { type: "boolean", description: "是否建立 Text Note，預設 true。" },
                dryRun: { type: "boolean", description: "true = 只回傳計算式與預覽，不修改模型。" },
                ...textTypeProps,
            },
        },
    },
    {
        name: "create_area_calculation_drafting_view",
        title: "建立面積計算圖 Drafting View（單線圖＋編號＋計算式）",
        description:
            "Create a Drafting View area-calculation drawing (室裝審查 A2 面積計算 / A3 天花材料數量計算): single-line boundary + split lines (Detail Lines), a piece number at each piece centre drawn as a Detail Line circle + centred number Text Note (no Unicode circled digits; or a Generic Annotation family if given), " +
            "edge lengths as rotated Text Notes (m with 2 decimals), a `局部面積詳圖` table under the drawing for pieces whose dimensions do not fit (each dimension is labelled once, either in the drawing or in the table), and one calculation Text Note: title, `1. 12.00*8.50=102.00` …, `申請面積合計：xxx.xx ㎡` (rooms) or per Ceiling Type `<Type> 面積計算：` … `合計：xx.xx㎡` + `天花面積合計：xxx.xx ㎡` (plus `SheetFormulas` for placing on A3 sheets). " +
            "source=room also draws the whole level (other rooms of the same level/phase, or those visible in contextViewId) as single-line wall-centre outlines, with non-application rooms filled by the `室裝_非申請範圍` hatch Filled Region (includeContextRooms, default true). " +
            "source=wallCenterline (A2 rule): the whole view's wall centrelines are the single-line base; each areaGroups entry (faces from get_view_wall_centerline_faces) is unioned into one closed polyline and decomposed; non-application faces get the hatch. " +
            "source=ceiling (A3 rule): follows the same decomposition, m labels, detail table, opposite cancellation, additive-only deduction merging and Crop View rotation as A2, omitting Area Plan and wall-centre auto-joining/patching — drawing single lines directly from Ceiling boundaries (non-application ceilings drawn as unlabelled single-line outlines). " +
            "The drawing is rotated to match the Crop View direction of the source Floor/Ceiling Plan (pass its id as viewId, also with source=area): base lines, split lines, hatch, numbers and edge labels rotate together, text stays readable, and areas are still computed from unrotated geometry. " +
            "Pieces are numbered from top-left to bottom-right of the rotated drawing (rows by top edge, then left to right) across all Areas/Rooms of the level (or within each Type for source=ceiling). " +
            "Use dryRun=true to preview the formula text without touching the model.",
        inputSchema: {
            type: "object",
            properties: {
                source: { type: "string", enum: ["area", "wallCenterline", "room", "ceiling"], description: "來源：area（A2 面積計算採用：Area Plan 中 `室裝申請範圍`=Yes 的 Area，各自分割；給 areaPlanId 時預設）、wallCenterline（直接用視圖牆心線封閉面；給 viewId 時預設）、room（舊法：Room 牆心邊界）或 ceiling（Ceiling 邊界，依 Type 分組）。" },
                areaPlanId: { type: "number", description: "source=area：Area Plan 視圖 ID（或用 levelName＋areaSchemeName）。其他 Area 畫單線底圖，非申請 Area 加斜線。" },
                areaSchemeName: { type: "string", description: "source=area 以 levelName 找 Area Plan 時的面積方案，預設 `室內裝修執照申請面積`。" },
                ...wallCenterlineProps,
                viewId: { type: "number", description: "來源裝修後 Floor Plan 視圖 ID：圖面方向跟此視圖的 Crop View 一致，並作為預設視圖名稱前綴。source=area 請務必一併給（未給則依 Area Plan 方向並警告）；wallCenterline：同時是取牆心線的視圖，預設作用中視圖；room：決定方向，未給用 contextViewId；ceiling：同時篩選可見天花，方向優先用 contextViewId。只給 viewId、未給 source／areaPlanId 時，source 預設為 wallCenterline。" },
                areaGroups: { type: "array", items: { type: "array", items: { type: "number" } }, description: "wallCenterline：計算範圍面組 [[FaceId,…],…]，每組聯集成一個封閉聚合線後分割（FaceId 取自 get_view_wall_centerline_faces，參數須相同）。未給用 SuggestedAreaGroups。" },
                hatchFaceIds: { type: "array", items: { type: "number" }, description: "wallCenterline：加非申請範圍斜線的面。未給＝含非申請 Room 且不在 areaGroups 的面。" },
                drawDanglingSegments: { type: "boolean", description: "wallCenterline：底圖是否畫未封閉的懸空牆心線段，預設 true。" },
                elementIds: { type: "array", items: { type: "number" }, description: "Room 或 Ceiling（含族群名稱含「天花」的其他品類元件）ElementId 清單。與 levelName 擇一。" },
                mergeRoomBoundaries: { type: "boolean", description: "先合併同樓層同階段的申請範圍 Room，再保留孔洞與分離區塊分割計算。建議明列 elementIds 並先 dryRun。" },
                levelName: { type: "string", description: "樓層名稱。room：取該層 `室裝申請範圍`=Yes 的 Room（限單一階段，見 phaseName）；ceiling：該層全部 Ceiling。" },
                phaseName: { type: "string", description: "room + levelName 時的 Room 建立階段，預設有申請範圍 Room 的最後階段（裝修後）。" },
                includeContextRooms: { type: "boolean", description: "room：整層單線底圖，預設 true。同樓層同階段（或 contextViewId 可見）的其他 Room 也畫牆心單線，非申請範圍（`室裝申請範圍`≠Yes）加斜線 Filled Region；這些 Room 不編號、不標邊長、不列計算式。重疊線段不重複繪製。" },
                includeContextCeilings: { type: "boolean", description: "ceiling：是否在 Drafting View 繪製非申請範圍天花的單線底圖（不編號、不標尺寸、不列計算式），預設 true。" },
                restrictToApplicationRooms: { type: "boolean", description: "ceiling：只計算位於 `室裝申請範圍`=Yes 房間範圍內的天花板（未指定 elementIds 時預設 true）。" },
                ...ceilingFamilyProps,
                roomParameterName: { type: "string", description: "ceiling：申請範圍房間參數名，預設 `室裝申請範圍`。" },
                contextViewId: { type: "number", description: "選填。room：底圖 Room 改取此平面視圖中可見的 Room（整個 view），未給 viewId 時也決定圖面方向；ceiling：圖面方向來源的平面視圖。" },
                nonApplicationFilledRegionTypeName: { type: "string", description: "非申請範圍斜線 Filled Region Type 名稱，預設 `室裝_非申請範圍`（找不到不自動建立，只警告）。" },
                boundaryLocation: { type: "string", enum: ["Center", "Finish", "CoreCenter", "CoreBoundary"], description: "Room 邊界位置，預設 Center。" },
                sweepAngleDeg: sweepAngleProp,
                startNumber: { type: "number", description: "起始編號，預設 1。" },
                viewName: { type: "string", description: "Drafting View 名稱。預設＝平面視圖（viewId）名稱前綴（第一個 `_` 或 ` - ` 之前）＋`_面積計算`／`_天花材料數量計算`，例「宿舍1FL_規劃平面圖_裝修後」→「宿舍1FL_面積計算」；未給 viewId 用樓層名。source=area 時請一併給 viewId（建 Area 的平面視圖）。" },
                existingViewPolicy: { type: "string", enum: ["suffix", "reuse", "error"], description: "同名視圖已存在時：suffix（另建 _2，預設）、reuse（畫進既有視圖）、error。" },
                scale: { type: "number", description: "新視圖比例（100 = 1:100），預設 100。" },
                title: { type: "string", description: "計算式標題。預設 room：`<樓層> 室裝 申請面積計算：`；ceiling：無。" },
                totalLabel: { type: "string", description: "room 合計前綴，預設 `申請面積合計：`。" },
                lineStyleName: { type: "string", description: "外框 Detail Line 線型名稱（選填）。" },
                splitLineStyleName: { type: "string", description: "分割線線型名稱（選填，預設同外框）。" },
                drawSplitLines: { type: "boolean", description: "是否畫分割線，預設 true。" },
                drawNumbers: { type: "boolean", description: "是否放圓圈編號（畫圓＋數字），預設 true。計算式每行編號同樣畫圓。" },
                drawEdgeLabels: { type: "boolean", description: "是否放邊長文字（垂直邊旋轉 90°），預設 true。單位見 edgeLabelUnit。" },
                edgeLabelUnit: { type: "string", enum: ["m", "cm"], description: "邊長單位，預設 m（2 位小數加 m，如 2.10 m）。" },
                drawDetailTable: { type: "boolean", description: "大圖正下方加「局部面積詳圖」表：尺寸放不進自身分塊者與扇形／弓形／含扣除項改列詳圖，大圖只留圈號。預設 true（edgeLabelUnit=cm 時不適用）。" },
                detailColumns: { type: "number", description: "詳圖表欄數，預設依大圖寬度計算。" },
                detailCellWidthMm: { type: "number", description: "詳圖每格最小寬（紙上 mm），預設 33。" },
                detailCellHeightMm: { type: "number", description: "詳圖每格高（紙上 mm），預設 17。" },
                detailGapMm: { type: "number", description: "大圖下緣至詳圖表的間距（紙上 mm），預設 6。" },
                targetViewId: { type: "number", description: "畫進指定的既有 Drafting View（沿用其比例與圖紙視埠）。dryRun 時回傳該視圖現有圖元分類 TargetView。" },
                replaceGenerated: { type: "boolean", description: "須配合 targetViewId。新圖畫完後在同一交易刪除該視圖先前由工具產生的圖元（Detail Line、Filled Region、數字／算式／尺寸文字），並把視埠移回原左下角；說明文字、群組、釘選及其他圖元保留（KeptElements）。手繪 Detail Line 無法分辨，會一併刪除，請先 dryRun 核對並經使用者確認。預設 false。" },
                cancelOppositePieces: { type: "boolean", description: "移除一加一減的相同分塊（弧牆兩側皆為申請範圍時，一側扣扇形、另一側加回；ceiling 於同 Type 內執行），合計不變、編號減少；回傳 CancelledPairs。預設 true。false＝各 Area/Ceiling 分塊各自完整列出。" },
                deductionLineStyleName: { type: "string", description: "局部面積詳圖中扣除形狀的虛線線型名稱（專案既有線型），預設 `<Hidden>`。圈號一律為加項：扣除分塊（例：樓梯中空）併入所屬加項分塊的算式，不另編號；回傳 MergedDeductions，無法併入者列 UnmergedDeductionNumbers。" },
                includePieces: { type: "boolean", description: "是否回傳每塊頂點明細 Pieces，預設 true；只要算式與合計時設 false 可縮短輸出。" },
                numberSymbolFamilyName: { type: "string", description: "選填：圓圈編號用的 Generic Annotation 族群名稱；未給則畫圓（Detail Line）＋圓心數字 Text Note。" },
                numberSymbolTypeName: { type: "string", description: "選填：該族群的類型名稱。" },
                numberParameterName: { type: "string", description: "Generic Annotation 內寫入編號的參數名，預設 `編號`。" },
                labelTextNoteTypeName: { type: "string", description: "編號／邊長文字的 TextNoteType 名稱（預設同 textNoteTypeName）。" },
                labelTextNoteTypeId: { type: "number", description: "編號／邊長文字的 TextNoteType ElementId。" },
                ...textTypeProps,
                textX: { type: "number", description: "計算式左上角 X（mm，Drafting View 座標，即旋轉後的圖面座標）。未給則放在圖形右側。" },
                textY: { type: "number", description: "計算式左上角 Y（mm，同上）。未給則與圖形頂端齊。" },
                dryRun: { type: "boolean", description: "true = 只回傳分割與計算式，不建立視圖。預設 false。" },
            },
        },
    },
    {
        name: "create_walking_distance_review",
        title: "步行距離／重複步距檢討文字",
        description:
            "Walking-distance / repeated-distance review (室裝審查 A2 步行距離、重複步距). Reads Detail Groups named `步行距離L<n>` in the view, sums their main-path Detail Line lengths (m), " +
            "finds the start room (the chain end not in an exit/stair room) and counts segments inside or crossing that room as the repeated distance. " +
            "Produces `L1(往B梯): 12.00+15.50+8.25=35.75<50M.....OK` and `L1: 12.00<25M.....OK` as a Text Note (placeTextNote=false returns the text only).",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "Group 所在平面視圖 ID，預設作用中視圖。" },
                groupNamePrefix: { type: "string", description: "Group 名稱前綴，預設 `步行距離L`（後接數字；數字後的文字如 `(往B梯)` 會當標籤）。" },
                labels: { type: "object", description: "路徑標籤對照，例 {\"L1\":\"往B梯\"}，優先於 Group 名稱後綴。", additionalProperties: { type: "string" } },
                mainPathLineStyle: { type: "string", description: "主路徑線型名稱，預設 `步行距離_主路徑`；找不到時改用群組內所有非箭頭線。" },
                arrowLineStyle: { type: "string", description: "方向箭頭線型名稱（不計入長度），預設 `步行距離_方向箭頭`。" },
                walkingLimitM: { type: "number", description: "步行距離限值（m），預設 50。請依用途與構造確認法規值。" },
                repeatLimitM: { type: "number", description: "重複步距限值（m），預設 25。" },
                roomIds: { type: "array", items: { type: "number" }, description: "判斷用房間；預設取視圖樓層所有房間。" },
                boundaryLocation: { type: "string", enum: ["Center", "Finish", "CoreCenter", "CoreBoundary"], description: "房間範圍邊界位置，預設 Finish。" },
                exitRoomKeywords: { type: "array", items: { type: "string" }, description: "出口（梯）房間名稱關鍵字，用來判斷路徑終點，預設 [\"梯\",\"Stair\",\"STAIR\"]。" },
                repeatMeasure: { type: "string", enum: ["segment", "clipped"], description: "segment（預設，依繪製原則：線段在房間內或與邊界相交即整段計入）或 clipped（只計房間內長度）。" },
                mergeCollinear: { type: "boolean", description: "相連共線線段合併為一項，預設 true。" },
                titlePrefix: { type: "string", description: "標題前綴（如 `B棟 3F`），預設視圖樓層名。標題為 `<前綴> 步行距離檢討：`。" },
                placeTextNote: { type: "boolean", description: "是否建立 Text Note，預設 true；false 只回傳文字。" },
                ...textTypeProps,
            },
        },
    },
    {
        name: "create_egress_walking_distance_review",
        title: "逃生門自動步行距離／重複步距檢討",
        description:
            "Automatic walking-distance review (室裝審查 A2 步行距離、重複步距) with no hand-drawn paths. In a floor plan view: rooms with the Yes/No parameter `室裝申請範圍`=Yes " +
            "and `居室`=Yes in the visible plan are the start rooms; exits = doors with the instance Yes/No parameter `逃生門`=Yes (the route ends where it first touches the door on the approach side — it never passes through the door and turns back) plus stairs per stairDirection: auto (default) = none on the evacuation level (1FL: doors only), head of a DOWN-run on floors above it, foot of an UP-run on floors below it. " +
            "Ignores furniture and furniture systems and draws straight line segments. Uses Revit Path of Travel (FindShortestPaths) from room boundary corners (inset) to find each room's farthest point and its shortest route to the nearest exit door; " +
            "repeated distance = path segments inside or crossing the start room. Draws Detail Lines (style `步行距離_主路徑`), an arrow toward the second exit (style `步行距離_方向箭頭`), " +
            "an `L<n>` tag, groups each path as `<樓層>_步行距離L<n>(<房號>往<出口>)` and places the review Text Note. Run dryRun=true first.",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "裝修後平面視圖 ID（視圖階段決定房間與門），預設作用中視圖。" },
                roomIds: { type: "array", items: { type: "number" }, description: "選填：限縮可見起點，仍須同時勾選室裝申請範圍與居室。" },
                roomParameterName: { type: "string", description: "房間申請範圍 Yes/No 參數名，預設 `室裝申請範圍`。" },
                exitDoorParameterName: { type: "string", description: "門 Instance Yes/No 參數名，預設 `逃生門`。" },
                useStairs: { type: "boolean", description: "false＝不取樓梯（同 stairDirection:none），預設 true。" },
                stairDirection: { type: "string", enum: ["auto", "down", "up", "any", "none"], description: "樓梯終點方向。auto（預設）：避難層不取樓梯、避難層以上只取往下梯段（梯段上端後 0.3m）、避難層以下只取往上梯段（梯段下端前 0.3m）。與同名梯間的逃生門重複時保留門。" },
                evacuationLevelName: { type: "string", description: "避難層名稱，預設名稱為 1F/1FL 的樓層（無則取標高最接近 0 者）。" },
                excludeRoomNameKeywords: { type: "array", items: { type: "string" }, description: "額外排除的室名關鍵字，預設空清單。" },
                walkingLimitM: { type: "number", description: "步行距離限值（m），預設 50。" },
                repeatLimitM: { type: "number", description: "重複步距限值（m），預設 25。" },
                repeatMeasure: { type: "string", enum: ["segment", "clipped"], description: "segment（預設）或 clipped。" },
                boundaryLocation: { type: "string", enum: ["Center", "Finish", "CoreCenter", "CoreBoundary"], description: "重複步距判斷用房間邊界，預設 Finish。" },
                groupNamePrefix: { type: "string", description: "Group 名稱前綴，預設 `<樓層>_步行距離L`（GroupType 名全專案唯一，需含樓層）。" },
                mainPathLineStyle: { type: "string", description: "主路徑線型，預設 `步行距離_主路徑`。" },
                arrowLineStyle: { type: "string", description: "方向箭頭線型，預設 `步行距離_方向箭頭`。" },
                startInsetM: { type: "number", description: "候選起點自房間角點往房心內縮距離（m），預設 0.3。" },
                arrowLengthM: { type: "number", description: "方向箭頭長度（m），預設 1.5。" },
                drawDirectionArrows: { type: "boolean", description: "複數逃生口時畫往第二近出口的方向箭頭，預設 true。" },
                labelPaths: { type: "boolean", description: "在起點放 `L<n>` 文字，預設 true。" },
                labelSegments: { type: "boolean", description: "在主路徑每段中點標註長度(m,2 位小數,與計算式各項一致),文字與線段平行,預設 true。" },
                segmentLabelSuffix: { type: "string", description: "線段長度標註後綴,預設空字串(例:\"m\")。" },
                clearExisting: { type: "boolean", description: "先刪除同前綴的舊 GroupType（含其實例）與同標題的舊步行距離檢討文字，預設 true。" },
                stackPartitionText: { type: "boolean", description: "建立步行距離文字（圖的右側）後，把同視圖的 `<樓層>_隔間牆數量計算` Group 移到其下方、靠左對齊，預設 true。" },
                partitionGroupName: { type: "string", description: "隔間牆數量計算 Group 名，預設 `<樓層>_隔間牆數量計算`。" },
                titlePrefix: { type: "string", description: "檢討標題前綴，預設樓層名。" },
                placeTextNote: { type: "boolean", description: "是否建立檢討 Text Note，預設 true。" },
                createMissingLineStyles: { type: "boolean", description: "線型不存在時建立 Lines 子類別（主路徑紅色線寬 5、箭頭紅色線寬 2），預設 true。" },
                dryRun: { type: "boolean", description: "true = 只計算並回傳路徑與檢討文字，不建立任何元素。" },
                ...textTypeProps,
            },
        },
    },
    {
        name: "match_rooms_across_phases",
        title: "跨階段房間比對（申請範圍）",
        description:
            "Compare rooms between two phases (default 使照階段 → 規劃階段) on each level by overlap area, to propagate the Yes/No parameter `室裝申請範圍` from pre-renovation rooms to post-renovation rooms. " +
            "For every target-phase room: overlap with source rooms that are Yes / target room area = ratio; ratio ≥ threshold → proposal Yes, reviewMin ≤ ratio < threshold → 需確認, else No. " +
            "Also reports source Yes rooms that are not ≥95% covered by target rooms. Read-only unless apply=true.",
        inputSchema: {
            type: "object",
            properties: {
                sourcePhase: { type: "string", description: "來源階段名，預設 `使照階段`。" },
                targetPhase: { type: "string", description: "目標階段名，預設 `規劃階段`。" },
                parameterName: { type: "string", description: "Yes/No 參數名，預設 `室裝申請範圍`。" },
                levelNames: { type: "array", items: { type: "string" }, description: "只比對這些樓層；未給則全部。" },
                threshold: { type: "number", description: "判定 Yes 的重疊比例，預設 0.05（部分重疊即整間 Yes）。" },
                reviewMin: { type: "number", description: "列為「需確認」的最低比例，預設 0.01。" },
                apply: { type: "boolean", description: "true = 將提案 Yes 寫入目標房間；預設 false（唯讀）。" },
                setNoForUnmatched: { type: "boolean", description: "apply 時，目前為 Yes 但比例 < reviewMin 的目標房間改為 No，預設 false。" },
            },
        },
    },
    {
        name: "create_fire_compartment_review",
        title: "防火區劃面積檢討文字（建技規 §79）",
        description:
            "Fire-compartment area review text (建技規 §79, 室裝審查 A2 防火區劃檢討). For each compartment, takes either Filled Region ids (boundary is split automatically into ① pieces labelled `①` + `<長>*<寬>=<面積>㎡`, edge lengths in m) " +
            "or manual piece areas, and produces `ⓐ=①+②…` / `=a+b…` / `=合計㎡`, `區劃一ⓐ=850.00㎡≦1500㎡.....OK` and `本層申請區劃為區劃X.....OK` as Text Notes. placeTextNote=false returns the text only.",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "放置文字的視圖 ID，預設作用中視圖。" },
                compartments: {
                    type: "array",
                    description: "區劃清單（ⓐⓑⓒ 依序編碼，分割塊編號跨區劃連續）。",
                    items: {
                        type: "object",
                        properties: {
                            name: { type: "string", description: "區劃名稱，例 `區劃一`。" },
                            filledRegionIds: { type: "array", items: { type: "number" }, description: "此區劃的 Filled Region ID（自動分割計算）。" },
                            pieces: {
                                type: "array",
                                description: "手動分割塊（無 Filled Region 時）。",
                                items: {
                                    type: "object",
                                    properties: {
                                        areaM2: { type: "number", description: "面積（㎡）。" },
                                        expression: { type: "string", description: "選填：算式，例 `12.00*8.50`。" },
                                    },
                                    required: ["areaM2"],
                                },
                            },
                            areaM2: { type: "number", description: "僅有總面積時直接給（無分割塊）。" },
                            sumX: { type: "number", description: "總和式位置 X（mm），預設分割塊中心；無位置時併入檢討文字。" },
                            sumY: { type: "number", description: "總和式位置 Y（mm）。" },
                        },
                        required: ["name"],
                    },
                },
                applicationCompartment: { type: "string", description: "本層申請區劃名稱，例 `區劃二`；產生 `本層申請區劃為區劃二.....OK`。" },
                limitM2: { type: "number", description: "區劃面積上限，預設 1500。" },
                header: { type: "string", description: "檢討標題，預設 `■本層依建築技術規則第79條防火區劃檢討：`。" },
                articleText: { type: "string", description: "選填：標題下的條文文字。" },
                annotatePieces: { type: "boolean", description: "Filled Region 分割塊是否標 `①` + 算式，預設 true。" },
                drawSplitLines: { type: "boolean", description: "是否畫分割線（Detail Line），預設 true。" },
                splitLineStyleName: { type: "string", description: "分割線線型名稱（選填）。" },
                drawEdgeLabels: { type: "boolean", description: "是否標邊長（m，2 位小數），預設 true。" },
                sweepAngleDeg: sweepAngleProp,
                startNumber: { type: "number", description: "分割塊起始編號，預設 1。" },
                startLetterIndex: { type: "number", description: "區劃代號起始（0 = ⓐ），預設 0。" },
                labelTextNoteTypeName: { type: "string", description: "分割塊／總和式文字的 TextNoteType 名稱。" },
                labelTextNoteTypeId: { type: "number", description: "分割塊／總和式文字的 TextNoteType ElementId。" },
                placeTextNote: { type: "boolean", description: "是否建立 Text Note，預設 true；false 只回傳文字。" },
                ...textTypeProps,
            },
            required: ["compartments"],
        },
    },
    {
        name: "create_partition_wall_review",
        title: "隔間牆尺寸標記、數量計算（室裝 A2）",
        description:
            "In a post-renovation floor plan: pick partition walls (every wall type by default, narrowed by includeTypeKeywords/excludeTypeKeywords/excludeTypeNames — pass the same excludeTypeNames as create_scope_wall_legend for finish layers / trim boards; type-name suffixes `__WallCut/__WallCustom/__WallGray…` are stripped for grouping), " +
            "created in the view's phase (newOnly) and bordering a room with `室裝申請範圍`=Yes. Places a dimension per straight wall between the wall's own two end faces (net length; lengthMode net, default; no reference lines) and the calculation uses the same net lengths " +
            "and one Text Note per level: per type `<說明>：`, `(11.58+2.43)*3.84=53.88㎡*2=107.76㎡` (double-sided; single-sided keywords skip *2), `合計：xx.xx㎡`. 說明 = Wall Type Description or the type name. Run dryRun=true first.",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "裝修後平面視圖 ID，預設作用中視圖。" },
                includeTypeKeywords: { type: "array", items: { type: "string" }, description: "Wall Type 名稱需含的關鍵字；預設空＝全部（配合 newOnly 即規劃階段所有 Type）。" },
                excludeTypeKeywords: { type: "array", items: { type: "string" }, description: "排除關鍵字。" },
                excludeTypeNames: { type: "array", items: { type: "string" }, description: "排除的 Type 名稱（去後綴後完全相符），與圖例相同的薄型完成面/立板清單。" },
                typeNameStripRegex: { type: "string", description: "分組前自 Type 名移除的後綴 regex，預設 `__Wall(Cut|Custom|Gray).*$`。" },
                singleSidedKeywords: { type: "array", items: { type: "string" }, description: "單面計算（不乘 2）的 Type 關鍵字，預設 [\"單面\",\"面層\",\"吸音\"]。" },
                newOnly: { type: "boolean", description: "只取建立階段＝視圖階段的牆（新設），預設 true。" },
                restrictToApplicationRooms: { type: "boolean", description: "只取兩側任一側為 `室裝申請範圍`=Yes 房間的牆，預設 true。" },
                roomParameterName: { type: "string", description: "房間 Yes/No 參數名，預設 `室裝申請範圍`。" },
                drawDimensions: { type: "boolean", description: "是否標牆心尺寸，預設 true。" },
                dimensionTypeName: { type: "string", description: "標註類型名稱（cm、建築 tick）；未給用預設。" },
                relocateWalkingText: { type: "boolean", description: "未給 textX/textY 時，先把視圖中最新一份 `<樓層> 步行距離檢討：` 文字搬到圖的右側，計算式接在其下方靠左對齊，預設 true。" },
                deleteDuplicateWalkingText: { type: "boolean", description: "刪除較舊的重複步行距離檢討文字（DuplicateWalkingNoteIds），預設 false；先 dryRun 看清單。" },
                textWrapWidthMm: { type: "number", description: "計算式每行最大寬（紙面 mm），預設 100；超過時在 + - = 前換行，避免超出圖框。0＝不換行。" },
                dimensionOutward: { type: "boolean", description: "尺寸放在牆的房間外側,預設 true:無房間 > 非申請房間 > 申請房間;兩側同級時放面積較大的房間側。" },
                dimensionOffsetMm: { type: "number", description: "尺寸線離牆面的紙面距離（mm），預設 4。" },
                marker: { type: "string", description: "參照線 Comments 標記（重跑時清除），預設 `室裝_隔間牆尺寸`。" },
                wallFunctions: {
                    type: 'array',
                    items: { type: 'string' },
                    description: '只計 Wall Type 功能（WallFunction：Interior/Exterior/…）在此清單者，預設 ["Interior"]（與圖例 newWallFunctions 一致）；空陣列＝不篩選。排除者列在 FunctionExcludedTypes。',
                },
                deductOpenings: {
                    type: 'boolean',
                    description: '扣除牆上門窗開口（Host=該牆、視圖階段存在），預設 true；直接寫進同列算式：`(5.15+4.52)*3.60-(0.90*2.10*3+1.20*2.10)=26.62㎡*2=53.24㎡`。',
                },
                openingSize: {
                    type: 'string',
                    enum: ['nominal', 'rough'],
                    description: 'nominal（預設）= 門窗寬度*高度（與門窗表一致）；rough = 粗開口尺寸（無則用寬高）。',
                },
                lengthMode: { type: "string", enum: ["net", "center"], description: "net（預設）= 每道牆直接標自身兩端端面（淨長），計算式用淨長，不建任何參照線；找不到端面者（弧牆／斜接）不標並回報 NoNetEndWallIds。門窗封閉牆（infill，無底部約束參數）長高取實體範圍（InfillWalls）；牆上門窗以寬*高扣除（deductOpenings）；只計 Interior 牆（wallFunctions）；體積 0 的牆不計（ZeroSolidWallIds）。center = 牆心長度（舊版，需參照線）。" },
                useWallEndFaces: { type: "boolean", description: "兩端端面皆落在牆定位線端點（1mm）時直接標牆端面、不建參照線，預設 true；其餘牆才用參照線。結果回報 WallFaceDimensionCount／ReferenceLineDimensionCount。" },
                referenceLineStyleName: { type: "string", description: "center 模式參照線線型（Lines 子類別，缺少時建立）；未給用 `<Invisible lines>`。" },
                hideReferenceLineStyle: { type: "boolean", description: "center 模式：在視圖 V/G 關閉參照線線型子類別，預設 false。注意：實測參照線被隱藏時參照它的尺寸也會消失。" },
                groupName: { type: "string", description: "計算式 Text Note 的 Group 名，預設 `<樓層>_隔間牆數量計算`。" },
                clearExisting: { type: "boolean", description: "先刪除舊的參照線（連帶尺寸）與同名 Group，預設 true。" },
                titlePrefix: { type: "string", description: "標題前綴，預設樓層名。" },
                placeTextNote: { type: "boolean", description: "是否建立計算式 Text Note，預設 true。" },
                dryRun: { type: "boolean", description: "true = 只回傳牆清單與計算式。" },
                ...textTypeProps,
            },
        },
    },
    {
        name: "tag_doors_windows_in_view",
        title: "門窗標籤（室裝 A2）",
        description:
            "Tag doors and windows in a floor plan view with the project's door/window tag (default type of the tag category, or doorTagTypeName / windowTagTypeName). " +
            "By default only openings whose From/To room (view phase) has `室裝申請範圍`=Yes, skipping already-tagged ones. Reports Type Marks that are empty or not D/W/DW + number. Run dryRun=true first.",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "平面視圖 ID，預設作用中視圖。" },
                categories: { type: "array", items: { type: "string" }, description: "預設 [\"Doors\",\"Windows\"]。" },
                doorTagTypeName: { type: "string", description: "門標籤 `族群: 類型` 或類型名（包含比對）。" },
                windowTagTypeName: { type: "string", description: "窗標籤 `族群: 類型` 或類型名。" },
                restrictToApplicationRooms: { type: "boolean", description: "只標申請範圍房間的門窗，預設 true。" },
                roomParameterName: { type: "string", description: "預設 `室裝申請範圍`。" },
                skipTagged: { type: "boolean", description: "略過已有標籤者，預設 true。" },
                offsetMm: { type: "number", description: "標籤距牆面紙面距離（mm），預設 5。" },
                validPrefixes: { type: "array", items: { type: "string" }, description: "合法 Type Mark 前綴，預設 [\"DW\",\"D\",\"W\"]。" },
                dryRun: { type: "boolean", description: "true = 只回報將標註的數量與 Type Mark。" },
            },
        },
    },
    {
        name: "create_door_window_brief_schedules",
        title: "門窗簡表 D/W/DW（室裝 A2）",
        description:
            "Create per-level door/window brief schedules (2 columns 編號｜說明): one Schedule per Type Mark prefix (D, W, DW; D excludes DW) that occurs on the level, " +
            "filtered by Type Mark prefix and Level, not itemized, sorted by Type Mark, phase = phaseName. 說明 = type Description (or descriptionParameterName). Reports types whose description is empty. Run dryRun=true first.",
        inputSchema: {
            type: "object",
            properties: {
                levelName: { type: "string", description: "樓層名稱（必填）。" },
                phaseName: { type: "string", description: "明細表階段（例 `規劃階段`）。" },
                prefixes: { type: "array", items: { type: "string" }, description: "預設 [\"D\",\"W\",\"DW\"]。" },
                descriptionParameterName: { type: "string", description: "說明欄參數名，預設內建 Description。" },
                namePattern: { type: "string", description: "明細表名稱，預設 `{level}_門窗簡表_{prefix}`。" },
                markHeading: { type: "string", description: "預設 `編號`。" },
                descriptionHeading: { type: "string", description: "預設 `說明`。" },
                replaceExisting: { type: "boolean", description: "同名明細表先刪除再建，預設 true。" },
                dryRun: { type: "boolean", description: "true = 只回報各前綴的編號與缺說明的類型。" },
            },
            required: ["levelName"],
        },
    },
    {
        name: "create_scope_wall_legend",
        title: "裝修範圍、隔間牆圖例表格（室裝 A2）",
        description:
            "Build a Legend view table (圖例｜說　明): rows 申請範圍 (Filled Region Type `室裝_申請範圍`) → 非申請範圍 (`室裝_非申請範圍`) → ONE row 既有隔間牆 for all existing walls (any type; swatch is a Legend Component overridden in the legend view to solid gray RGB 160, no type/material change) → one row per 新設 wall type used in the plan view " +
            "(every type whose walls were created in the view phase; narrow with includeTypeKeywords/excludeTypeKeywords). NewWallTypes lists each new type with WidthMm, Layers, Function, Description and ThinCandidate (width <= thinWidthMm, default 50) so the agent can judge pure finish layers / trim boards and drop them via excludeTypeNames (record the judgement). Region swatches are Filled Regions; new-wall swatches copy an existing Legend Component and switch it to the wall type actually used in the plan (plan view), so hatch comes from the project's Wall Type settings. New walls also get a per-element view override in the plan view (and the same on their legend swatches): cut BACKGROUND = solid fill RGB(255,128,0) (overrideNewWallBackground/newWallBackgroundColor); types and materials are never changed. " +
            "New-wall rows list only types whose Wall Function is in newWallFunctions (default [\"Interior\"]; others are reported in FunctionExcludedTypes and any earlier orange cut-background override on them is cleared). " +
            "Cut pattern check: each new wall type's principal-layer material cut FOREGROUND pattern must be set and differ in FORM between types (form = line angles + solid/dashed; the same form at a different spacing, density or colour counts as a duplicate); results in CutPatternCheck/DuplicateCutPatterns. If the check fails the legend is not created (Blocked=true) unless allowDuplicateCutPatterns=true — ask the user to set patterns or, with consent, run set_wall_type_cut_patterns (patternMode Hatch or Custom cutForeground). " +
            "Text = Wall Type Description or type name, prefixed 新設. Duplicates an existing Legend as the new view (Revit API cannot create legends from nothing); reruns clear and redraw. Run dryRun=true first.",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "裝修後平面視圖 ID（讀取使用中的牆），預設作用中視圖。" },
                legendName: { type: "string", description: "Legend 名稱，預設 `室裝審查_圖例_隔間牆_<區域><樓層>`（取自來源視圖名稱開頭，例 宿舍1FL、餐廳B1FL；樓層統一 xFL）。" },
                zoneName: { type: "string", description: "區域名稱（例：宿舍、餐廳）；來源視圖名稱沒有區域時用來組 Legend 名稱後綴。" },
                seedLegendName: { type: "string", description: "要複製的 Legend；未給則取元素最少者。" },
                includeTypeKeywords: { type: "array", items: { type: "string" }, description: "預設空＝視圖階段建立的所有牆 Type。" },
                excludeTypeNames: { type: "array", items: { type: "string" }, description: "排除的新設 Type 名稱（去後綴後完全相符），用於 Agent 判定的完成面/立板等薄型牆。" },
                newWallFunctions: { type: "array", items: { type: "string" }, description: "新設牆只列 Wall Type 功能（WallFunction 名稱：Interior/Exterior/Foundation/Retaining/Soffit/CoreShaft）在此清單者；預設 [\"Interior\"]；空陣列＝不篩選。" },
                thinWidthMm: { type: "number", description: "NewWallTypes.ThinCandidate 門檻（mm），預設 50。" },
                excludeTypeKeywords: { type: "array", items: { type: "string" } },
                typeNameStripRegex: { type: "string", description: "預設 `__Wall(Cut|Custom|Gray).*$`。" },
                applicationRegionTypeName: { type: "string", description: "預設 `室裝_申請範圍`。" },
                nonApplicationRegionTypeName: { type: "string", description: "預設 `室裝_非申請範圍`。" },
                applicationText: { type: "string", description: "預設 `本案申請範圍`。" },
                nonApplicationText: { type: "string", description: "預設 `非本案申請範圍`。" },
                existingWallText: { type: "string", description: "既有牆列說明，預設 `既有隔間牆`。" },
                existingWallColor: { type: "array", items: { type: "number" }, minItems: 3, maxItems: 3, description: "既有牆圖塊灰色 [R,G,B]，預設 [160,160,160]（同 set_wall_type_cut_patterns GraySolid）。" },
                overrideNewWallBackground: { type: "boolean", description: "新設牆剖切背景以平面視圖 Override by Element 設為實心填滿（不改 Type），圖例圖塊同步；預設 true。" },
                newWallBackgroundColor: { type: "array", items: { type: "number" }, minItems: 3, maxItems: 3, description: "新設牆剖切背景實心顏色 [R,G,B]，預設 [255,128,0]。" },
                allowDuplicateCutPatterns: { type: "boolean", description: "新設牆 Type 剖切前景重複/未設定時仍強制建立，預設 false（檢查未過即不建立）。" },
                symbolColumnMm: { type: "number", description: "圖例欄寬（紙面 mm），預設 30。" },
                textColumnMm: { type: "number", description: "說明欄寬（紙面 mm），預設 110。" },
                rowHeightMm: { type: "number", description: "列高（紙面 mm），預設 12。" },
                scale: { type: "number", description: "Legend 比例，預設同平面視圖。" },
                dryRun: { type: "boolean", description: "true = 只回報列內容。" },
                ...textTypeProps,
            },
        },
    },
    {
        name: "create_ceiling_legend",
        title: "裝修範圍、天花材料圖例表（室裝 A3）",
        description:
            "Build a Legend view table (圖例｜說　明) for a post-renovation CEILING plan: rows 申請範圍 (Filled Region Type `室裝_申請範圍`) → 非申請範圍 (`室裝_非申請範圍`) → 既有天花 (swatch = empty frame only, detail lines; includeExistingCeilingRow / existingCeilingText) → one row per ceiling type visible in the view (Ceilings on the view level, plus non-Ceiling family instances whose family name contains `天花`; 原有 types first, then 新設 = created in the view phase). " +
            "Ceiling swatches are Filled Regions of a per-type FilledRegionType `<swatchTypePrefix><type>` (default prefix `室裝_天花圖例_`) whose foreground/background pattern and colour copy the SURFACE patterns of the material seen in the ceiling plan: Ceilings use the lowest downward face; non-Ceiling families take candidates from Type/Instance material parameters plus downward-face materials and pick the one WITH a surface pattern and the largest downward projected area (MaterialCandidates/MaterialSource are returned for review); swatchMaterials {typeName: materialName} overrides. Materials and ceiling types are never changed. Rows report Material/PatternInfo and warn when the material has no surface pattern. " +
            "Text = type Description, else type name without the leading code (typeCodeStripRegex, default `^[A-Za-z]+_[A-Za-z]?\\d+(-\\d+)?_`), prefixed 原有/新設; textOverrides {typeName: text} replaces it. Duplicates an existing Legend (Revit API cannot create legends); reruns clear and redraw the same-named legend. Run dryRun=true first.",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "裝修後天花平面視圖 ID，預設作用中視圖。" },
                legendName: { type: "string", description: "Legend 名稱，預設 `室裝審查_圖例_天花_<區域><樓層>`（取自來源視圖名稱開頭，例 宿舍1FL、餐廳B1FL；樓層統一 xFL）。" },
                zoneName: { type: "string", description: "區域名稱（例：宿舍、餐廳）；來源視圖名稱沒有區域時用來組 Legend 名稱後綴。" },
                seedLegendName: { type: "string", description: "要複製的 Legend；未給則取元素最少者。" },
                excludeTypeNames: { type: "array", items: { type: "string" }, description: "不列入圖例的天花 Type／族群名稱（完全相符）。" },
                textOverrides: { type: "object", additionalProperties: { type: "string" }, description: "Type 名稱 → 說明文字（完整取代，含原有/新設）。" },
                swatchMaterials: { type: "object", additionalProperties: { type: "string" }, description: "Type／族群名稱 → 圖塊取用的材料名稱（覆寫自動判斷）。" },
                typeCodeStripRegex: { type: "string", description: "說明預設由 Type 名去掉此開頭代碼，預設 `^[A-Za-z]+_[A-Za-z]?\\d+(-\\d+)?_`。" },
                swatchTypePrefix: { type: "string", description: "圖塊 Filled Region Type 名稱前綴，預設 `室裝_天花圖例_`。" },
                ceilingFamilyKeyword: { type: "string", description: "非 Ceiling 天花構件族群名稱關鍵字，預設 `天花`。" },
                includeCeilingFamilies: { type: "boolean", description: "是否列入非 Ceiling 天花構件，預設 true。" },
                applicationRegionTypeName: { type: "string", description: "預設 `室裝_申請範圍`。" },
                nonApplicationRegionTypeName: { type: "string", description: "預設 `室裝_非申請範圍`。" },
                applicationText: { type: "string", description: "預設 `本案申請範圍`。" },
                nonApplicationText: { type: "string", description: "預設 `非本案申請範圍`。" },
                includeExistingCeilingRow: { type: "boolean", description: "加一列「既有天花」（圖塊只有外框、無填充），列在非申請範圍之後、天花 Type 之前。預設 true。" },
                existingCeilingText: { type: "string", description: "既有天花列說明，預設 `既有天花`。" },
                symbolColumnMm: { type: "number", description: "圖例欄寬（紙面 mm），預設 30。" },
                textColumnMm: { type: "number", description: "說明欄寬（紙面 mm），預設 110。" },
                rowHeightMm: { type: "number", description: "列高（紙面 mm），預設 12。" },
                scale: { type: "number", description: "Legend 比例，預設同天花視圖。" },
                dryRun: { type: "boolean", description: "true = 只回報列內容與材料圖樣。" },
                ...textTypeProps,
            },
        },
    },
    {
        name: "set_project_information",
        title: "寫入專案資訊參數（缺少時可建立）",
        description:
            "Write Project Information parameters for the 室裝審查 A1 基本資料 sheet. `fields` maps parameter name → value; 起造人/Owner → built-in Client Name, 申請位置/Address → built-in Project Address, " +
            "other names (地號、原核准使用執照號碼、簽證建築師 …) are looked up by name and, when missing and createMissing=true, created as Text project parameters bound to Project Information. dryRun=true reports what would change.",
        inputSchema: {
            type: "object",
            properties: {
                fields: {
                    type: "object",
                    description: "參數名稱 → 值，例 {\"起造人\":\"○○○\",\"申請位置\":\"…\",\"地號\":\"…\",\"原核准使用執照號碼\":\"…\",\"簽證建築師\":\"…\"}",
                    additionalProperties: { type: "string" },
                },
                createMissing: { type: "boolean", description: "缺少的參數是否建立為文字型 Project Parameter（Instance，綁 Project Information），預設 true。" },
                useBuiltInAliases: { type: "boolean", description: "起造人→Client Name、申請位置→Project Address 對應，預設 true；false 則一律依名稱找/建自訂參數。" },
                dryRun: { type: "boolean", description: "true = 只回報現值與將進行的動作，不寫入。" },
            },
            required: ["fields"],
        },
    },
];
