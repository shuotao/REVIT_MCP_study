import { Tool } from "@modelcontextprotocol/sdk/types.js";

const number = { type: "number" };
const id = { type: "integer", minimum: 1 };
const key = { type: "string", minLength: 1, description: "同一視圖內唯一且可重複使用的標註識別字" };
const point = {
    type: "object", additionalProperties: false,
    description: "相對 View.Origin 的模型毫米，u 向視圖右方，v 向視圖上方",
    properties: { u: number, v: number }, required: ["u", "v"],
};
const face = {
    type: "object", additionalProperties: false,
    description: "主模型元素及位於目標平面上的一點，使用 Revit 內部 XYZ 座標（mm）",
    properties: { elementId: id, x: number, y: number, z: number },
    required: ["elementId", "x", "y", "z"],
};


/**
 * 實驗性：模型編修／標註／查詢類工具（收編自 cwlin fork，未經本專案 Revit 實機驗證）。
 * 僅在 REVIT_MCP_EXPERIMENTAL=1 時註冊；對應 C# 見 MCP/Core/Commands/CommandExecutor.*.cs。
 */
export const expModelEditTools: Tool[] = [
    {
        name: "batch_annotate_sections",
        description: "單次交易批量建立多張剖面或立面的原生文字引線及線性／連續尺寸。材料文字左端對齊請給同一欄相同的 u，斜引線為 45°，side 為文字相對於標的的位置。尺寸依模型參照量測。重送相同 key 及內容會沿用既有標註。任一項失敗則整批回滾。",
        inputSchema: {
            type: "object", additionalProperties: false, required: ["views"],
            properties: {
                views: { type: "array", minItems: 1, items: {
                    type: "object", additionalProperties: false, required: ["viewId"],
                    properties: {
                        viewId: id,
                        notes: { type: "array", items: {
                            type: "object", additionalProperties: false,
                            properties: { key, text: { type: "string", minLength: 1 }, position: point,
                                target: point, side: { type: "string", enum: ["left", "right"] }, textTypeId: id },
                            required: ["key", "text", "position", "target", "side"],
                        } },
                        dimensions: { type: "array", items: {
                            type: "object", additionalProperties: false,
                            properties: { key, axis: { type: "string", enum: ["u", "v"] }, position: point, dimensionTypeId: id,
                                references: { type: "array", minItems: 2, description: "依尺寸順序給定兩個以上模型參照。可用 Revit stable representation 或元素加面上點。", items: {
                                    oneOf: [{ type: "string", minLength: 1 }, face],
                                } } },
                            required: ["key", "axis", "position", "references"],
                        } },
                    },
                } },
            },
        },
    },
    {
        name: "copy_elements_to_levels",
        description: "把同一樓層的一組元素（直線牆、門窗、模型群組等，帶主體的元件必須連同主體一起給）原位複製到其他樓層：依樓層標高差垂直平移，牆的底部樓層改成目標樓層並保留原底部偏移，頂部約束移到相同落差的樓層；模型群組改參考樓層並保留原偏移；還原來源牆端點的 Disallow Join 狀態與精確定位線。階段：給 phaseCreated/phaseDemolished 時統一套用（群組套到每個成員），否則每個複本（含群組成員）沿用各自來源的建立/拆除階段（CopyElements 本身不保留拆除階段）。目標樓層已有同類型同位置的元素時整批拒絕（allowOverlap 可略過）。每層逐一核對樓層、主體、定位線後才提交，任一問題整層回滾。預設 dryRun 試算後回滾。",
        inputSchema: {
            type: "object",
            properties: {
                elementIds: { type: "array", items: { type: "number" }, minItems: 1, description: "要複製的元素 ID（必須在同一樓層）" },
                targetLevels: { type: "array", items: { type: "string" }, minItems: 1, description: "目標樓層名稱（完全相符）" },
                phaseCreated: { type: "string", description: "選填：複本的建立階段名稱" },
                phaseDemolished: { type: "string", description: "選填：複本的拆除階段名稱，'None' 表示不拆除" },
                allowOverlap: { type: "boolean", description: "true 時略過目標樓層同類型同位置的重疊檢查", default: false },
                dryRun: { type: "boolean", description: "true 時試算後回滾，不改模型", default: true },
            },
            required: ["elementIds", "targetLevels"],
        },
    },
    {
        name: "create_floor_plan_type",
        description: "複製既有 Floor Plan 的 ViewFamilyType，建立指定名稱的樓層平面視圖類型。可用來源類型名稱或來源平面圖 ID，回傳新類型 ID 供 change_element_type 使用。同名時回報衝突。",
        inputSchema: {
            type: "object",
            properties: {
                sourceTypeName: { type: "string", description: "來源 Floor Plan 類型名稱（精確匹配）" },
                sourceViewId: { type: "integer", description: "使用來源類型的樓層平面視圖 ElementId" },
                newTypeName: { type: "string", description: "新 Floor Plan 類型名稱" },
                dryRun: { type: "boolean", description: "只解析來源並檢查同名衝突", default: false }
            },
            required: ["newTypeName"],
            oneOf: [{ required: ["sourceTypeName"] }, { required: ["sourceViewId"] }]
        }
    },
    {
        name: "create_rooms_in_empty_regions",
        description: "Place a Room in every enclosed region of a floor plan's level that has no room yet, using that view's phase (Document.PlanTopology circuits; a circuit is skipped if a room already exists there in that phase, or if it is smaller than minAreaM2). Each new room gets roomName and an automatic number. Revit's automatic room tags (which it drops into some plan view of that level, not necessarily this one) are removed; place tags with tag_rooms_in_view. dryRun=true (default) only lists the circuits. Writes run in one transaction (Ctrl+Z reverts).",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "Floor plan view ElementId (its level and phase are used)." },
                viewName: { type: "string", description: "Floor plan view name (exact), if viewId is not given." },
                roomName: { type: "string", description: "Name for every new room, e.g. 寢室." },
                minAreaM2: { type: "number", description: "Skip enclosed regions smaller than this (m²). Default 1.", default: 1 },
                dryRun: { type: "boolean", description: "true: report only, do not create rooms.", default: true },
            },
            required: ["roomName"],
        },
    },
    {
        name: "tag_rooms_in_view",
        description: "Place a room tag at each room's location point in a plan view. Rooms: roomIds, or every placed room on the view's level in the view's phase. Rooms already tagged in that view are skipped (skipTagged). Tag type: tagTypeId, else the most used room tag type in matchTagTypeFromViewId (e.g. the matching view on another floor), else Revit's default. dryRun=true (default) only lists what would be tagged. Writes run in one transaction (Ctrl+Z reverts).",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "Plan view ElementId to place the tags in." },
                viewName: { type: "string", description: "Plan view name (exact), if viewId is not given." },
                roomIds: { type: "array", items: { type: "number" }, description: "Optional Room ElementIds; default all placed rooms on the view's level and phase." },
                tagTypeId: { type: "number", description: "Room tag type ElementId." },
                matchTagTypeFromViewId: { type: "number", description: "Use the most common room tag type found in this view (if tagTypeId is not given)." },
                skipTagged: { type: "boolean", description: "Skip rooms that already have a tag in this view.", default: true },
                dryRun: { type: "boolean", description: "true: report only, do not place tags.", default: true },
            },
        },
    },
    {
        name: "create_wall_face_finish",
        description: "沿直線、垂直基本牆的實際側面建立獨立單層覆層牆。可指定牆 ID 或使用目前選取，指定內側、外側或雙面以及從宿主牆底起算的高度。矩形門窗開口和可驗證的鄰牆交疊會從覆層範圍扣除，必要時分成多段並保留低隔板上方的覆層。覆層沿用宿主樓層、階段與作用中設計選項，非結構、不作為房間邊界。無法確認的輪廓或重疊會阻擋整批，完全符合的既有覆層會略過。預設提交試建交易、回讀驗證並回滾整個交易群組，正式執行也會在驗證通過後才保留。",
        inputSchema: {
            type: "object",
            properties: {
                wallIds: { type: "array", items: { type: "integer", minimum: 1 }, minItems: 1, description: "宿主牆 Element ID 列表（選填；省略時使用目前選取）" },
                replaceFinishWallIds: { type: "array", items: { type: "integer", minimum: 1 }, minItems: 1, description: "Existing finish wall IDs in host wallIds order. Confines each replacement to its original span and replaces it atomically." },
                finishWallTypeId: { type: "integer", minimum: 1, description: "粉刷牆類型 ID，須為單層基本牆類型（可由 get_wall_types 取得）" },
                side: { type: "string", enum: ["exterior", "interior", "both"], description: "要粉刷的宿主側面：exterior / interior / both" },
                heightMm: { type: "number", exclusiveMinimum: 0, description: "粉刷牆高度（公釐），從宿主牆底起算，不可超過宿主側面高度" },
                dryRun: { type: "boolean", description: "true 時完整試建並驗證後回滾，不改模型", default: true },
            },
            required: ["finishWallTypeId", "side", "heightMm"],
        },
    },
    {
        name: "set_wall_location_lines",
        description: "批次修改直牆定位線的起訖點（公釐），可同時調整牆的位置與長度。全部成功才提交，預設 dryRun 試算後回滾；保留 Z 與牆方向，拒絕釘選、群組內、弧形牆及超過 maxShiftMm 的位移。",
        inputSchema: {
            type: "object",
            properties: {
                walls: {
                    type: "array",
                    description: "要修改的牆與新定位線",
                    items: {
                        type: "object",
                        properties: {
                            wallId: { type: "number", description: "牆的 Element ID" },
                            startX: { type: "number", description: "新起點 X（公釐）" },
                            startY: { type: "number", description: "新起點 Y（公釐）" },
                            endX: { type: "number", description: "新終點 X（公釐）" },
                            endY: { type: "number", description: "新終點 Y（公釐）" },
                        },
                        required: ["wallId", "startX", "startY", "endX", "endY"],
                    },
                },
                dryRun: { type: "boolean", description: "true 時試算後回滾，不改模型", default: true },
                maxShiftMm: { type: "number", description: "單一端點允許的最大位移（公釐）", default: 150 },
                resolveJoinFailures: {
                    type: "boolean",
                    description: "true 時，清單內的牆若發生「無法維持接合」，自動取消該組接合",
                    default: false,
                },
                detachTopAttachments: {
                    type: "array",
                    description: "移牆前解除清單內牆的牆頂附著；解除後牆頂高度若改變則整批回滾",
                    items: {
                        type: "object",
                        properties: {
                            wallId: { type: "number", description: "牆的 Element ID（必須也在 walls 內）" },
                            targetIds: { type: "array", items: { type: "number" }, description: "附著目標（樓板等）的 Element ID" },
                        },
                        required: ["wallId", "targetIds"],
                    },
                },
                rebuildSketchEdges: {
                    type: "array",
                    description: "移牆前，把天花板草圖中位於指定軸線上的直線原位重建，以解除與牆的關聯",
                    items: {
                        type: "object",
                        properties: {
                            elementId: { type: "number", description: "天花板 Element ID" },
                            axis: { type: "string", enum: ["x", "y"], description: "邊線所在的固定座標軸" },
                            valueMm: { type: "number", description: "該軸的座標值（公釐）" },
                        },
                        required: ["elementId", "axis", "valueMm"],
                    },
                },
            },
            required: ["walls"],
        },
    },
    {
        name: "set_wall_type_cut_patterns",
        description: "為指定樓層平面視圖中、建立階段（Phase Created）完全相符的基本牆，每個來源牆類型配一個固定且彼此不同、出圖可讀的製圖（Drafting）剖切前景填充。只改主體層材質：結構層優先，其次核心邊界內各層，再其次最厚層；複製來源材質（含 <依品類> 解析為牆品類材質）保留外觀與其他設定，只改剖切前景圖案與顏色，實心剖切背景會清除。類型若被範圍外的實例使用（全文件檢查）則複製為「{類型}__WallCut」並只改目標牆。群組內需換類型的牆、疊層牆成員、他人借出元素、名稱衝突皆列為阻擋，整批不改；執行在單一 Transaction 內，任何錯誤全部回滾。重跑時已處理的類型不會重複建立。預設 dryRun。patternMode=GraySolid 時改為：範圍為建立階段有效且「不等於」phaseName 的基本牆（建立階段未知/無效的牆不處理，列於 InvalidPhaseWalls）；所有非薄膜且有厚度的層改用「{來源材質}__WallGray」複本，剖切前景＝內建實心填滿、RGB 160 灰，清除剖切背景；目標類型的粗略填充圖案/顏色同樣設為實心填滿 RGB 160（粗略視圖可見）；隔離複本命名「{類型}__WallGray」；內建實心填滿不會被修改；提交後逐牆回讀驗證。patternMode=Custom（通用「編輯類型 > 結構 > 材料 > 圖形 > 剖切圖案」）：範圍＝viewIds 各樓層平面中可見基本牆、wallIds 指定牆、wallTypeIds 指定基本牆類型的全部實例（無實例也直接改類型）三者聯集，再套用選填的 phaseName（建立階段完全相符）與 typeNames/typeNameRegex 類型篩選；層選擇 layers=Structure/Core/Primary/All 或 layerIndices（0 起算）；cutForeground/cutBackground 各自 set（製圖填充名稱完全相符、patternId 或 solidFill 內建實心填滿，選填 RGB）/preserve/clear，名稱不存在或重名即阻擋。已符合的層不動；其餘複製材質為「{來源材質}__WallCustom_{雜湊}」只改指定通道；共用類型複製為「{類型}__WallCustom_{雜湊}」只換目標牆；不建立或修改任何填充圖案；交易提交前後皆回讀驗證，任何差異整批回滾；相同請求重跑為 AlreadyApplied。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "integer", minimum: 1, description: "樓層平面視圖 Element ID。Hatch/GraySolid/Concrete 必填（不使用目前視圖）；Custom 時視同 viewIds 的一員" },
                phaseName: { type: "string", minLength: 1, description: "建立階段名稱，須與 Phase 名稱完全相同（區分大小寫）。Hatch/Concrete：處理等於此階段的牆；GraySolid：處理有效且不等於此階段的牆（以上三模式必填）；Custom：選填，只處理建立階段等於此階段的牆" },
                patternMode: { type: "string", enum: ["Hatch", "GraySolid", "Concrete", "Custom"], default: "Hatch", description: "Hatch：每類型不同「型式」製圖填充（線角度＋實線/虛線；只差間距的變體視為同型式，不會配給不同類型）；GraySolid：其他階段牆使用灰色實心；Concrete：指定建立階段的 RC 牆使用混凝土剖面填充；Custom：自訂剖切前景/背景圖案與顏色。" },
                viewIds: { type: "array", items: { type: "integer", minimum: 1 }, description: "Custom：一或多個樓層平面視圖 ID，範圍為各視圖可見基本牆的聯集" },
                wallIds: { type: "array", items: { type: "integer", minimum: 1 }, description: "Custom：明確指定的基本牆實例 ID（非基本牆即阻擋）" },
                wallTypeIds: { type: "array", items: { type: "integer", minimum: 1 }, description: "Custom：基本牆類型 ID；範圍為該類型在全文件的所有實例。所有實例都在範圍內（含零實例）時直接修改類型本身" },
                typeNames: { type: "array", items: { type: "string", minLength: 1 }, description: "Custom：選填，只處理類型名稱完全相符者（區分大小寫）" },
                typeNameRegex: { type: "string", minLength: 1, description: "Custom：選填，類型名稱須符合此正規表示式" },
                layers: { type: "string", enum: ["Structure", "Core", "Primary", "All"], description: "Custom：層選擇（與 layerIndices 擇一，預設 Primary）。Structure＝結構功能層；Core＝核心邊界內；Primary＝結構→核心→最厚（同 Hatch）；All＝所有非薄膜有厚度層。皆排除薄膜與零厚度層，不回退；無符合層即阻擋" },
                layerIndices: { type: "array", items: { type: "integer", minimum: 0 }, minItems: 1, description: "Custom：明確 0 起算層索引（由外而內，同編輯部件對話框）；任一類型不存在該索引即阻擋" },
                cutForeground: {
                    type: "object",
                    description: "Custom：剖切前景。action=set 時給 patternName（製圖填充名稱完全相符）/patternId/solidFill 擇一，及/或 color；preserve 保留；clear 清除圖案。省略＝preserve",
                    properties: {
                        action: { type: "string", enum: ["set", "preserve", "clear"] },
                        patternName: { type: "string", minLength: 1 },
                        patternId: { type: "integer", minimum: 1 },
                        solidFill: { type: "boolean", description: "使用內建實心填滿（只引用，不修改）" },
                        color: { type: "array", items: { type: "integer", minimum: 0, maximum: 255 }, minItems: 3, maxItems: 3, description: "[R,G,B]；省略則保留原顏色" },
                    },
                    required: ["action"],
                },
                cutBackground: {
                    type: "object",
                    description: "Custom：剖切背景，格式同 cutForeground。省略＝preserve",
                    properties: {
                        action: { type: "string", enum: ["set", "preserve", "clear"] },
                        patternName: { type: "string", minLength: 1 },
                        patternId: { type: "integer", minimum: 1 },
                        solidFill: { type: "boolean" },
                        color: { type: "array", items: { type: "integer", minimum: 0, maximum: 255 }, minItems: 3, maxItems: 3 },
                    },
                    required: ["action"],
                },
                copyCutForegroundToSurface: { type: "boolean", description: "Custom：把各層材料設定後的剖切前景圖案和顏色複製到表面前景。剖切前景無圖案時清除表面前景。預設 false" },
                clearSurfaceBackground: { type: "boolean", description: "Custom：清除各層材料的表面背景圖案。預設 false" },
                dryRun: { type: "boolean", description: "true 時只回報計畫、對應與阻擋，不改模型", default: true },
            },
        },
    },
    {
        name: "find_host_at_point",
        description: "找平面點 (x, y) 的放置主體（唯讀）。hostKind='ceiling'：對每片天花板的底面、'floor'：對每片樓板的頂面，從 (x, y) 作鉛直線求交——與 place_family_instances 帶 hostId 時的判定相同，命中者就能以 hostId 放置；天花板依底面高度由低到高、樓板由高到低排序，未命中但外框在 searchRadiusMm 內的列在後面（containsPoint=false，多半是開口、縫隙或邊界外）。hostKind='wall'：計算 (x, y) 到每面牆位置線的平面距離，回傳 isStraight、isCurtainWall、withinSegment（投影點落在牆段內而非端點）、side（相對 Wall.Orientation 為 exterior／interior）、distanceToCenterlineMm、distanceToFaceMm、facePoint；placeable=true 表示直線、非帷幕、投影在牆段內且點不在中心線上——place_family_instances 的牆主體放置只接受這種牆。排序：可放置者優先，再依到牆面距離。levelName（精確名稱，不做模糊比對）或 viewId（取視圖的樓層）限定樓層：天花板／樓板取 LevelId 相符者，牆取底部約束為該樓層、或高度範圍跨過樓層標高 +1000 mm 者；兩者都省略則搜尋所有樓層並在 warnings 註明。回傳 recommendedHostId（第一個可放置者，沒有則 null）、level {name, id, projectElevationMm}（ProjectElevation，與 place_family_instances 的 z 同一基準，可用來算依樓層放置的 z）、candidates（最多 maxResults 筆）與 note。座標為專案內部座標，單位 mm。",
        inputSchema: {
            type: "object",
            properties: {
                x: { type: "number", description: "平面點 X（專案內部座標，mm）。" },
                y: { type: "number", description: "平面點 Y（專案內部座標，mm）。" },
                hostKind: { type: "string", enum: ["ceiling", "floor", "wall"], description: "要找的主體種類。" },
                levelName: { type: "string", description: "選填。樓層名稱（精確比對，大小寫不敏感）。" },
                viewId: { type: "number", description: "選填。平面視圖 ID，取其樓層；與 levelName 同時給時以視圖為準並警告。" },
                searchRadiusMm: { type: "number", description: "搜尋半徑 mm，預設 3000。牆：到位置線的距離；天花板／樓板：到外框的距離。", default: 3000 },
                maxResults: { type: "number", description: "最多回傳幾筆候選，預設 5（1–50）。", default: 5 },
            },
            required: ["x", "y", "hostKind"],
        },
    },
    {
        name: "get_element_overrides",
        description: "唯讀查詢指定視圖中逐元件設定的圖形覆寫，包含表面與剖切填滿、投影與剖切線、透明度、半色調和詳細程度。未設定的顏色回傳 null。視圖篩選器與類別覆寫不在此查詢範圍。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "integer", minimum: 1, description: "視圖 ID，預設使用目前視圖" },
                elementIds: {
                    type: "array",
                    minItems: 1,
                    items: { type: "integer", minimum: 1 },
                    description: "要讀取覆寫的元件 ID 清單",
                },
            },
            required: ["elementIds"],
        },
    },
    {
        name: "list_fill_pattern_grids",
        description: "Read-only: list fill patterns in the document (Id, Name, Target Drafting/Model, IsSolid, and each grid's angle / offset spacing / shift in mm). Use to pick an existing pattern (e.g. a wider-spaced diagonal) before setting a FilledRegionType's Foreground Fill Pattern by Id.",
        inputSchema: {
            type: "object",
            properties: {
                target: {
                    type: "string",
                    enum: ["Drafting", "Model"],
                    description: "Only patterns of this target. Omit for all.",
                },
                nameContains: {
                    type: "string",
                    description: "Only patterns whose name contains this text (case-insensitive).",
                },
            },
        },
    },
  {
    name: 'create_stair',
    description: '以 Revit 原生樓梯（Stairs by component，StairsEditScope）建立單一直跑梯段。頂部樓層設為「無」，高度 = riserCount × riserHeight；選實心／現場澆置 (Cast-In-Place / Monolithic) 類型即為整體式樓梯。只能在專案 (.rvt) 中執行。回傳實際級數、級高、踏深、寬度、外框與 Revit 警告。',
    inputSchema: {
      type: 'object',
      properties: {
        riserCount: { type: 'number', description: '級數（踢面數），≥ 1' },
        riserHeight: { type: 'number', description: '級高 (mm)' },
        treadDepth: { type: 'number', description: '踏深 (mm)' },
        width: { type: 'number', description: '梯段寬度 (mm，預設 1200)' },
        startX: { type: 'number', description: '梯段路徑起點 X (mm，預設 0)' },
        startY: { type: 'number', description: '梯段路徑起點 Y (mm，預設 0)' },
        angleDeg: { type: 'number', description: '上樓方向，與 +X 軸夾角（度，逆時針，預設 0）' },
        levelName: { type: 'string', description: '基準樓層名稱（省略則用作用中視圖的樓層）' },
        baseOffset: { type: 'number', description: '基準偏移 (mm，預設 0)' },
        stairType: { type: 'string', description: '樓梯類型名稱（省略則優先選名稱含 Cast-In-Place / Monolithic / 現場澆置 的類型）' },
        justification: { type: 'string', enum: ['center', 'left', 'right'], description: '路徑對齊梯段的位置（預設 center）' },
        endsWithRiser: { type: 'boolean', description: '梯段以踢面結束（Revit 預設 true；false = 頂端多一個踏面，級數 = 踏面數）' }
      },
      required: ['riserCount', 'riserHeight', 'treadDepth']
    }
  },
    {
        name: "export_plan_region_image",
        description: "Export a plan view or region (or, with mode='isometric3d', an isometric 3D image of the active project/family) to PNG for remote preview. Plan mode supports floor, ceiling, structural and area plans. Does not change the model: a temporary dependent duplicate is cropped to the region + margin (crop frame hidden), exported with ImageExportOptions, and the whole TransactionGroup is rolled back; only the PNG in outputDir remains. " +
            "Region (at most one): grids {x:[a,b], y:[c,d]} = rectangle bounded by those grid lines (vertical/horizontal decided from geometry; swapped with a warning if given the other way), roomNumber / roomId, areaId, or bboxMm {minX,minY,maxX,maxY} in project internal coordinates (mm). Omitted = the view's current crop (marginMm then defaults to 0). " +
            "Annotations (grid heads, dimensions, tags) extend past the model crop and widen what Revit exports; in that case the view is re-exported larger so the region + margin gets about pixelWidth px (total export capped at 15000 px, with a warning) and the PNG is cropped to it, so the image always covers the region + margin. " +
            "Response (lengths in mm): imagePath, pixelWidth, pixelHeight (of the final PNG), view {id,name,levelName,scale}, crop {minX,minY,maxX,maxY} = the extent the image covers (the model crop snapped to whole pixels after cropping), modelCrop = crop box actually set, exportedExtent = the extent Revit's export covered before cropping (diagnostic), viewRight / viewUp, mapping = 'px = (x - crop.minX) / (crop.maxX - crop.minX) * pixelWidth; py = (crop.maxY - y) / (crop.maxY - crop.minY) * pixelHeight', mappingCheck {status: cropped_to_model_crop | outline_matches_crop | outline_extends_crop | aspect_mismatch | unverified, exportPixelSize, cropPixelRect, gridPixelCheck {grid, expectedPx, observedPx, offsetPx, result: ok | offset | inconclusive}}, region {type,label,outline}, origin {x,y,label} (grids: top-left grid intersection in image space, e.g. 'C/4'; otherwise top-left of the region bbox), grids [{name,start,end}] clipped to crop, warnings. " +
            "For an unrotated view these are project internal XY. If the view is rotated, crop/outline/origin/grids are in the view-aligned frame x' = X*viewRight.x + Y*viewRight.y, y' = X*viewUp.x + Y*viewUp.y (a warning says so) and cropWorldCorners gives the extent in internal XY. " +
            "mode='isometric3d' instead exports an isometric 3D image of the whole active document (project or family .rfa): a temporary isometric View3D is created, oriented from isoDirection (default SE), set to displayStyle and Fine detail with annotations hidden, exported fit-to-page and rolled back. viewName/viewId/region/marginMm/annotations are ignored or rejected in this mode. File name: fileName or '<document title>_ISO_<dir>.png' (an existing file gets a _n suffix, never overwritten). Response: imagePath, pixelWidth, pixelHeight, document, isFamilyDocument, isoDirection, displayStyle, warnings.",
        inputSchema: {
            type: "object",
            properties: {
                mode: { type: "string", enum: ["plan", "isometric3d"], default: "plan", description: "plan (default) = plan view / region export. isometric3d = isometric 3D image of the active document (works in family documents)." },
                isoDirection: { type: "string", enum: ["SE", "SW", "NE", "NW"], default: "SE", description: "isometric3d only: corner the camera looks from (SE = Revit's default 3D view)." },
                displayStyle: { type: "string", enum: ["shadedWithEdges", "shaded", "hiddenLine", "realistic", "consistentColors", "wireframe"], default: "shadedWithEdges", description: "isometric3d only: visual style." },
                fileName: { type: "string", description: "isometric3d only: output file name without extension; default '<document title>_ISO_<dir>'." },
                hideHost: { type: "boolean", default: true, description: "isometric3d only, family documents: hide the template's stand-in host categories (walls, floors, ceilings, roofs) unless the family itself is that category." },
                fitMarginRatio: { type: "number", default: 0.05, description: "isometric3d only: the crop is fitted to the visible model geometry plus this fraction of its larger side (0-1)." },
                canvas: { type: "string", enum: ["light", "current"], default: "light", description: "isometric3d only: light = temporarily switch Revit's canvas theme to light for the export (white background, dark lines) and restore it; current = keep the user's theme." },
                viewName: { type: "string", description: "Plan view name (or use viewId). If several plan views share the name, the floor plan is preferred and a warning lists the ids." },
                viewId: { type: "number", description: "Plan view ElementId (or use viewName)." },
                region: {
                    type: "object",
                    description: "Optional; give at most one key. Omit to export the view's current crop.",
                    properties: {
                        grids: {
                            type: "object",
                            description: "Rectangle bounded by two pairs of grid lines, e.g. { x: [\"C\", \"E\"], y: [\"4\", \"6\"] }.",
                            properties: {
                                x: { type: "array", items: { type: "string" }, minItems: 2, maxItems: 2 },
                                y: { type: "array", items: { type: "string" }, minItems: 2, maxItems: 2 },
                            },
                            required: ["x", "y"],
                        },
                        roomNumber: { type: "string", description: "Room number; the room on the view's level is preferred." },
                        roomId: { type: "number", description: "Room ElementId." },
                        areaId: { type: "number", description: "Area ElementId." },
                        bboxMm: {
                            type: "object",
                            description: "Rectangle in project internal coordinates, mm.",
                            properties: {
                                minX: { type: "number" }, minY: { type: "number" },
                                maxX: { type: "number" }, maxY: { type: "number" },
                            },
                            required: ["minX", "minY", "maxX", "maxY"],
                        },
                    },
                },
                marginMm: { type: "number", default: 1000, description: "Margin added around the region (mm). Default 1000; 0 when no region is given." },
                pixelWidth: { type: "number", default: 2000, description: "Width in pixels of the region + margin in the final image (200-15000); height follows its aspect." },
                annotations: {
                    type: "string",
                    enum: ["keep", "hideOutsideRegion"],
                    default: "keep",
                    description: "keep (default) = annotation crop off, every annotation is drawn and the image is cropped to the region + margin afterwards (grid heads outside it are cut off). hideOutsideRegion = annotation crop on with the smallest offset Revit accepts, so annotations outside the region are hidden and the export needs fewer pixels.",
                },
                outputDir: { type: "string", description: "Absolute output folder; created if missing. File name: <sanitized view name>_<yyyyMMdd_HHmmss>.png" },
            },
            required: ["outputDir"],
        },
    },
];
