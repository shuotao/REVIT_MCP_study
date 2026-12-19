/**
 * 送照樓板面積計算式工具 — architect Profile
 *
 * 方法定義於 domain/permit-floor-area-formula.md。
 * 本工具「消費使用者已切分好的區域／房間」，不自行分解多邊形：
 * 每個來源邊界必須已經是矩形或三角形，否則會被列入 Undecomposed 並跳過。
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const areaFormulaTools: Tool[] = [
    {
        name: "create_floor_area_formula",
        description:
            "產出建照送審用的樓板面積計算式文字（矩形 長×寬、三角形 底×高÷2），並可寫成圖面上的 TextNote。來源是使用者已用區域邊界線／房間分隔線切分好的封閉區域，本工具不自行分解多邊形；無法判定為矩形或三角形的區域、以及含內環（開口、管道間、樓梯間等鏤空）的區域，都會列入 Undecomposed 回報而不編入計算式。每一項都會拿「四捨五入後的邊長乘積」與「實際幾何面積」對帳，差異超過容差即列入 Mismatches，且 dryRun=false 時預設會擋下寫入。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: {
                    type: "number",
                    description: "目標視圖 ElementId。省略時使用目前作用中的視圖（建議在建地平面視圖作業）。",
                },
                sourceIds: {
                    type: "array",
                    items: { type: "number" },
                    description:
                        "指定要列入計算式的 Area／Room ElementId，順序即計算式列出順序。省略時取該視圖內所有已放置的 Area（若無 Area 則取 Room），並依上到下、左到右排序。",
                },
                sourceType: {
                    type: "string",
                    enum: ["auto", "area", "room"],
                    description: "sourceIds 省略時的自動收集對象。auto（預設）＝先找 Area，找不到才找 Room。",
                    default: "auto",
                },
                boundaryLocation: {
                    type: "string",
                    enum: ["center", "finish", "coreCenter", "coreBoundary"],
                    description:
                        "邊界取線位置。送照樓地板面積慣例算到牆心，故預設 center；若你的區域邊界線本身就是分割線（非牆），此參數不影響結果。",
                    default: "center",
                },
                label: {
                    type: "string",
                    description: "計算式抬頭文字，例如「一樓樓地板面積」。省略則不加抬頭。",
                },
                itemPrefix: {
                    type: "string",
                    description: "每一項的編號前綴，例如 A 會產生 A1、A2。留空則不編號，直接列算式。",
                    default: "",
                },
                decimals: {
                    type: "number",
                    description: "邊長與面積的小數位數（四捨五入）。送審慣例為 2。",
                    default: 2,
                },
                x: {
                    type: "number",
                    description: "TextNote 放置點 X（mm，專案座標）。dryRun=false 時必填。",
                },
                y: {
                    type: "number",
                    description: "TextNote 放置點 Y（mm，專案座標）。dryRun=false 時必填。",
                },
                textTypeName: {
                    type: "string",
                    description: "指定 TextNoteType 名稱。省略時使用專案中第一個文字類型，回傳值會列出實際用到哪一個。",
                },
                areaUnitLabel: {
                    type: "string",
                    description: "合計列的面積單位文字。字型缺字時可改成 m2。",
                    default: "㎡",
                },
                angleToleranceDeg: {
                    type: "number",
                    description: "判定直角的角度容差（度）。四頂點且四角皆在容差內才視為矩形。",
                    default: 1.0,
                },
                areaToleranceM2: {
                    type: "number",
                    description:
                        "計算式乘積與實際幾何面積的允許差異（m²）。超過即列入 Mismatches；四捨五入本身就會產生微小差異，故不可設為 0。",
                    default: 0.05,
                },
                dryRun: {
                    type: "boolean",
                    description: "true（預設）＝只回傳算式與對帳結果，不在圖面建立 TextNote。確認對帳全過後再以 false 執行（需同時給 x/y）。",
                    default: true,
                },
                allowMismatches: {
                    type: "boolean",
                    description:
                        "false（預設）＝只要有任何一項對帳不符（Mismatches 非空），dryRun=false 就丟例外、不建立 TextNote。確認過那些差異是可接受的才帶 true 強制寫入。",
                    default: false,
                },
            },
            required: [],
        },
    },
    {
        name: "check_area_calculation",
        description:
            "面積計算檢核（唯讀，不修改模型）：把面積平面上的每個 Area 自動切成矩形與直角三角形（預設水平條，整張圖同方向），列出計算式並對帳。與 create_floor_area_formula 不同，L 形、缺角、內環（鏤空）與斜邊都會自動切分，不需要先畫分割線；圓弧會先以弦切出弓形（外凸相加、內凹相減，寫成扇形減三角形），其餘照一般規則切；橢圓與雲形線列為錯誤，不硬算。取位規則：邊長取 3 位、每塊面積取 2 位後再加總。對帳包含：各塊無重疊、無漏縫、不超出邊界；列式合計與 Revit 面積的差異不超過捨入可解釋的範圍；同樓層是否有 Area 不在視圖中。給 formulaParameter 時另核對既有計算式，結果在 ExistingFormulas：current＝相符、stale＝合計不符、lengths-changed＝合計相符但有長度在圖上量不到、inconsistent＝自己算不攏、conflicting＝同範圍內寫法不同、unverified／unparsable／empty＝無法核對；並附 ProposedFormula（依目前邊界重列）。預設一個 Area 一條；既有算式是多個 Area 合寫時會列為 stale，要照原範圍核對才給 formulaScopeParameters。Passed 只在整張視圖與既有計算式全部無誤時為 true。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: {
                    type: "number",
                    description: "面積平面（Area Plan）的 ElementId。省略時使用目前作用中的視圖。",
                },
                areaIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "只檢核指定的 Area（必須在該視圖中），依給定順序回傳。省略＝視圖中全部。指定時 Passed 一律為 false，因為沒有檢核整層。",
                },
                groupByParameters: {
                    type: "array",
                    items: { type: "string" },
                    description: "依哪些 Area 參數分組小計，例如 [\"用途\"]。名稱依專案而異，請先用 get_element_info 看一個 Area 有哪些參數。省略＝不分組。",
                },
                formulaParameter: {
                    type: "string",
                    description: "存放既有計算式的 Area 文字參數名稱，格式如 (3.2×1.5)+((0.6×0.6)÷2)=4.98。省略＝不核對既有計算式。",
                },
                formulaScopeParameters: {
                    type: "array",
                    items: { type: "string" },
                    description: "哪些參數值相同的 Area 共用一條既有計算式，例如 [\"Name\"] 表示同名的 Area 合寫一條。省略＝每個 Area 各自一條。",
                },
                cutStyle: {
                    type: "string",
                    enum: ["horizontal", "vertical", "fewest", "trapezoid"],
                    description: "切法。horizontal＝水平條（預設，整張圖同方向，便於連續標註尺寸）；vertical＝垂直條；fewest＝塊數最少；trapezoid＝兩邊平行的條帶整塊保留，寫成 ((上底+下底)×高÷2)（pyRevit 按鈕用這個）。",
                    default: "horizontal",
                },
                lengthDecimals: { type: "number", description: "邊長小數位數（公尺）。", default: 3 },
                areaDecimals: { type: "number", description: "每塊面積與合計的小數位數（m²）。", default: 2 },
                boundaryLocation: {
                    type: "string",
                    enum: ["center", "finish", "coreCenter", "coreBoundary"],
                    description: "邊界取線位置。邊界是區域邊界線時不影響結果。",
                    default: "center",
                },
                snapToleranceMm: {
                    type: "number",
                    description: "相距在此值內的座標視為對齊（mm，0～5），避免不到 1 mm 的錯位切出薄片。實際位移回報在 MaxSnapMm。",
                    default: 1,
                },
                narrowPieceMm: { type: "number", description: "窄於此寬度（mm）的塊列為警告。", default: 50 },
                includePieces: {
                    type: "boolean",
                    description: "是否回傳每一塊的頂點座標與尺寸。資料量大，建議搭配 areaIds 使用。",
                    default: false,
                },
            },
            required: [],
        },
    },
    {
        name: "update_area_formulas",
        description:
            "更新面積計算式：依目前邊界重新列式，寫回 Area 的文字參數。計算與核對方式同 check_area_calculation。dryRun=true（預設）只列出每一條的新舊內容並回傳 PlanId；使用者確認後，以相同參數加上 dryRun=false 與該 planId 寫入。預覽之後模型或設定有變就拒絕寫入。全部在同一個交易中，任何一個失敗就全部還原。Items 的 Action：write＝會寫入、keep＝已相符不動、blocked＝對帳未過或參數不能寫、needs-confirmation＝既有內容不是認得的算式或同範圍寫法不同，未經確認不覆蓋。給 totalParameter 時，同一交易一併寫入每個 Area 自己的列式合計，供面積表加總。不改邊界、不畫切線；同時要更新切線與編號時，直接用 update_area_cut_lines 的 updateFormulas=true 一次完成。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "面積平面（Area Plan）的 ElementId。省略時使用目前作用中的視圖。" },
                formulaParameter: { type: "string", description: "要寫入的 Area 文字參數名稱。既有內容會被覆蓋。" },
                formulaScopeParameters: {
                    type: "array",
                    items: { type: "string" },
                    description: "省略（預設）＝一個 Area 一條計算式。只有使用者明確要求合寫時才給，例如 [\"Name\"] 表示同名的 Area 合寫一條，同一條會寫進每個 Area。",
                },
                totalParameter: {
                    type: "string",
                    description: "存放單一 Area 列式合計的數值參數（面積或數字型）。寫入的是該 Area 自己的合計，不是合寫的總和。省略＝不寫。",
                },
                referenceParameters: {
                    type: "array",
                    items: { type: "string" },
                    description: "只核對、不寫入的文字參數，例如用切塊編號寫的計算式。結尾「=合計」與新合計不同時列在 OutdatedReferences；合計相同不代表編號正確。",
                },
                areaIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "只處理這些 Area 所屬的計算式；同範圍的其他 Area 會一起更新。省略＝視圖中全部。",
                },
                dryRun: { type: "boolean", description: "true（預設）＝只預覽，不寫入。", default: true },
                planId: { type: "string", description: "dryRun=false 時必填：使用者確認過的那次預覽所回傳的 PlanId。" },
                overwriteUnrecognized: {
                    type: "boolean",
                    description: "是否也覆蓋 needs-confirmation 的內容。可能是人寫的備註，請先給使用者看過。預覽與寫入要用相同的值。",
                    default: false,
                },
                matchPieces: {
                    type: "boolean",
                    description: "true＝計算式仍正確、但各項的切法或順序與目前切塊不同時也改寫。接著要用 update_area_cut_lines 畫編號時請給 true。",
                    default: false,
                },
                cutStyle: {
                    type: "string",
                    enum: ["horizontal", "vertical", "fewest", "trapezoid"],
                    description: "切法，同 check_area_calculation。",
                    default: "horizontal",
                },
                lengthDecimals: { type: "number", description: "邊長小數位數（公尺）。", default: 3 },
                areaDecimals: { type: "number", description: "每塊面積與合計的小數位數（m²）。", default: 2 },
                boundaryLocation: {
                    type: "string",
                    enum: ["center", "finish", "coreCenter", "coreBoundary"],
                    description: "邊界取線位置。邊界是區域邊界線時不影響結果。",
                    default: "center",
                },
                snapToleranceMm: { type: "number", description: "相距在此值內的座標視為對齊（mm，0～5）。", default: 1 },
            },
            required: ["formulaParameter"],
        },
    },
    {
        name: "update_area_cut_lines",
        description:
            "把面積計算式的切塊畫到面積平面上：在 Area 內部畫切線（詳圖線），每一塊標上編號 (1)、(2)…；編號就是計算式的第幾項，每一條計算式各自從 1 開始。弓形例外：用全樓層順編的字母 (A)、(B)…，相鄰 Area 一加一減的同一塊弓形共用一個字母、只標一次，所以有圓弧時請整張視圖一起執行。給 numberParameter 時一併寫入編號算式，例如 (1)+(2)=12.34。改圖後的例行更新請給 updateFormulas=true：計算式、數值合計、切線、編號在同一個交易內一起更新並對帳，結果看 Passed。未給時只讀計算式，與切塊不一致的範圍列為 blocked。只更換本工具先前畫的元素，不碰手畫的詳圖或其他外掛的元件；沒有變動的 Area 不重畫，手動移動過的編號會保留（redrawAll=true 除外）。重畫時，標註在舊切線上的尺寸會一起消失並列在 Warnings。dryRun=true（預設）只預覽並回傳 PlanId；使用者確認後以相同參數加 dryRun=false 與 planId 寫入。單一交易，可一次復原。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "面積平面（Area Plan）的 ElementId。省略時使用目前作用中的視圖。" },
                formulaParameter: { type: "string", description: "存放尺寸計算式的 Area 文字參數名稱。updateFormulas=true 時會更新，否則只讀取。" },
                updateFormulas: {
                    type: "boolean",
                    description: "true＝一併依目前邊界更新 formulaParameter（規則同 update_area_formulas 加 matchPieces=true）。同一範圍的計算式、切線、編號全部能處理才會動，不會只更新一半。",
                    default: false,
                },
                totalParameter: {
                    type: "string",
                    description: "存放單一 Area 列式合計的數值參數（面積或數字型）。只能與 updateFormulas=true 一起用。省略＝不寫。",
                },
                redrawAll: {
                    type: "boolean",
                    description: "true＝切塊沒變的 Area 也重畫，重新安排所有編號的位置。手動移動過的編號會被重排，請先告知使用者。",
                    default: false,
                },
                dimensions: {
                    type: "boolean",
                    description: "true＝一併在每一塊旁建立尺寸，讓計算式的每個數字（邊長、底、高、半徑）在圖上找得到。尺寸帶本工具的標記，重畫時跟著切線一起刪除重建；手標的尺寸不動。預設 false（不建尺寸，維持原行為）。某個尺寸找不到可參照的端點、或建立後量到的值與算式不符時，只略過那一個並列在 Warnings，切線與編號照畫。弓形的半徑與矢高依賴實機行為，建不出來時請手動標註。第一次建立時會試著建立「面積尺寸」類型（公尺、三位小數）；失敗則用預設尺寸類型。",
                    default: false,
                },
                dimensionStyle: {
                    type: "string",
                    enum: ["text", "dimension", "component"],
                    description: "dimensions=true 時數字怎麼標。component＝放置沿線詳圖元件（預設族群 ANN_步行距離 的「建照面積」與「建照面積_下」類型，可用 componentFamily／componentType／componentTypeBelow 改）：一個元件同時是線與數字，數字取自元件自己的長度，邊長的線放在邊旁、像尺寸線；半徑沒有線，仍用文字。族群必須已載入專案。text（預設）＝純數字文字貼在邊旁、沿邊旋轉，沒有尺寸線與記號，畫面最乾淨，但數字不會跟著模型更新、也無法讀回稽核（改圖後重跑本工具即同步）；dimension＝Revit 線性／徑向尺寸（公尺三位、淺灰細線、不帶單位符號），值跟著模型。高沒有現成的邊可標時，兩種都會先畫一條虛線輔助線。",
                    default: "text",
                },
                componentFamily: { type: "string", description: "dimensionStyle=component 用的沿線詳圖元件族群名，預設 ANN_步行距離。" },
                componentType: { type: "string", description: "數字在線的上側（線方向由左往右時的左側）用的類型，預設「建照面積」。" },
                componentTypeBelow: { type: "string", description: "數字在線的下側用的類型，預設「建照面積_下」。" },
                formulaScopeParameters: {
                    type: "array",
                    items: { type: "string" },
                    description: "省略（預設）＝一個 Area 一條計算式，編號各自從 1 開始。只有使用者明確要求合寫時才給，例如 [\"Name\"]；合寫的 Area 連續編號。",
                },
                numberParameter: { type: "string", description: "寫入編號算式的 Area 文字參數名稱。省略＝不寫。" },
                areaIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "只處理這些 Area 所屬的計算式；同範圍的其他 Area 會一起處理。省略＝視圖中全部。",
                },
                dryRun: { type: "boolean", description: "true（預設）＝只預覽，不寫入。", default: true },
                planId: { type: "string", description: "dryRun=false 時必填：使用者確認過的那次預覽所回傳的 PlanId。" },
                overwriteUnrecognized: {
                    type: "boolean",
                    description: "是否也覆蓋 needs-confirmation 的內容（numberParameter 不是編號算式，或 updateFormulas 時計算式不是認得的格式）。可能是人寫的，請先給使用者看過。",
                    default: false,
                },
                lineStyleName: { type: "string", description: "切線的線型名稱，必須已存在。省略＝使用「面積切塊線」，沒有就自動建立，外觀可在 Revit 的線型設定中修改。" },
                textTypeName: { type: "string", description: "編號的文字類型名稱，必須已存在。省略＝使用「面積切塊編號」，沒有就以 2 mm 自動建立。" },
                includeGeometry: { type: "boolean", description: "是否回傳每條切線與每個編號的座標（mm）。資料量大。", default: false },
                cutStyle: {
                    type: "string",
                    enum: ["horizontal", "vertical", "fewest", "trapezoid"],
                    description: "切法，必須與 update_area_formulas 相同。",
                    default: "horizontal",
                },
                lengthDecimals: { type: "number", description: "邊長小數位數（公尺）。", default: 3 },
                areaDecimals: { type: "number", description: "每塊面積與合計的小數位數（m²）。", default: 2 },
                boundaryLocation: {
                    type: "string",
                    enum: ["center", "finish", "coreCenter", "coreBoundary"],
                    description: "邊界取線位置。邊界是區域邊界線時不影響結果。",
                    default: "center",
                },
                snapToleranceMm: { type: "number", description: "相距在此值內的座標視為對齊（mm，0～5）。", default: 1 },
            },
            required: ["formulaParameter"],
        },
    },
    {
        name: "create_wall_outline_area",
        description:
            "繞牆面積：沿整層外牆畫出區域邊界線外框，並可放置 Area 與面積標籤，是 create_floor_area_formula 的前置步驟。只能在建地平面圖（Area Plan）作業；在樓板平面圖呼叫會直接報錯，請先切到同樓層的建地平面圖。需要一個建物室內的種子點 x/y（mm），通常先用 pick_points 請使用者在 Revit 點一下。內外牆由 Revit 的房間封閉判定決定（在一定回滾的交易裡放暫時 Room 探測），探測期間暫時忽略房間分隔線與柱，模型不會被改動。dryRun=true（預設）只回傳外框面積、頂點與外牆清單；確認後以 dryRun=false 寫入。拿到外框後，使用者自行用區域邊界線切成矩形與三角形，再跑 create_floor_area_formula。",
        inputSchema: {
            type: "object",
            properties: {
                x: {
                    type: "number",
                    description: "種子點 X（mm，專案座標）：建物室內任一點。可用 pick_points 取得。",
                },
                y: {
                    type: "number",
                    description: "種子點 Y（mm，專案座標）。",
                },
                viewId: {
                    type: "number",
                    description: "建地平面圖 ElementId。省略時使用目前作用中的視圖（必須是建地平面圖）。",
                },
                boundaryLocation: {
                    type: "string",
                    enum: ["center", "core", "exterior"],
                    description:
                        "外框取線位置。center（預設）＝牆心，與送照樓地板面積慣例一致；core＝結構層中心；exterior＝外牆面（逐道牆依厚度外推，只支援直線牆）。",
                    default: "center",
                },
                dryRun: {
                    type: "boolean",
                    description: "true（預設）＝只回傳外框面積、頂點、外牆 ID，不寫入。確認後以 false 執行。",
                    default: true,
                },
                placeArea: {
                    type: "boolean",
                    description: "dryRun=false 時是否在種子點放置 Area。",
                    default: true,
                },
                tagArea: {
                    type: "boolean",
                    description: "放置 Area 時是否一併放面積標籤。",
                    default: true,
                },
            },
            required: ["x", "y"],
        },
    },
];
