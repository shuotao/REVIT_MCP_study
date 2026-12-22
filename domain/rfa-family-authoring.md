---
name: rfa-family-authoring
description: "用 rfa_* 工具在族群編輯器中建立參數化族群的 SOP：前置條件、建立順序（類型→參數→參考平面→尺寸標籤→形體→對齊鎖定→撓曲測試）、四種形體（擠出/融合/掃掠/參考線掃掠）的座標約定、參數化管件配方，以及實測確認行不通的路線。觸發：族群建模、RFA 建模、參數化族群、族群編輯器、rfa_create_extrusion、參考線掃掠、Rhino 轉族群。"
metadata:
  version: "1.1"
  updated: "2026-12-22"
  created: "2026-11-10"
  references:
    - "Revit API: FamilyItemFactory (NewExtrusion / NewBlend / NewSweep / NewReferencePlane / NewDimension / NewAlignment)"
    - "Revit API: FamilyManager (AddParameter / SetFormula / AssociateElementParameterToFamilyParameter)"
  related:
    - GM_rfa-family-injection.md
    - tool-capability-boundary.md
    - family-inventory-cleanup.md
  referenced_by: []
  tags: [族群, family, rfa, 族群編輯器, 參數化, extrusion, sweep, blend, reference-plane, reference-line, 實驗性, 符號線, 旋轉, 掃掠融合, 巢狀族群, 接頭, import-cad]
---

# RFA 族群建模工作流程（rfa_* Family Authoring）

`rfa_*` 系列共 10 支工具，作用對象是 **Revit 目前作用中的族群文件（.rfa）**。用途是讓 AI 在族群編輯器裡建立參考平面、參數、類型與形體，並把形體綁到參數上，做出可撓曲（flex）的參數化族群。

本文件定義「怎麼用、照什麼順序用、哪些路線已確認走不通」。工具的完整參數以 `MCP-Server/src/tools/rfa-family-tools.ts` 為準。

---

## 1. 前置條件（Prerequisites）

| 條件 | 說明 |
|---|---|
| 作用中文件必須是族群檔 | 由使用者在 Revit 手動開啟既有 .rfa，或用族群樣板新建。作用中文件是專案檔時，所有 `rfa_*` 工具都會直接拒絕 |
| 工具不負責開檔、存檔、載入專案 | 沒有開新族群、儲存 .rfa、Load into Project 的工具。這三步由使用者在 Revit 中完成 |
| 材質要先存在於族群檔 | `material` 參數只能填族群檔內已有的材質名稱，工具不會從專案或材質庫帶入 |
| 單位 | 長度 mm、角度 度、面積 m²、體積 m³、是/否 用 true/false、材質用名稱 |
| 實機驗證範圍 | 2026-11 只在 **Revit 2027** 實測通過；R22–R26 可編譯但未實測 |

---

## 2. 工具總覽（Tool Map）

| 工具 | 作用 | 唯讀 |
|---|---|---|
| `rfa_get_document_info` | 讀族群類別、放置型式、類型、參數現值、參考平面、樓層、視圖、既有形體 | ✅ |
| `rfa_set_family_type` | 建立或更新類型，設值／公式，可改名；被操作的類型會成為目前類型 | |
| `rfa_add_parameter` | 新增族群參數（9 種資料型別，可帶公式或初值） | |
| `rfa_create_reference_plane` | 建立具名參考平面（簡式 normal + offsetMm，或進階式三向量） | |
| `rfa_create_dimension` | 在平行參考平面之間標尺寸；兩平面可掛長度參數標籤，三個以上可設 EQ | |
| `rfa_create_extrusion` | 擠出（實體／空心），可多迴圈開孔 | |
| `rfa_create_blend` | 融合：底部一個迴圈、頂部一個迴圈 | |
| `rfa_create_sweep` | 掃掠：沿平面路徑；或沿參考線＋直徑參數做參數化圓管 | |
| `rfa_create_reference_line` | 在參考平面上建立直線或三點圓弧參考線，並約束到其他參考平面 | |
| `rfa_align_to_reference_plane` | 把形體上與參考平面共面的面鎖到該平面 | |

同名的參考平面與參數會**跳過不重建**，所以重跑同一步是安全的。

---

## 3. 標準建立順序（Standard Sequence）

參數化族群的關係鏈是：**參數 → 尺寸標籤 → 參考平面 → 鎖定 → 形體**。任何一環沒接上，形體就不會跟著參數動。

```
1. rfa_get_document_info         先讀現況，確認是族群檔、有沒有類型
2. rfa_set_family_type           樣板常常是 0 個類型 → 先建一個類型
3. rfa_add_parameter             建參數（長度、材質、可見性……）
4. rfa_create_reference_plane    建骨架平面（Left/Right/Front/Back/Top…）
5. rfa_create_dimension          兩平面＋label 綁參數；三平面＋equalize 設 EQ
6. rfa_create_extrusion / blend / sweep   形體畫在「剛好落在平面上」的位置
7. rfa_align_to_reference_plane  把形體的面鎖到平面
8. rfa_set_family_type           換一組值做撓曲測試，再換回來
```

### 步驟要點

- **第 2 步不可省略**：族群目前沒有任何類型時，`rfa_add_parameter` 的 `value` 不會寫入，回傳會帶 note 提醒。
- **公式驅動的參數不能直接給值**：有 `formula` 的參數，`rfa_set_family_type` 的 `values` 會被拒絕；要改值就先在 `formulas` 給空字串清掉公式。
- **第 5 步之前，平面位置要等於參數現值**：例如「寬度」= 600，Left/Right 就要先建在 ±300。尺寸綁參數後，平面會跟著參數移動。
- **第 6 步形體要畫在骨架上**：形體的面必須已經和參考平面共面，第 7 步才找得到那個面。
- **第 8 步撓曲測試**：至少換一組明顯不同的值（例如 600×400 → 800×500），確認形體跟著變，再換回原值。

---

## 4. 座標與平面約定（Coordinate Conventions）

### 4.1 參考平面（簡式）

| normal | 平面方向 | 自動放置的視圖 |
|---|---|---|
| `X` | 垂直，位於 x = offsetMm | 平面圖 |
| `Y` | 垂直，位於 y = offsetMm | 平面圖 |
| `Z` | 水平，位於 z = offsetMm | 前／後立面 |

### 4.2 草圖平面與擠出方向

| plane | 2D 座標 [u, v] | 擠出／融合方向 |
|---|---|---|
| `XY` | u = X, v = Y | +Z |
| `XZ` | u = X, v = Z | **−Y** |
| `YZ` | u = Y, v = Z | +X |
| `referencePlane` | 沿該平面自己的 X/Y 向量，原點為平面原點 | 平面法向量 |

`endOffsetMm` 給負值會往反方向擠出。

### 4.3 「XY/XZ/YZ」與「referencePlane」的差別

用 `plane: "XY"` 等方式建立的形體，工作平面**沒有關聯到任何參考平面**；參考平面移動時形體不會跟著走。要讓形體的草圖平面跟著參數移動，請改用 `referencePlane: "<平面名稱>"`。

### 4.4 輪廓（profiles）

每個迴圈只能給 `points`、`rectangle`、`circle` 其中一種：

- `points`：至少 3 點，自動封閉；任一段短於 0.5 mm 會被拒絕（請先合併重複點）。
- 第一個迴圈是外框，後續落在外框內的迴圈變成開孔（擠出、掃掠適用；融合底部與頂部各只能一個迴圈）。
- 從 Rhino 等外部模型轉入時，**曲線邊要離散成 points，只有完整圓可以直接用 circle**。

---

## 5. 四種形體的用法

### 5.1 擠出（Extrusion）

最常用。`associate` 可綁：`extrusionEnd`、`extrusionStart`（長度參數）、`material`（材質參數）、`visible`（是/否參數）。

> 例：板厚由參數「厚度」控制 → `associate: {"extrusionEnd": "厚度"}`。

### 5.2 融合（Blend）

`baseProfile` → `topProfile`，相距 `heightMm`。`associate` 可綁 `blendTop`、`blendBase`、`material`、`visible`。

- Revit 2027 的 `NewBlend` 實際上把**第一個**輪廓引數當成頂部，與 API 文件寫法相反。工具會比對回傳的頂部／底部迴圈組成（曲線種類＋總長），順序反了就刪掉重建，並在 warnings 註明。
- 回傳的 TopProfile / BottomProfile 曲線組成就是自檢結果：方底圓頂應看到 bottom「4 Line」、top「2 Arc」。

### 5.3 掃掠（Sweep，固定路徑）

用於扶手、線腳、框料。路徑必須**在同一平面**上：

- `pathPoints`（多段線，可 `closed`）或 `pathSegments`（line / 三點 arc）。
- 斷面以 [u, v] mm 繪製，Revit 會把它放在路徑起點、垂直於路徑。
- 3D 空間曲線請拆成多段平面路徑，各自建一個掃掠。
- 斷面太大會在路徑轉角自我交錯而失敗，先縮小斷面或放大轉角半徑。

固定路徑的掃掠**不會跟著參數移動**。要參數化請用 5.4。

### 5.4 參數化圓管（Reference Line + Sweep）

這是參數化管件、桿件、曬衣架、欄杆的標準配方：**位置由參考線控制，管徑由斷面直徑標籤控制**。

```
1. rfa_add_parameter          建「管徑」與各位置參數（長度）
2. rfa_create_reference_plane 建好約束用的參考平面
3. rfa_create_reference_line  hostPlane = 參考線所在平面
                              constraints:
                                - 對齊鎖定：省略 distanceParameter（該部位必須已在平面上）
                                - 以參數標距：給 distanceParameter（目前距離必須等於參數值）
                              圓弧可加 radiusParameter
4. rfa_create_sweep           pathReferenceLineIds = 第 3 步回傳的 id（首尾相接、同一平面）
                              diameterParameter = "管徑"，profiles 可省略
5. 檢查回傳的 flexCheck       工具會暫時把管徑 +10 mm，確認斷面圓弧半徑等於參數一半再復原
```

約束 target 說明：

| target | 適用 | 說明 |
|---|---|---|
| `curve` | 直線 | 線本身平行於某參考平面時，鎖到該平面或與它標距 |
| `start` / `end` | 直線、圓弧 | 端點 |
| `center` | 圓弧 | 圓心 |

- 參考線會隨 `hostPlane` 沿其法向移動；平面內的兩個方向要靠 constraints 控制。
- 參考線若高於平面圖的剖切面，工具會自動提高該平面圖的視圖範圍，並在 warnings 註明。
- Revit 拒絕約束（多半是過度約束）時，整個交易會被復原，不會留下半成品。

---

## 6. 對齊與尺寸（Constraints）

### 6.1 `rfa_create_dimension`

- 參考平面必須互相平行；順序不重要，工具會沿法向排序。
- `label`：只能用在**剛好兩個**平面，且參數必須是長度型別。
- `equalize`：需要**三個以上**平面。
- 視圖自動挑選：垂直平面用平面圖，水平平面用立面；也可用 `viewName` 指定。

常見骨架：Left / 中心 / Right 三平面設 EQ，Left / Right 再標一道「寬度」。這樣改寬度時形體會對稱縮放。

### 6.2 `rfa_align_to_reference_plane`

- 對每個參考平面，找出形體上**已經與它共面**的平面面，建立鎖定對齊。
- 面沒有落在平面上就找不到，不會自動移動形體。

---

## 7. 確認行不通的路線（Dead Ends）

以下是 2026-11 實測確認走不通的作法，**不要再嘗試**：

| 作法 | 結果 | 改用 |
|---|---|---|
| 用 `SketchEditScope` 編輯族群內的草圖 | 拋出「document is not a project document」，此 API 只能在專案檔使用 | 參考線＋掃掠（5.4） |
| 在草圖模式外，對草圖曲線（例如圓心）建立對齊 | 「Failed to create the alignment」 | 參考線＋掃掠（5.4） |
| 在草圖模式外，對草圖圓弧的參考標尺寸並掛參數 | Revit 接受，但約束錯誤：圓跳到平面上、管徑變成兩倍，還改寫了其他參數值 | 位置走參考線，尺寸只用斷面直徑標籤 |

結論：族群文件沒有可用的草圖編輯 API。**唯一可靠的草圖約束是斷面圓弧上的直徑標籤**；位置類約束一律走參考平面或參考線。

---

## 8. 常見錯誤訊息對照（Troubleshooting）

| 訊息重點 | 原因 | 處理 |
|---|---|---|
| 作用中的文件是專案檔 | 目前視窗不是 .rfa | 請使用者切換到族群編輯器視窗 |
| 族群目前沒有任何類型，未寫入 value | 樣板沒有類型 | 先 `rfa_set_family_type` 建類型，再補值 |
| 找不到材質 | 材質不在族群檔中 | 請使用者先在族群檔建立或傳遞材質；或省略 material |
| 綁定失敗（兩邊型別需相同） | 例如把長度屬性綁到數字參數 | 參數型別改成相符的型別 |
| 建立擠出失敗 | 輪廓不封閉、自我交錯，或樣板不支援（概念量體／自適應族群） | 檢查輪廓；換一般族群樣板 |
| 掃掠路徑必須位於同一個平面上 | 3D 路徑 | 拆成多個平面掃掠 |
| 距離是 X mm，但參數是 Y mm | 約束前幾何位置與參數現值不一致 | 先把參數值設成目前距離，或把幾何畫到正確位置 |
| 交易被復原，可能是過度約束 | 同一方向被約束兩次 | 拿掉重複的約束 |

---

## 9. 回報要求（Reporting）

依 `CLAUDE.md` Tool Call Data Honesty：回報給使用者的元素 ID、參數值、平面名稱、類型名稱，都必須來自本輪工具回傳。完成後至少回報：

1. 建立了哪些參數、參考平面、形體（附 id）。
2. 哪些形體綁了哪些參數。
3. 撓曲測試用了哪兩組值、結果是否跟著變。
4. 所有 warnings（不要省略）。

---

## 10. 實驗性工具（收編自 fork，未經本專案實機驗證）

> 本文件對應的工具目前為實驗性（未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1）。

本節對應 17 支實驗性 `rfa_*` 工具：`rfa_create_symbolic_line`、`rfa_save_as`、`rfa_new_family`、`rfa_open_family`、`rfa_load_into_project`、`rfa_create_revolution`、`rfa_create_swept_blend`、`rfa_create_material`、`rfa_set_form_visibility`、`rfa_place_nested_family`、`rfa_modify_parameter`、`rfa_delete_parameter`、`rfa_create_connector`、`rfa_list_constraints`、`rfa_delete_elements`、`rfa_import_cad`、`rfa_cut_geometry`。工具定義在 `MCP-Server/src/tools/exp-rfa-family-tools.ts`，與第 1–9 節的 10 支穩定工具分開。

- 本節內容整理自貢獻者 fork 的文件。凡寫「實測」「已驗證」之處，**都是作者自述**，本專案尚未在 Revit 實機重現。
- 這些工具中，檔案類（`rfa_save_as`、`rfa_new_family`、`rfa_open_family`、`rfa_load_into_project`、`rfa_import_cad`）的路徑一律由呼叫端提供；覆蓋既有檔案必須明確傳 `overwrite: true`，執行前向使用者確認。
- 刪除類（`rfa_delete_elements`、`rfa_delete_parameter`）預設 `dryRun`；要實際刪除先把報告給使用者看。
- 作者另有新增 `rfa_add_parameter` 的共用參數模式、`circle.diameterParameter`、角度標註等對既有穩定工具的修改，**本專案未收編**，因此本節不記載。
- fork 的 `rfa-generate` skill 與 `rfa-family-verifier` agent 依賴本專案沒有的工具（`find_host_at_point` 與外部 Rhino MCP），未收編；其驗證方法（原文件第 10 節）因此也未收編。

### 10.1 符號線（Symbolic Line）

符號線是族群的 2D 表現，例如門的立面開門方向線、平面門弧線。它只在**與 `hostPlane` 平行的視圖**顯示。

- `hostPlane`：符號線的工作平面。門的立面開門方向線通常畫在 `Interior` 或 `Exterior` 平面上。
- `subcategory`：族群類別底下的子類別名稱，決定線型（例如門的 `Elevation Swing`）。名稱不存在時，錯誤訊息會列出可用的子類別。
- `constraints`：與 `rfa_create_reference_line` 相同（`curve` / `start` / `end` / `center`，對齊鎖定或以參數標距）。

- `radiusParameter`（單一圓弧，2026-11-20 新增並實測）：圓弧半徑綁參數，搭配 `center` 對齊兩條中心軸，平面圖例的圓就會跟著尺寸走。
- **斜線端點不能「對齊鎖定」到參考平面**（實測錯誤：The two references are not geometrically aligned）。平面圖例的 X 線請改用 `distanceParameter`：每個端點對兩條中心軸各標一道距離（例：`符號X半距 = 燈罩直徑 * 0.353553`），實測直徑變更後端點跟著移動。

**修改既有族群時**：既有符號線的端點約束無法經由 API 改掛到別的參考平面。要讓它跟著新的平面走，作法是先用 `get_element_geometry` 記下原線的端點與 `get_element_info` 的 Subcategory，用 `rfa_create_symbolic_line` 在新位置重畫並約束，確認無誤後再用 `rfa_delete_elements` 刪除舊線。

> 例：門上方加了氣窗後，立面開門方向線的頂點要從洞口頂改鎖到門扇頂——重畫四條線，頂點約束到「門扇頂」與中心平面，鉸鏈側端點約束到 Left / Right 與門扇半高平面。

**批次模式（polylines）**（2026-11-18 新增，**尚未在 Revit 中實機驗證**）：家具平面輪廓這類由大量直線段組成的 2D 表現，逐段呼叫太慢（一張沙發要 109 次）。改傳 `polylines`，一次呼叫、一個交易畫完。

| 參數 | 說明 |
|---|---|
| `polylines` | 折線陣列，每條 `{ pointsMm: [[x,y,z], ...], closed?: boolean }`。相鄰兩點成為一條直線符號線；`closed: true`（且 3 點以上）時補畫最後一點回到第一點 |
| `hostPlane` | 所有點都必須落在此平面上（容差 0.5 mm），否則整批拒絕並指出是哪一點 |
| `subcategory` | 套用到全部線段 |
| `line` / `arc` / `constraints` | 與 `polylines` **互斥**，同時提供會直接拒絕。批次模式只畫直線、不加約束 |

- 長度小於 max(0.5 mm, Revit 短曲線容差) 的線段會**略過**，回傳 `skipped` 數量、`skipThresholdMm` 與被略過線段的索引（最多列 50 筆）。
- 單次上限 **2000 段**（含 `closed` 的收尾段與被略過的段）；超過時直接拒絕，請拆成多次呼叫。
- 任何一段建立失敗即**整批復原**，錯誤訊息帶出 `polylines[i]` 第 `j` 段（皆由 0 起算）。
- 回傳 `totalCreated`、`skipped`、每條折線的 `ids`，以及所有線段的 `boundingBoxMm`（min / max）供自檢。
- 需要跟參數走的線（例如開門方向線）仍用單線模式加 `constraints`。

### 10.2 另存族群（Save As）

`rfa_save_as` 把作用中的族群文件存成 .rfa。

- `filePath` 必須是完整路徑，資料夾必須已存在（工具不建立資料夾）。
- 檔案已存在時預設拒絕；確定要覆蓋才傳 `overwrite: true`。**覆蓋前先向使用者確認**。
- 存檔後，作用中的族群文件就指向新檔；原本的 .rfa 不會被改動。

### 10.3 開新族群與開啟族群（New / Open）

`rfa_new_family` 以樣板建立新族群，`rfa_open_family` 開啟既有 .rfa；兩者完成後該族群就是作用中文件。

- `rfa_new_family`：`templatePath`（.rft 完整路徑）與 `templateName`（樣板檔名，在 Revit 的族群樣板資料夾內遞迴搜尋）擇一。樣板名稱隨 Revit 語言版本不同；找不到時錯誤訊息會列出可用名稱，照著選即可，不要憑印象猜。
- `savePath` 必填，規則同 `rfa_save_as`（完整路徑、資料夾需已存在、既有檔案要 `overwrite: true`）。新族群一定會先存檔，因為 Revit 無法把只存在記憶體中的文件設為作用中文件。
- `rfa_open_family`：檔案已在 Revit 開啟時只做切換，回傳 `wasAlreadyOpen: true`。
- 兩支工具都會切換 Revit 的作用中視窗。原本作用中的專案檔不會被關閉，但之後依賴作用中文件的工具會作用在族群檔上，要回專案需由使用者切換視窗。
- 若 Revit 拒絕切換文件，錯誤訊息會說明檔案是否已寫入磁碟；此時請使用者在 Revit 手動開啟該路徑。

### 10.4 載入專案（Load into Project）

`rfa_load_into_project` 把作用中的族群載入同一個 Revit 工作階段中已開啟的專案。

- **先存檔再載入**：專案看到的族群名稱就是族群文件的標題。從未存檔的族群會以「Family1」這類暫時名稱進入專案，所以先用 `rfa_save_as` 取好檔名。
- `targetProject`：只開一個專案時可省略；開了多個時必須指定（標題或完整路徑），工具不會替你挑。
- 專案內已有同名族群時一律重新載入。`overwriteParameterValues` 預設 false，保留專案中已調整的類型參數值；**設為 true 會覆蓋專案中的值，執行前先向使用者確認**。實測（2026-11-17）：保持 false 時，專案既有參數維持原值，族群新增的參數會帶進專案。
- 預設不切換視窗，族群編輯器仍是作用中文件，可以繼續修改後再載入一次。`activateProject: true` 會在載入後切到專案；切換失敗只會出現在 warnings，族群仍已載入。
- 載入後回傳專案內的族群 id 與各類型 id，後續放置實例請用這些 id，不要沿用族群檔內的 id。

### 10.5 旋轉（Revolution）

輪廓繞一條軸線旋轉，適合圓盤、把手、燈罩、瓶狀構件。

- `axis`：`{ start: [u, v], end: [u, v] }`，與輪廓使用**同一套草圖平面 2D 座標**（mm）。例：在 `plane: "XZ"` 上 `start [0,0]`、`end [0,1000]` 就是 Z 軸。
- **輪廓不可跨越軸線**，但可以貼在軸上（貼軸 = 中心沒有孔的實心旋轉體）。工具會在送進 Revit 前先檢查，錯誤訊息會指出是哪個迴圈、超出幾 mm。
- `startAngleDeg` / `endAngleDeg` 預設 0 / 360，跨度需介於 0.01° 與 360° 之間。
- `associate` 可綁 `startAngle`、`endAngle`（角度參數）、`material`、`visible`。
- 回傳 `boundingBoxMm`，用來比對形體是否落在預期位置。
- **部分旋轉的方向（Revit 2027 實測）**：對調軸線的 start / end **不會**反轉旋轉方向——繞 +Z 或 −Z 做 0→90°，形體都落在 +X/+Y 象限。要換到其他象限請改 `startAngleDeg` / `endAngleDeg`，並以回傳的 `boundingBoxMm` 確認落點；綁定 `endAngle` 後調參數，形體會跟著轉（實測 end angle 改為 180°）。

### 10.6 掃掠融合（Swept Blend）

沿一條路徑，從起點斷面漸變到終點斷面，適合變斷面構件（漸縮管、錐形桿、變斷面梁托）。

- 路徑只能是**單一曲線**：`path`（一段直線或一段三點圓弧，3D mm）或 `pathReferenceLineId`（一條參考線，形體會跟著參考線動）。多段路徑請拆成多個掃掠融合。
- `startProfile`、`endProfile` 各一個封閉迴圈，座標約定同掃掠斷面（[u, v] mm，Revit 會放到路徑端點並垂直於路徑）。
- `associate` 可綁 `material`、`visible`。
- **建立後務必核對回傳值**：`startProfileCurves` / `endProfileCurves` 是 Revit 實際放在兩端的斷面組成（例如「4 Line」「2 Arc」），`profilesSwapped` 表示工具是否對調重建過，`boundingBoxMm` 可確認哪一端較寬。
- **兩端判斷（Revit 2027 實測）**：工具用幾何位置判斷哪個斷面落在路徑起點；實測 Revit 讀回的斷面確實是模型座標，直線與圓弧路徑都沒有發生兩端對調。以 `pathReferenceLineId` 建立的形體會跟著參考線移動（flex 後 `boundingBoxMm` 實測跟隨）。若 warnings 仍出現「無法判斷兩端」，以 `boundingBoxMm` 為準人工確認；兩端相反時，把 `startProfile` 與 `endProfile` 對調重建。

### 10.7 材質（Material）

`rfa_create_material` 在族群檔內建立材質，讓形體的 `material` 與材質型別的族群參數有東西可以引用。

- 先用 `rfa_get_document_info` 的 `materials` 看族群檔內已有哪些，沒有才建。
- 每個材質可設 `color`（[r, g, b]，0–255，著色顏色）、`transparency`（0–100）、`materialClass`。
- `duplicateFrom`：複製族群檔內既有材質再套用上述設定。**複本與來源共用同一個外觀資產**（2026-11-17 Revit 2027 實測，材料瀏覽器顯示共用數量）：之後在 Revit 改複本的渲染外觀，來源材質也會跟著變。工具設定的著色顏色、透明度、材料類別則各自獨立。
- 同名材質預設跳過（名稱比對不分大小寫）；`updateExisting: true` 才會修改既有材質，**修改前先向使用者確認**。
- 這支工具只設定「圖形」頁籤的著色顏色與透明度，**不建立外觀資產（彩現貼圖）**。需要彩現外觀時，由使用者在 Revit 材質瀏覽器設定，或在專案端以綠建材／材質工具處理。
- 載入專案時，專案內若已有同名材質，Revit 會沿用專案的材質定義；族群檔內設定的顏色不一定會出現在專案中。

### 10.8 子類別與可見性（Subcategory / Visibility）

`rfa_set_form_visibility` 處理兩件事：形體屬於哪個子類別，以及形體在哪些詳細等級與視圖方向顯示。

- `subcategory`：族群類別底下的子類別名稱。不存在時預設自動建立；傳空字串則清除指派，回到族群類別本身。`elementIds` 可以是空陣列，只用來建立並設定子類別。
- `subcategoryStyle`：`lineColor`、`projectionLineWeight`、`cutLineWeight`（1–16）、`material`。**套用在既有子類別上會影響該子類別的所有元素**，回傳的 `styleApplied.modifiedExisting` 與 warnings 會標示。
- `visibility`：`coarse` / `medium` / `fine`（詳細等級）與 `planRcp` / `frontBack` / `leftRight` / `whenCutInPlanRcp`（視圖方向）。只給要改的欄位，其餘維持原值。
- 常見用法：細部形體設 `coarse: false`，讓粗略等級只顯示簡化量體；五金、把手放到獨立子類別，專案端才能用可見性／圖形單獨控制。
- 每個形體各自處理，一個失敗不影響其他；失敗原因列在 `errors`。讀回值與要求不同時會出現在 warnings（例如不可切割的類別設定 `whenCutInPlanRcp`）。
- 與「可見」參數的差別：`associate.visible` 是讓某個類型或實例**整個不產生**該形體；這裡設定的是形體存在、但在特定等級或視圖方向不畫出來。

### 10.9 巢狀族群（Nested Family）

`rfa_place_nested_family` 一次處理「載入 → 放置 → 關聯參數」。門五金、設備附件、家具配件都靠這個。

- 來源擇一：`familyPath`（載入一個 .rfa）或 `familyName`（族群檔內已載入的族群，可從 `rfa_get_document_info` 的 `nestedFamilies` 查）。
- `typeName` 省略時取名稱排序第一個類型；回傳的 `availableTypes` 列出全部類型。
- `instances`：每個給 `locationMm` 與可選的 `rotationDeg`（繞通過該點的垂直軸）。可以省略，只做載入或只補關聯。
- `associate`：`{ 巢狀參數名: 主族群參數名 }`。先找實例參數，再找類型參數；特殊鍵 `visible` 代表實例的「可見」。回傳的 `nestedParameters` 列出巢狀族群可關聯的參數名稱，**先看這份清單再填，不要猜參數名**。
- **型別與層級要對得上**：兩邊資料型別需相同；巢狀族群的**類型參數只能關聯到主族群的類型參數**，關聯到實例參數會被略過並出現在 warnings。
- 支援的放置型式：樓層式、工作平面式（非面式）、2D 視圖式。需要主體或面的型式（牆上、面上、線式、兩樓層式、自適應）會逐筆回報不支援，請使用者在 Revit 手動放置後，再用 `applyToExisting: true` 補上參數關聯。
- **已知限制**：實例放在固定座標，這支工具不會把它約束到參考平面。主族群撓曲時實例不會跟著移動，除非巢狀族群本身的尺寸由關聯參數驅動。位置需要跟著參數動的情況，目前要由使用者在 Revit 手動對齊鎖定。
- `reload: true` 會以檔案重新載入已存在的巢狀族群；`overwriteParameterValues: true` 會覆蓋其類型參數值，**執行前先向使用者確認**。

### 10.10 參數維護（Modify / Delete）

**修改**：`rfa_modify_parameter` 可改名、切換實例／類型、把一般參數換成共用參數。

- 內建參數與共用參數不能改名。
- 改名後檢查回傳的 `formulasNowReferencing`，確認引用它的公式已跟著更新。Revit 在公式中直接寫含空格的名稱，不加括號或引號（2026-11-17 實測：改名為 `T85 Base Width` 後，公式變成 `T85 Base Width * 2`，值照常計算）。- 同一個項目不能同時 `renameTo` 與 `replaceWithShared`（共用參數的名稱由定義決定）。

**刪除**：`rfa_delete_parameter` 是破壞性工具，流程固定為兩步。

```
1. dryRun: true（預設）   讀使用報告：被哪些公式引用、綁到哪些形體參數、掛在哪些尺寸標籤上
2. 向使用者確認後 dryRun: false   只刪沒有被使用的參數
```

- 仍被使用的參數會列在 `refused`。**不要為了讓刪除通過就直接加 `force`**：`force` 會連帶讓引用它的公式失效、尺寸標籤脫落、形體不再跟著動。要用 `force` 必須先讓使用者看過使用報告並明確同意。
- 一次刪多個參數時，只被「同一批其他參數」引用的參數會在後續輪次一併刪除，所以實際刪除的數量可能多於 dry run 顯示的 `wouldDelete`。
- 公式引用是用名稱比對判斷的。參數名稱若與函數或單位同名（`if`、`sin`、`pi`、`mm`），會被誤判為「仍在使用」；此時由使用者判斷。

### 10.11 MEP 接頭（Connector）

`rfa_create_connector` 在形體的**平面面**上建立接頭，讓設備、管件、器具族群在專案裡能接上管線。

- **先有面才有接頭**：接頭掛在形體的面上，位置是該面的預設位置（預期為面中心）。要讓接頭在指定位置，就先建一個端面剛好在那裡的形體（常見作法是一小段代表接管的圓柱擠出）。
- 選面：`faceNormal` 是該面朝外的方向；同方向有多個面時加 `facePointMm`。沒有給 `facePointMm` 時取最外側的面，並在 warnings 列出所有候選。找不到面時，錯誤訊息會列出形體實際有的平面面。
- `domain`：`pipe` / `duct` / `electrical` / `conduit` / `cableTray`。`systemType` 填 Revit 列舉名稱（例如 `SupplyHydronic`、`SupplyAir`、`ReturnAir`），填錯時錯誤訊息會列出可用名稱。省略時管與風管用 `Global`、電力用 `PowerBalanced`。
- 尺寸：圓形給 `diameterMm`；矩形／橢圓風管與電纜架給 `widthMm` + `heightMm`。
- `associate`：`diameter` / `radius` / `width` / `height` → 族群參數。接頭若只有半徑參數，工具不會自動把直徑參數綁上去；warnings 會提示另建一個公式為「直徑 / 2」的參數來綁 `radius`。
- 族群類別不接受某種接頭時（例如家具族群加風管接頭），該筆會列在 `errors` 並附上族群類別名稱。機電族群請從機械設備、衛工裝置、管配件等類別的樣板開始。
- 流量、壓降、電氣負載等**工程參數不在這支工具的範圍**；這些數值的來源與方法依 `domain/mep-space-demand-matrix.md` 等對應的 domain 文件，不要憑印象填。
- 建立後用 `rfa_get_document_info` 的 `connectors` 核對位置、方向與尺寸。

### 10.12 匯入 CAD 幾何（Import CAD）

> 2026-11-18 新增；R22–R27 皆可編譯。**3DM 匯入已在 Revit 2027 實機驗證**（見本節末）；SAT／DWG／DXF 路徑尚未實測。

`rfa_import_cad` 用 `Document.Import` 把 `.sat`／`.3dm`／`.dwg`／`.dxf` 匯入作用中的族群檔，成為族群內的**匯入幾何**（ImportInstance）。典型用途：Rhino 建好的家具外形（例如沙發）匯出成 SAT，放進「Metric Furniture」族群。

- **結果是非參數化的**：匯入幾何不會跟著族群參數變形，也不能用 `rfa_align_to_reference_plane` 鎖到參考平面。需要撓曲的部分仍要用 `rfa_create_*` 建形體；匯入幾何只適合固定外形。
- **SAT 必須是 Brep**：Rhino 的網格（Mesh）**無法匯出成 SAT**。網格要先轉成 Brep（多重曲面）才能匯出，而且**轉換前要先減面**：由網格轉來的 Brep 每個網格面都會變成一個 Brep 面，SAT 檔約每面 2.4 KB，面數一多檔案與族群都會很重。
- **明確指定單位**：`units` 預設 `auto`（交給 Revit 判斷），但 SAT／3DM 的單位判斷不一定可靠。Rhino 以 cm 建模就給 `centimeter`，以 mm 建模就給 `millimeter`。匯入後核對回傳的 `sizeMm` 是否等於預期尺寸，差 10 倍或 25.4 倍就是單位錯。
- **原點與方向**：`placement: "origin"`（預設）讓檔案原點對到族群原點。建議在 Rhino 端就把原點放在物件**底部中心**、正面朝 **-Y**，匯入後才會落在族群的參考平面交點上、正面朝向與 Revit 家具族群慣例一致。`center` 會把幾何中心放到族群原點，底部不一定落在 Z=0。
- **視圖**：預設匯入非透視的 3D 視圖（沒有時改用樓板平面）；`thisViewOnly` 預設 `false`，3D 幾何必須保持 `false` 才會成為族群的 3D 形體（3D 視圖傳 `true` 會被拒絕）。2D 的 DWG／DXF 只要出現在某個平面或立面時，才用 `viewName` + `thisViewOnly: true`。
- **回傳核對**：`id`、`boundingBoxMm`、`sizeMm`、`unitsUsed`，以及 `geometry`（`solidCount`、`faceCount`、`meshCount`、`curveCount`、`solidVolumeM3`）。SAT 匯入後 `solidCount` 為 0 而只有曲線或網格，表示來源不是封閉實體，請回 Rhino 檢查。
- 匯入幾何的子類別與可見性不在這支工具的範圍；`rfa_set_form_visibility` 只處理擠出、融合等形體，匯入幾何請由使用者在 Revit 中處理。

**Revit 2027 實測（2026-11-18，3DM 路徑）**：

- **3DM 可直接帶網格**：Rhino 的 Mesh 寫進 .3dm（`File3dm`，單位設 mm）後以 `units: "millimeter"` 匯入，回傳 `meshCount` 對得上、`sizeMm` 與 Rhino 尺寸一致。家具、燈具這類網格模型走 3DM 即可，**不必轉 Brep 再出 SAT**（實測椅子約 3 萬網格面可匯入）。
- **樣板原點不一定在 (0,0,0)**，匯入前先用 `rfa_get_document_info` 看參考平面：
  - `Metric Casework.rft`：背板 `Back` 在 Y=0、`Front` 在 Y=-600，插入點的左右中心 `Center (Left/Right)` 在 **X=44.7**。幾何以 X=0 為中心時，放到專案後會偏 44.7 mm。
  - `Metric Lighting Fixture ceiling based.rft`：主體天花面對應族群內的 `Ceiling` 平面 **Z=4000**，不是 Z=0。吊燈幾何要以 Z=4000 為頂往下建；以 Z=0 為頂匯入時，放到天花板上後整盞燈會落到樓板下方 4000 mm。`Light Source Elevation` 在 Z=3750（天花下 250 mm），長吊燈的光源位置需另外處理。
  - `Metric Furniture.rft`、`Metric Specialty Equipment.rft`：中心平面皆在 0，以底部中心為原點即可。
- 放到專案後，用 `get_element_geometry`（boundingbox）與來源尺寸比對；燈具族群的 bbox 會包含光源符號，頂端可能高於天花面。

---


### 10.13 修改既有族群：檢視 → 刪除 → 重建

族群文件沒有可用的草圖編輯 API（見第 7 節），所以「修改既有形體」的實際作法是刪掉重建。固定流程：

```
1. rfa_get_document_info          既有形體、參考平面、參數
2. rfa_list_constraints           哪些尺寸掛了哪些參數、哪些面被鎖在哪個平面
3. get_element_geometry           記下要重建的形體幾何
4. rfa_delete_elements dryRun     看 Revit 會連帶刪掉什麼
5. 向使用者確認後 dryRun: false   實際刪除
6. rfa_create_* → align → dimension   重建並把步驟 2 記下的約束接回去
7. rfa_set_family_type            撓曲測試
```

- `rfa_delete_elements` 的 dry run 是在交易中真的刪一次再復原，所以 `collateral` 是 Revit 的實際答案，不是推測。
- 刪除形體時，它自己的草圖、草圖平面與鎖定對齊會一起消失，這是預期的連帶，不需要 `force`。
- 連帶刪除若包含**有標籤的尺寸、未指定的形體、參考平面、參考線、接頭或巢狀實例**，整批會被拒絕並回傳 `requiresForce: true`。這通常表示刪的是骨架（參考平面／參考線）而不是形體——**先把報告給使用者看，同意後才用 `force`**。
- 視圖、樓層、材質、類型，以及定義原點的參考平面，無論是否 `force` 都不會刪。
- 刪除參數請用 `rfa_delete_parameter`（10.10），不是這支。
- `rfa_list_constraints` 預設**不列出** Revit 的自動草圖尺寸（`kind: "implicit"`，只計入 `implicitHiddenCount`）：它們沒有標籤、由求解器自動建立並在再生時換新 id，不是使用者建立的約束，重建時不必接回。要追查「為什麼未約束的端點會動」時才用 `includeImplicit: true` 列出。

---
