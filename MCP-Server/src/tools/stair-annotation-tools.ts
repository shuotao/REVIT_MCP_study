import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 樓梯剖面上的尺寸標註與踏板編號，照另一張剖面的做法重做（例如 2F → 3F）。
 * C# 端在 MCP/Core/Commands/CommandExecutor.StairAnnotations.cs。
 *
 * 座標慣例（五個工具共用）：「視圖座標」mm，u = 點·視圖 RightDirection、v = 點·UpDirection，從世界原點量起；
 * 同一條剖切線的兩張剖面 u/v 可以直接比，剖面的 v 就是高程。
 */
const UV = {
    type: "object",
    properties: { u: { type: "number" }, v: { type: "number" } },
    required: ["u", "v"],
};

export const stairAnnotationTools: Tool[] = [
    {
        name: "get_view_dimension_references",
        title: "讀取視圖尺寸標註參考",
        description:
            "讀出一張視圖裡每個尺寸標註量的是哪些參考：連結模型或主模型的哪個元件（類別、名稱、所屬樓梯、樓層）、哪個面或邊、在視圖座標的位置（u/v mm），以及參考字串 stable、標註類型、標註線位置、各段數值與文字位置。也列出視圖裡的踏板／豎板編號（掛在哪個梯跑、參考位置 Left/Center/Right…、顯示規則、參數如起始編號）。只讀。用途：要把一張圖的標註照樣做到另一張圖之前，先看原本標了什麼。" +
            "回應可能很大（每個標註帶完整參考幾何，93 個標註約 28 萬字元），所以預設分頁：limit 預設 20（0＝不限、負數報錯）、offset 預設 0；一律回 dimensionCount（視圖內標註總數）、returnedCount、offset、truncated，被截斷時回 nextOffset，照著繼續翻頁。建議先用 summaryOnly:true 看全貌（每個標註只回 id、類型、段數、總值、參考到的元件 id／類別，不含幾何），再用 dimensionIds 取需要的完整內容。每個線性標註（完整與 summaryOnly 模式）都回 line：{origin:{u,v}, direction:{u,v,w,du,dv}（du/dv＝視圖平面單位向量）, orientation:\"alongU\"|\"alongV\"|\"oblique\", positionAxis:\"v\"|\"u\"|null, positionMm}。沿 U 的線 positionAxis 為 v、positionMm 即線的 v（唯一有意義的座標），沿 V 的線反之；斜向線兩者為 null，請用 origin＋direction。要移動標註線只改 positionMm，沿線方向的座標沒有意義（origin 在線上的位置是任意的）。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "視圖 Element ID" },
                limit: { type: "integer", description: "一次最多回幾個標註（預設 20；0＝不限；負數會報錯）" },
                offset: { type: "integer", description: "從第幾個標註開始（依標註 id 排序，預設 0）" },
                dimensionIds: { type: "array", items: { type: "number" }, description: "只取這些標註 ID（選填）；分頁套用在篩選後的結果" },
                summaryOnly: { type: "boolean", description: "true＝每個標註只回 id、類型名、段數、總值、參考到的元件 id／類別（不含幾何與 stable），編號系統也省略參數清單（預設 false）" },
            },
            required: ["viewId"],
        },
    },
    {
        name: "get_linked_stairs",
        description:
            "列出主模型與連結模型裡的樓梯（Revit 原生樓梯），每座附底／頂樓層、級數、級高、級深、範圍，以及梯跑（id、級數、起訖高程、寬度、路徑起訖點）與平台（id、高程、厚度）。給 viewId 時只列在該視圖裁剪範圍內的，位置用視圖座標（u/v/w mm）；不給 viewId 時沒有視圖座標，只回傳世界座標的 worldBox。linkInstanceId 找不到時回報錯誤。只讀。" +
            "回應預設分頁：limit 預設 20（0＝不限）、offset 預設 0；一律回真正總數 count、returnedCount、truncated，被截斷時回 nextOffset。梯跑路徑起訖點預設不回，要的話 includePaths:true。stairIds 可只取指定樓梯。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "只列這張視圖裁剪範圍內的樓梯（選填）" },
                linkInstanceId: { type: "number", description: "只看這個連結實體（選填；不填＝主模型＋所有已載入連結）" },
                includePaths: { type: "boolean", description: "是否回梯跑路徑起訖點（預設 false）" },
                limit: { type: "integer", description: "一次最多回幾座樓梯（預設 20；0＝不限；負數會報錯）" },
                offset: { type: "integer", description: "從第幾座開始（預設 0）" },
                stairIds: { type: "array", items: { type: "number" }, description: "只取這些樓梯 ID（選填）" },
            },
        },
    },
    {
        name: "get_element_faces_in_view",
        title: "列出元件在視圖中的面",
        description:
            "列出一個元件（主模型或連結模型，例如梯跑、平台、樓板、牆、柱）在某張剖面／立面裡看起來是一條線的平面：axis（U＝法向沿視圖左右、在圖上是直立線；V＝法向沿上下、在圖上是水平線）、位置 pos（mm）、範圍 extent、參考字串 stable（可直接給 create_dimensions_from_references）。回應含 diagnostics（找到幾個實體、檢查幾個面、各因什麼被略過：非平面／方向不對／不在裁剪範圍／沒有參考），0 個面時可據此判斷原因；梯跑／平台 0 個面時另有 hint 指向所屬樓梯元件（梯跑單獨取不到面，請改查所屬樓梯 stairsId）。回應大小控制（行為變更：舊版一次回全部面，單座樓梯可達 55–84 KB，現預設只回前 50 個面）：limit（預設 50，0＝不限，負數報錯）、offset（預設 0）、summaryOnly（true＝只回各 axis 的面數 countsByAxis 與 diagnostics，不含逐面內容）；一律回 faceCount（真實總數）、returnedCount、truncated，被截斷時有 nextOffset。元件是 Level／Grid 時回傳 datum：stable ＝元件本身的參考（new Reference(元件)，**給 create_dimensions_from_references 用這個**），另附 curveStable（Grid 曲線的參考）／planeStable（Level 平面的參考）供備援——但實測參考 Level 的尺寸標註在剖面上不會顯示，剖面要量樓層高度時改用該高程上看得見的實體面（梁頂、牆頂、樓板面）。只讀。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "視圖 Element ID" },
                elementId: { type: "number", description: "元件 ID（連結模型時填連結模型裡的 ID）" },
                linkInstanceId: { type: "number", description: "元件在連結模型時，連結實體 ID（選填）" },
                axis: { type: "string", enum: ["U", "V", "other"], description: "只列這個方向的面（選填）" },
                withinCrop: { type: "boolean", description: "只列在視圖裁剪範圍內的面（預設 true）" },
                includeEdges: { type: "boolean", description: "也列出沿視線方向、在剖面上看成一點的邊（預設 false）" },
                limit: { type: "integer", minimum: 0, description: "最多回傳幾個面（預設 50，0＝不限，負數報錯）" },
                offset: { type: "integer", minimum: 0, description: "略過前幾個面（預設 0；用上一頁回傳的 nextOffset 翻頁）" },
                summaryOnly: { type: "boolean", description: "true＝只回各 axis 的面數（countsByAxis）與 diagnostics，不含逐面內容（預設 false）" },
            },
            required: ["viewId", "elementId"],
        },
    },
    {
        name: "create_dimensions_from_references",
        title: "依參考建立尺寸標註",
        description:
            "用指定的參考字串（get_element_faces_in_view 或 get_view_dimension_references 給的 stable）在視圖裡建線性尺寸標註，可一次建多個。標註線可用舊式兩點（u1,v1）→（u2,v2），或 origin＋direction、through、positionAxis＋positionMm；可指定標註類型、每段文字位置。每個標註各自成敗，整批是一個復原步驟；標註建立後若調整文字位置失敗，該項仍回報 success:true 與 id，並在 textWarnings 說明失敗原因。textPositions 每個非 null 項目必須同時有 u 與 v，否則該項在建立前就失敗。標註線必須垂直於被標註的參考面——方向由參考推得，呼叫端只需給位置（positionAxis＋positionMm，或 through 單點）；要移動標註線只改 positionMm，沿線方向的座標沒有意義。回傳每個標註的 id、量到的數值（mm）、requestedLine（實際採用的線）、datumReferenceSource（基準參考實際成功的取得方式：elementReference／levelPlane／stable／gridCurve／viewSpecificCurve，無基準為 null；Grid／Level 依序嘗試：元件參考→還原字串→曲線參考，Level 的平面參考排在還原字串前）、requestedReferenceCount／createdReferenceCount（要求與標註實際帶的參考數；少於要求時 success 仍為 true，但 textWarnings 第一項為「參考遺失」並列出缺的 references 索引）、visibleInView（建完後在這張視圖上看不看得到——不在視圖篩選結果內，或標註線落在視圖裁剪範圍之外都為 false，並附 textWarnings 說明；參考 Level 常見前者）、createdLine（實際建出的線，與 get_view_dimension_references 的 line 同一形狀；讀不到時為原因字串）與 lineOffsetMm（建出的線與要求的線的垂直距離，> 1 mm 會有警告；無法計算時為原因字串）——建完要核對數值與位置合不合理。references 無法解析時錯誤訊息會指出是第幾個（references[i]）及原因；Revit 拒絕整組參考時（例如 Invalid number of references）會附上逐項診斷（元件 id、類別、是否連結、是否 Grid／Level），並對 Grid／Level 依序嘗試各種取得方式（見 datumReferenceSource），錯誤訊息並附推得的量測方向。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "視圖 Element ID" },
                dimensions: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            references: { type: "array", items: { type: "string" }, description: "參考字串，至少 2 個，依標註方向排序" },
                            line: {
                                type: "object",
                                properties: {
                                    u1: { type: "number" }, v1: { type: "number" },
                                    u2: { type: "number" }, v2: { type: "number" },
                                    origin: { type: "object", properties: { u: { type: "number" }, v: { type: "number" } }, description: "標註線通過的點（視圖座標 mm），可直接用 get_view_dimension_references 的 line.origin" },
                                    direction: { type: "object", properties: { du: { type: "number" }, dv: { type: "number" } }, description: "標註線方向（視圖平面單位向量），可直接用 line.direction；省略則由參考推得" },
                                    through: { type: "object", properties: { u: { type: "number" }, v: { type: "number" } }, description: "單一通過點；方向由參考推得" },
                                    positionAxis: { type: "string", enum: ["u", "v"], description: "與 positionMm 並用：沿 U 的線用 v、沿 V 的線用 u" },
                                    positionMm: { type: "number", description: "標註線的位置座標（垂直於線方向的那個座標，mm）；方向由參考推得" },
                                },
                                description: "標註線，四種寫法擇一：(1) u1,v1,u2,v2（舊式，兩點）；(2) origin＋direction；(3) through 單點；(4) positionAxis＋positionMm。標註線必須垂直於被標註的參考面，工具會由參考推得方向（面法向／垂直於 Grid 或邊）；給了方向但與推得方向差 > 1° 時自動修正並警告。只有垂直於線方向的座標有意義，沿線方向的座標沒有意義",
                            },
                            typeId: { type: "number", description: "尺寸標註類型 ID（選填，不填用預設）" },
                            textPositions: {
                                type: "array",
                                items: { anyOf: [UV, { type: "null" }] },
                                description: "每段文字位置（視圖座標 mm），null＝不動（選填）",
                            },
                        },
                        required: ["references", "line"],
                    },
                },
            },
            required: ["viewId", "dimensions"],
        },
    },
    {
        name: "create_stair_tread_numbers",
        description:
            "在視圖裡替梯跑（可在連結模型）建 Revit 原生的踏板／豎板編號，可一次建多個。referenceOption 決定編號沿梯跑哪條線（Center/Left/Right/LeftQuarter/RightQuarter）；copyFromNumberSystemId 照某個既有編號的類型、顯示規則、對齊、方向、偏移與參數；parameterOverrides 覆寫個別參數（例如起始編號），參數名稱用 get_view_dimension_references 列出的名稱。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "視圖 Element ID" },
                items: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            runId: { type: "number", description: "梯跑 ID（連結模型時填連結模型裡的 ID）" },
                            linkInstanceId: { type: "number", description: "梯跑在連結模型時，連結實體 ID" },
                            referenceOption: { type: "string", enum: ["Center", "Left", "Right", "LeftQuarter", "RightQuarter"] },
                            copyFromNumberSystemId: { type: "number", description: "照這個既有踏板編號的設定（選填）" },
                            parameterOverrides: { type: "object", description: "參數名稱 → 值（選填）" },
                        },
                        required: ["runId"],
                    },
                },
            },
            required: ["viewId", "items"],
        },
    },
];
