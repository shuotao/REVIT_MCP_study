import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 實驗性（wave T-C2，提案 #174，規格作者 @Jacky820507）：材質盤點／批次編輯、房間逐面材質明細、
 * 依樓層建平面、視圖比例批次、元素參數表批次寫值。依 Issue 規格由本專案撰寫實作（非 fork 收編）。
 * 方法：domain/material-inventory-batch-edit.md、domain/plan-and-room-elevation-view-creation.md、
 * domain/view-sheet-naming-and-scale-management.md、domain/schedule-batch-management.md、domain/floor-level-ordering.md。
 * 純邏輯離線測試：tests/RevitMCP.Tests.MaterialViewParam。未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1。
 *
 * 標註：get_material_usage／get_room_material_details 為唯讀（get_ 前綴，handler 不開 Transaction）；
 * batch_set_view_scale 不給 scale 時唯讀，但給 scale 會寫入，batch_ 前綴 → readOnlyHint=false（誠實宣告可寫）。
 */

const dryRunProp = {
    type: "boolean",
    description: "預設 true：只預覽不改模型。看過預覽、明確同意後才設 false 寫入。",
    default: true,
};

export const expMaterialViewParamTools: Tool[] = [
    {
        name: "get_material_usage",
        description:
            "唯讀材質反查：每個材質被誰使用（不開 Transaction）。實例層級含非油漆材質的面積與體積、油漆面積；類型層級含複合結構層材質與類型上的材質型參數。範圍 scope：project（預設）／active-view／selection。search 以 NFKC、不分大小寫比對名稱、Id、分類、說明、標記、製造商、型號。usage=used／unused 篩選；IsUsed＝實例或類型參照數 > 0。「未使用」只代表本次掃描範圍內沒找到，不等於可以安全清除（連結模型、族群內部、範圍外都掃不到）。面積 m²、體積 m³。方法見 domain/material-inventory-batch-edit.md §1。",
        inputSchema: {
            type: "object",
            properties: {
                scope: { type: "string", enum: ["project", "active-view", "selection"], default: "project", description: "掃描範圍" },
                search: { type: "string", description: "關鍵字（NFKC、不分大小寫，包含比對）" },
                usage: { type: "string", enum: ["all", "used", "unused"], default: "all", description: "使用狀態篩選" },
                limit: { type: "integer", default: 500, description: "最多回傳幾個材質（計數仍涵蓋全部符合者）" },
                includeTypeIds: { type: "boolean", default: false, description: "每個材質列出最多 50 個參照它的類型 ElementId" },
            },
        },
    },
    {
        name: "batch_edit_materials",
        description:
            "多材質批次改名（新名＝前綴＋原名做尋找取代＋後綴；尋找字串為字面字串，預設不分大小寫）及／或批次改圖形與識別欄位。寫入前預檢，任一成立即整批擋下、不寫入：新名空白或含禁用字元、兩個選取材質變成同名、新名等於另一個選取材質的現名（互換／佔用未實作故擋下）、新名與未選取材質撞名；名稱比較採 NFKC、不分大小寫。欄位值先驗證（RGB 0–255、透明度 0–100、光澤 0–128、平滑度 0–100、填充樣式須存在，切割圖案只接受繪圖填充樣式），超出範圍擋下而非夾值。dryRun 預設 true。寫入為單一 Transaction，Regenerate 後在交易內逐欄讀回，任一不符整批回復，並確認 Commit 為 Committed。重跑時已符合的名稱與欄位不寫（冪等）。方法見 domain/material-inventory-batch-edit.md §2–§3。",
        inputSchema: {
            type: "object",
            properties: {
                materialIds: { type: "array", items: { type: "integer" }, description: "要編輯的材質 ElementId（必填）" },
                rename: {
                    type: "object",
                    description: "改名規則（選填）",
                    properties: {
                        prefix: { type: "string" },
                        find: { type: "string", description: "字面尋找字串" },
                        replace: { type: "string", description: "取代字串（不展開 $ 群組參照）" },
                        suffix: { type: "string" },
                        matchCase: { type: "boolean", default: false },
                    },
                },
                edit: {
                    type: "object",
                    description: "欄位編輯（選填；只套用有給的欄位）",
                    properties: {
                        color: { type: "object", description: "著色色彩 {r,g,b}；未指定 useRenderAppearance 時會關閉「使用彩現外觀」讓色彩生效", properties: { r: { type: "integer" }, g: { type: "integer" }, b: { type: "integer" } } },
                        transparency: { type: "integer", description: "0–100" },
                        shininess: { type: "integer", description: "0–128" },
                        smoothness: { type: "integer", description: "0–100" },
                        useRenderAppearance: { type: "boolean" },
                        surfaceForegroundPattern: { type: "string", description: "填充樣式名稱；solid＝實心填滿；none＝清除" },
                        surfaceForegroundColor: { type: "object", properties: { r: { type: "integer" }, g: { type: "integer" }, b: { type: "integer" } } },
                        cutForegroundPattern: { type: "string", description: "繪圖填充樣式名稱；solid＝實心填滿；none＝清除" },
                        cutForegroundColor: { type: "object", properties: { r: { type: "integer" }, g: { type: "integer" }, b: { type: "integer" } } },
                        materialClass: { type: "string", description: "材質分類" },
                        description: { type: "string" },
                        mark: { type: "string" },
                        manufacturer: { type: "string" },
                        model: { type: "string" },
                    },
                },
                dryRun: dryRunProp,
            },
            required: ["materialIds"],
        },
    },
    {
        name: "get_room_material_details",
        description:
            "唯讀逐房逐面材質分解與面積對帳（不開 Transaction）。以 SpatialElementGeometryCalculator（Finish 邊界）把房間各面拆成子面，材質取相鄰元素面的材質；每個面的子面面積加總對到面面積（容差 1e-7 ft² 或相對 1e-6）：不足補一列「(未指定材質)」估算列、超出則等比縮小並警告、子面讀取失敗則整面列為估算未知列。面類型依法向量：與鉛直夾角 < 45° 為 wall，朝下 floor，朝上 ceiling，無法判定為 other。門窗開口一律不扣（無法證明歸屬時不扣的保守原則）。精確路徑失敗的房間退回「邊界線段長 × 房間高度」估算（method=Fallback_BoundarySegments、estimated=true）並列在 FallbackRooms。只處理已放置（面積 > 0）的房間；明細、房間別、材質別由同一批明細列導出。方法見 domain/material-inventory-batch-edit.md §4。",
        inputSchema: {
            type: "object",
            properties: {
                scope: { type: "string", enum: ["all", "selection", "view"], default: "all", description: "未給 roomIds 時的房間範圍（view＝作用中視圖）" },
                roomIds: { type: "array", items: { type: "integer" }, description: "指定房間 ElementId（優先於 scope）" },
                levelId: { type: "integer", description: "只取這個樓層的房間" },
                levelName: { type: "string", description: "樓層名稱（levelId 的替代）" },
                surfaces: { type: "array", items: { type: "string", enum: ["floor", "wall", "ceiling", "other"] }, description: "只輸出這些表面類型（預設全部）" },
                maxRooms: { type: "integer", default: 100, description: "最多處理幾間房（依樓層標高、房號排序後截斷）" },
            },
        },
    },
    {
        name: "create_plans_by_level",
        description:
            "依同一套命名與比例規則，為多個樓層一次建立樓層／天花／結構平面（ViewPlan.Create）。樓層依 domain/floor-level-ordering.md 解析與排序（基礎 FN/BS → 地下 → 地上與夾層 → 屋突 → 未解析；棟別前綴 A-、B- 先剝除），回傳分組與解析結果。視圖名＝前綴-樓層-後綴（空段略過、大小寫只作用在樓層名、禁用字元換成 _）。同名、同類型、同樓層的平面已存在 → 略過並回報 AlreadyExists（冪等、不覆寫）；與其他既有視圖或同批名稱撞名 → 加「 (2)」「 (3)」並回報。比例：樣板控制比例時以樣板為準不寫；否則寫指定比例（100、1:100、1/100）；先設比例再設樣板。可寫圖紙上標題（VIEW_DESCRIPTION，前後綴都空白則不寫）。scopeBoxIds：每張平面依每個範圍框建從屬視圖（母名-範圍框名）。dryRun 預設 true。寫入為一個 Transaction、每列一個 SubTransaction：依 domain，單列失敗只略過該列並回報，整批可一次復原；atomic=true 時任一列失敗整批回復。",
        inputSchema: {
            type: "object",
            properties: {
                planType: { type: "string", enum: ["floor", "ceiling", "structural"], default: "floor" },
                viewFamilyTypeId: { type: "integer", description: "視圖類型。預設：該族第一個視圖類型（依 Id）" },
                levelIds: { type: "array", items: { type: "integer" } },
                levelNames: { type: "array", items: { type: "string" }, description: "完全相同，或 NFKC 不分大小寫後恰好一個。任一找不到就整批拒絕。兩者都不給＝全部樓層" },
                prefix: { type: "string" },
                suffix: { type: "string" },
                levelCase: { type: "string", enum: ["keep", "lower", "upper"], default: "keep" },
                sheetTitlePrefix: { type: "string" },
                sheetTitleSuffix: { type: "string" },
                sheetTitleCase: { type: "string", enum: ["keep", "lower", "upper"], default: "keep" },
                scale: { anyOf: [{ type: "integer" }, { type: "string" }], description: "100、'1:100' 或 '1/100'（範圍 1–24000）。省略＝類型預設" },
                viewTemplateId: { type: "integer", description: "視圖樣板 Id；ViewType 不符時預覽標 ⚠ 不阻擋" },
                scopeBoxIds: { type: "array", items: { type: "integer" }, description: "每張平面依每個範圍框建一個從屬視圖" },
                atomic: { type: "boolean", default: false, description: "true＝任一列失敗整批回復；預設 false（依 domain：單列失敗只略過該列）" },
                dryRun: dryRunProp,
            },
        },
    },
    {
        name: "batch_set_view_scale",
        description:
            "盤點或批次設定視圖比例。圖紙本身沒有比例，其比例即放在上面的視圖的比例，因此 viewIds 與 sheetIds 只是挑選同一批視圖的兩種方式（以視圖 Id 去重），至少給一個。不給 scale＝唯讀盤點（依比例分組計數與樣本名，不開交易）。給 scale（接受 100、1:100、1/100、全形數字，範圍 1–24000，超出在開交易前擋下）時逐一判斷：沒有比例參數、比例由視圖樣板控制（附樣板名）、比例唯讀（例如從屬視圖）、視圖樣板本身 → 列為 Blocked 回報，不強制寫入；已是目標比例 → AlreadyTarget 不動。dryRun 預設 true。寫入為單一 Transaction、全有全無並確認 Committed，回傳受影響圖紙號碼並提示重新同步視埠標題。方法見 domain/view-sheet-naming-and-scale-management.md §2。",
        inputSchema: {
            type: "object",
            properties: {
                viewIds: { type: "array", items: { type: "integer" } },
                sheetIds: { type: "array", items: { type: "integer" }, description: "取這些圖紙上已放置的視圖" },
                scale: { anyOf: [{ type: "integer" }, { type: "string" }], description: "目標比例，例如 100、'1:100'、'1/100'。省略＝盤點" },
                dryRun: dryRunProp,
            },
        },
    },
    {
        name: "batch_set_element_parameters",
        description:
            "以單一 all-or-nothing 交易寫入「元素 × 參數 × 值」表格，每格可帶不同值（最多 5000 格）。target=auto（預設）時元素有該實例參數就寫實例，否則寫其類型參數；instance／type 強制指定。依（寫入目標, 參數）合併：同一目標（多半是同一類型）被要求寫成不同值（忽略前後空白）即衝突，整批拒絕並列出衝突，不會有值被無聲覆蓋；任一格找不到元素／參數、參數唯讀也整批拒絕。值依儲存型別寫入：文字直接設；是／否接受 true/false、1/0、yes/no、是/否；數值以專案顯示單位解讀。dryRun 預設 true：在交易內試寫取得 Revit 實際接受的值（舊 → 新）後回復；dryRun=false 時任一格失敗整批回復，並確認 Commit 為 Committed。已是目標值的格不算變更，全部已符合時不提交（冪等）。方法見 domain/schedule-batch-management.md D-5／D-6。",
        inputSchema: {
            type: "object",
            properties: {
                changes: {
                    type: "array",
                    maxItems: 5000,
                    items: {
                        type: "object",
                        properties: {
                            elementId: { type: "integer" },
                            parameter: { type: "string", description: "參數名稱（或 BuiltInParameter 列舉名）" },
                            value: { anyOf: [{ type: "string" }, { type: "number" }, { type: "boolean" }] },
                            target: { type: "string", enum: ["auto", "instance", "type"], default: "auto" },
                        },
                        required: ["elementId", "parameter", "value"],
                    },
                },
                dryRun: dryRunProp,
            },
            required: ["changes"],
        },
    },
];
