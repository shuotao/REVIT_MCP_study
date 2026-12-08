---
name: stair-annotation-replication
description: "樓梯剖面標註複製 SOP：讀出一張已標註的樓梯剖面其尺寸標註量的是哪些參考，再到另一張視圖／另一層重建同樣的尺寸標註與踏板編號，支援樓梯在連結模型的情況。當使用者提到樓梯剖面標註、樓梯尺寸標註、踏板編號、梯跑、連結模型樓梯、依參考建尺寸、get_view_dimension_references、get_linked_stairs、get_element_faces_in_view、create_dimensions_from_references、create_stair_tread_numbers 時觸發。"
metadata:
  version: "0.5"
  updated: "2026-12-09"
  created: "2026-12-08"
  contributors:
    - "@jw1210（原始實作，fork 收編）"
  references:
    - "MCP/Core/Commands/CommandExecutor.StairAnnotations.cs"
    - "MCP-Server/src/tools/stair-annotation-tools.ts"
  related:
    - sheet-viewport-management.md
    - stair-compliance-check.md
    - stair-hidden-line-workflow.md
    - element-query-workflow.md
  referenced_by: []
  tags: [樓梯, stair, 剖面, 尺寸標註, dimension, 踏板編號, tread number, 梯跑, 連結模型, link, 參考, stable reference]
---

# 樓梯剖面標註複製（Stair Annotation Replication）

把一張「已經標好的」樓梯剖面（例如 2F）上的尺寸標註與踏板編號，照樣重建到另一張剖面（例如 3F）。難點是：尺寸標註黏在**樓梯的面**上，樓梯又常在**連結模型**裡，所以標註不能直接複製——複製過去量到的還是原本那座樓梯（依據：`StairAnnotations.cs:20–24` 註解）。本流程分成「讀原標註 → 找新樓梯與它的面 → 用指定的參考重建」。

> **驗證狀態**：本組工具由貢獻者 @jw1210 的 fork 收編；作者在自己的模型上測試過，維護者已於 2026-12-09 在 Revit 2025 以單一範例模型實測讀取、依參考建立標註（含軸線）與踏階編號，紀錄見文末；連結模型中的樓梯、樓層（Level）參考與其他 Revit 版本未測。首次使用仍請在測試模型（不存檔）上先做一張。下文凡是「實測」兩字，指的是**程式碼註解或工具說明引用作者的實測**，不是維護者的實測。

---

## 1. 適用情境

- 一座樓梯的剖面（或立面）已有尺寸標註與踏板編號，要在另一層或另一張視圖照做。
- 樓梯在主模型或在**已載入**的連結模型都可以。
- 不適用：沒有現成標註可參考、只想從零設計標註規則（本流程是「照另一張的做法重做」）；非 Revit 原生樓梯（`get_linked_stairs` 列的是 Revit 原生樓梯 `Stairs`，`StairAnnotations.cs:471–472`）。

## 2. 座標系與單位（五支工具共用）

- **視圖座標**，單位 mm：`u = 點 · 視圖 RightDirection`、`v = 點 · 視圖 UpDirection`、`w = 點 · 視圖 ViewDirection`，從**世界原點**量起，四捨五入到 0.1 mm（`StairAnnotations.cs:31–68`、座標慣例註解 `:26–27`）。
- 程式註解說明：同一條剖切線的兩張剖面，u／v 可以直接比；剖面的 `v` 就是高程（`:26–27`）。這是程式註解的說法，對非鉛直剖面是否成立**待查證**。
- 建立標註時，`line` 與 `textPositions` 的 u／v 以同一公式轉回 3D 點，w 取視圖平面（`AnnViewFrame.FromUV`，`:51–52`）。

## 3. 五支工具各回傳什麼

### 3.1 `get_view_dimension_references`（只讀）

輸入 `viewId`，另有分頁參數：`limit`（預設 20，0＝不限，負數報錯）、`offset`（預設 0）、`dimensionIds`（只取指定標註）、`summaryOnly`（true＝每個標註只回 id、類型名、`segmentCount`、`totalValueMm`、`referenceCount`、`referencedElements`〔元件 id／類別／是否連結〕，不含幾何與 stable，編號系統省略參數清單）。回應一律有 `dimensionCount`（總數）、`returnedCount`、`offset`、`truncated`，被截斷時有 `nextOffset`。**行為變更**：舊版一次回全部（93 個標註約 28 萬字元會被客戶端截斷），現在預設只回前 20 個；**先用 `summaryOnly:true` 看全貌，再用 `dimensionIds` 或翻頁（`offset=nextOffset`）取需要的完整內容**。完整模式每個標註的內容未刪減。回傳：
- `frame`（right／up 向量與 `viewPlaneWMm`）、`crop`（裁剪框在 u/v/w 的範圍；裁剪未啟用為 null）。
- `dimensions`：視圖中屬於該視圖的每個尺寸標註——id、標註類型、`shape`、標註線 `line`（`origin`；`direction`〔舊欄位 `u/v/w` 加上視圖平面單位向量 `du/dv`〕；`orientation`＝`alongU`／`alongV`／`oblique`；`positionAxis`＝沿 U 的線為 `v`、沿 V 的線為 `u`、斜向為 null；`positionMm`＝線的位置座標，**只有垂直於線方向的座標有意義**，沿線方向的座標任意；`summaryOnly` 模式也回 `line`）、`segments`（各段 `value` mm、`valueString`、`origin`、`textPosition`、`leaderEnd`、覆寫文字、前後綴）、`references`。
- 每個 `reference`：`stable`（參考字串）、`linked`、`linkInstanceId`、`elementId`、`category`、`className`、`name`、`typeName`、`levelName`、`stairsId`（所屬樓梯）、`refType`、`geometry`（`kind` 為 Level／Grid／PlanarFace／Face／Edge／Curve／ReferencePlane；PlanarFace 含 `axis`（U／V／W／other）、`normal`、`u` 或 `v`、`posAlongDim`、`extent`）。
- `numberSystems`：視圖中的踏板／豎板編號——id、類型、掛在哪個梯跑（`numberedElementId`、`linkInstanceId`、`runRisers`）、參考位置 `referenceOption`（Center／Left／Right／LeftQuarter／RightQuarter，靠比對梯跑五種參考推得，比不到則為 null：`:363–388`）、顯示規則、對齊、方向、偏移，以及全部參數（名稱、型別、唯讀、值）。

**`stable` 是什麼**：Revit 的 `Reference.ConvertToStableRepresentation(doc)` 字串（`:223`），字串內含被參考元件的識別資訊。它指向**那個特定元件的那個面**——不是「樓梯的第三個踏面」這種語意。連結模型的參考會轉成以主模型為基準的字串（`CreateLinkReference(li)`，`:586`）。

### 3.2 `get_linked_stairs`（只讀）

輸入 `viewId`（選填）、`linkInstanceId`（選填）、`stairIds`（只取指定樓梯）、`includePaths`（預設 false，梯跑 `path` 起訖點只在要求時回）、`limit`（預設 20，0＝不限）、`offset`。回應一律有真實總數 `count`、`returnedCount`、`truncated`，被截斷時有 `nextOffset`——**行為變更**：舊版一次回全部（26 座約 65 KB），現在預設前 20 座，請照 `nextOffset` 翻頁或用 `stairIds` 取特定樓梯。回傳：
- 每座樓梯：所屬連結（`linkInstanceId`、`linkName`；主模型為 null）、id、類型名、底／頂樓層、底／頂高程 mm、級數、級高、級深（mm）、`multistoryStairsId`、`runs`（id、級數 `risers`／`treads`、起訖高程、是否以豎板起迄、`widthMm`、`path` 起訖點）、`landings`（id、高程、`thicknessMm`）。
- **有 `viewId`**：位置以視圖座標給 `box`（樓梯）與各梯跑／平台的 `box`、`path`；且若視圖**裁剪框啟用**，只列與裁剪範圍在 u/v 上重疊（容許 1 mm）的樓梯（`:447、:476`）。裁剪框未啟用則不篩選。
- **沒有 `viewId`**：沒有視圖座標，`box`、`path` 為 null，**只有 `worldBox`**（世界座標 mm，取整數）（`:465、:537–541`）。
- 不給 `linkInstanceId`＝主模型＋所有已載入的連結（未載入的連結被略過）；給了但找不到→錯誤「找不到指定的連結實例」；找到但**尚未載入**→錯誤「指定的連結實例尚未載入…請先在 Revit 載入該連結」（`:458–463`）。

### 3.3 `get_element_faces_in_view`（只讀）

輸入 `viewId`、`elementId`（連結模型時填連結模型裡的 ID）、`linkInstanceId`（選填）、`axis`（U／V／other，選填）、`withinCrop`（預設 true）、`includeEdges`（預設 false），以及回應大小控制 `limit`（預設 50，0＝不限，負數報錯）、`offset`（預設 0）、`summaryOnly`（true＝只回 `countsByAxis` 與 `diagnostics`，不含逐面內容）。**行為變更（2026-12-09）**：舊版一次回全部面（單座樓梯 55–84 KB），現預設只回前 50 個；一律回 `faceCount`（真實總數）、`returnedCount`、`truncated`，被截斷時有 `nextOffset`。Grid／Level 的 datum 以元件參考 `new Reference(元件)` 的 `stable` 為主、另附 `curveStable`／`planeStable`。回傳（`:561–690`）：
- 元件在視圖裡「看起來是一條線」的**平面**（`PlanarFace` 且法向與視線方向近乎垂直，`|n·視線| ≤ 0.01`，`:624`）：`axis`（U＝法向沿視圖左右、在圖上是直立線；V＝法向沿上下、在圖上是水平線）、`pos`（mm）、`normal`、`extent`、`areaM2`、`stable`；依 axis、pos 排序。
- 沒有 Reference 的面不列，數量記在 `skippedNoReference`（`:629`）。
- `diagnostics`：`geometryObjects`、`solidsFound`、`emptySolids`、`geometryInstances`、`facesExamined`、`skippedNonPlanar`、`skippedByOrientation`、`skippedByAxisFilter`、`skippedOutsideCrop`、`skippedNoReference`、`cropApplied`——結果為 0 個面時據此判斷原因。
- **梯跑／平台單獨查常回 0 面**（實測：梯跑 id 0 面，所屬樓梯元件 181 面；單從程式碼無法確定原因，需 live Revit 才能釐清）。此時回應有繁中 `hint`，內含所屬樓梯 id（`stairsId`），請改對樓梯元件呼叫本工具。
- `includeEdges:true` 才另外列「沿視線方向、在剖面上看成一點的邊」（`:649`）。
- 元件是 **Level** 或 **Grid** 時直接回傳它本身的參考（`datum`，含 `stable`），不列面（`:590–606`）。
- 幾何取得：主模型元件以該視圖取幾何（`Options.View = view`）；連結模型元件改用視圖的細節層級（`Undefined` 時用 Fine）（`:608–610`）。只走訪實體（Solid）與其內嵌的 GeometryInstance（`:659–673`）。

### 3.4 `create_dimensions_from_references`（修改模型）

輸入 `viewId`、`dimensions[]`；每項 `references`（≥2 個 stable，依標註方向排序）、`line`（四種寫法擇一：`u1,v1,u2,v2` 舊式兩點；`origin{u,v}`＋`direction{du,dv}`；`through{u,v}` 單點；`positionAxis`＋`positionMm`）、`typeId`（選填）、`textPositions`（選填，每段 `{u,v}` 或 null）。行為（`:696–818`）：
- **整批包成一個復原步驟**（TransactionGroup `Assimilate`）；每個標註最多兩個 Transaction（建立，`:742`；若有 `textPositions` 再一個調整文字，`:766`）；某一項失敗只影響該項（`success:false`＋`error`），其他照常。
- `references` 少於 2 個、缺 `line`、`textPositions` 非 null 項目缺 u 或 v → 在**建立前**就失敗（`:714–735`）。
- `typeId` 找不到對應的標註類型時**不報錯**，改用預設類型（`:738–739`）。
- Revit 回傳空值或標註建立後被刪除→該項失敗（「參考可能不平行或不在此視圖」「參考無效」，`:746、:749`）。
- 回傳每項：`id`、`valuesMm`（量到的數值）、`visibleInView`、`createdLine`（實際建出的標註線起訖，視圖座標 mm）、`lineOffsetMm`（建出的線與要求 `line` 的垂直距離）、`textWarnings`。
- `visibleInView` 為 true 須同時滿足：標註在該視圖的元素集合內、且標註線與視圖**啟用中的裁剪範圍**在 u/v 上重疊（容許 1 mm；裁剪未啟用則不檢查）。落在裁剪範圍外時為 false 並附警告。`lineOffsetMm` > 1 mm 也會附警告。
- **標註線的方向由參考推得，呼叫端只需給位置**：標註線必須垂直於被標註的參考面（面＝法向投影到視圖平面；Grid／邊／參考平面＝垂直於它在視圖中的方向；Level＝垂直方向；端視成一點的參考沒有方向，兩個都是點時取兩點連線）。呼叫端給了方向、但與推得方向差 > 1° 時，工具自動改用推得方向並在 `textWarnings` 警告（「標註線方向必須垂直於被標註的參考面；收到的方向為 …，應為 …」）。`positionAxis`＋`positionMm`：沿 U 的線用 `v`、沿 V 的線用 `u`；軸不符或線為斜向時直接報錯。
- **移動或重建標註線時，改 `positionMm`（`positionAxis` 指定的那個座標）**；沿線方向的座標沒有意義（`get_view_dimension_references` 回的 `line.origin` 在線上的位置是任意的）。
- 讀回：`createdLine`（與 `get_view_dimension_references` 的 `line` 同一形狀）、`lineOffsetMm`（建出的線與採用的線的垂直距離）；讀不到或無法比較時這兩欄是原因字串而非 null。`requestedLine` 為實際採用的線；`datumReferenceSource` 為基準（Grid／Level）參考的取得方式（`stable`／`gridCurve`／`viewSpecificCurve`，無基準為 null）。
- `references` 解析：每個字串各自還原，失敗時錯誤訊息指出是 `references[i]` 與原因。`NewDimension` 被 Revit 拒絕（例如 "Invalid number of references."）時，錯誤訊息附逐項診斷（元件 id、類別、是否連結、是否 Grid／Level）；若其中有 Grid／Level，會改用 `Grid.Curve.Reference`／`Level.GetPlaneReference()` 重試一次。
- 為何先前 `createdLine`／`lineOffsetMm` 為 null：`dim.Curve` 是**無界**線，對無界線呼叫 `GetEndPoint` 會丟例外，被 try/catch 吞掉；現改讀 `Origin`／`Direction`。
- 座標轉換：`FromUV` 與讀取端 `U()`／`V()` 在視圖座標系（右、上、視線三軸正交）下互為反運算；因此「要求的 u/v」與「讀回的線」若相差很遠，不是座標轉換重複套用造成，而是 Revit 對標註線的處理（見 §8）。

### 3.5 `create_stair_tread_numbers`（修改模型）

輸入 `viewId`、`items[]`；每項 `runId`（梯跑；連結模型時填連結模型裡的 ID）、`linkInstanceId`、`referenceOption`（預設 Center）、`copyFromNumberSystemId`、`parameterOverrides`。行為（`:824–957`）：
- 以梯跑所屬樓梯的**底部樓層**作為編號的放置樓層（`:857–859`）。優先用「參考選項＋樓層」建立；失敗則改用梯跑參考建立，並在 `createdWith` 揭露原因（`:867–878`）。
- `copyFromNumberSystemId`：照某個既有編號複製類型、顯示規則、對齊、方向、偏移與可寫參數（跳過 ElementId 型與無儲存型別的參數）（`:883–908`）。`parameterOverrides` 覆寫個別參數（名稱用 3.1 列出的名稱）；找不到參數、型別不支援會進 `paramWarnings`，不中斷（`:910–931`）。
- 每項各自成敗，整批一個復原步驟；回傳 `id`、`risers`、`referenceOption`、`createdWith`、`paramWarnings`。
- 此工具**沒有** `textWarnings`／`visibleInView`；請建完後用 3.1 讀回確認。

## 4. 風險：複製來的 stable 仍指向來源樓梯

從來源視圖讀到的 `stable` 字串指向**來源那座樓梯的那個面**（見 3.1）。若直接把它用在目標視圖的 `create_dimensions_from_references`，量到的仍是來源樓梯（依 `stable` 的語意推論；程式註解 `:21–22` 說的是直接複製標註會量到原樓梯）。是否會被 Revit 拒絕（例如「不在此視圖」）取決於 Revit 的行為，**待查證**；不論拒不拒絕，都不是我們要的結果。

**所以必須在目標視圖重新取得參考**，作法見第 5 節 Step 3–4。

## 5. 步驟

**Step 0：錨定狀態。** 先 `get_active_view`（必要時 `get_all_views`）確認來源視圖與目標視圖的 ID。不要沿用上一輪的視圖 ID。

**Step 1：讀來源標註。** 先 `get_view_dimension_references(來源 viewId, summaryOnly:true)` 看全貌（標註很多時預設只回前 20 個，依 `truncated`／`nextOffset` 翻頁），再對需要的標註用 `dimensionIds`（或 `limit`／`offset`）取完整參考。整理成表：每個標註 → 它參考的元件（`category`／`className`／`stairsId`／`levelName`）、參考的面（`geometry.axis` 與 `geometry.u`（axis=U 時）或 `geometry.v`（axis=V 時））、標註線位置、各段數值與文字位置；以及每個踏板編號（`numberedElementId`、`referenceOption`、參數）。把「這個標註在量什麼」用語意描述（例如「某梯跑起點到平台面的水平距離」），而不是只記 ID。

**Step 2：找目標樓梯。** `get_linked_stairs(目標 viewId[, linkInstanceId])`（預設只回前 20 座且不含梯跑路徑；`truncated` 為 true 時用 `nextOffset` 翻頁，要路徑才加 `includePaths:true`）。依樓層、級數、位置挑出目標樓梯，記下它的 `linkInstanceId`、梯跑 `runs[].id`、平台 `landings[].id`。若樓梯在連結模型且回報「尚未載入」，請使用者先載入連結，不要繞過。

**Step 3：取目標元件的面。** 對每個來源標註所參考的元件，找到目標樓梯上的對應元件（梯跑↔梯跑、平台↔平台、樓板、牆、柱…），呼叫 `get_element_faces_in_view(目標 viewId, elementId, linkInstanceId)`，把來源參考的 `geometry.u/v` 與目標面的 `pos` 比對（同一 axis；相對來源的偏移，通常樓層高差會造成 v 位移），挑出對應的面，取其 `stable`。
- **非樓梯元件的 ID**（樓板、牆、梁、柱）：五支工具只列舉樓梯、梯跑與平台（`get_linked_stairs`，只收 `OST_Stairs`，`:471`），不會列出這些元件。連結模型用 `query_linked_elements`（`linkInstanceId`＋`category`，品類名稱如 Walls、StructuralFraming）；主模型用 `query_elements_with_filter`（`category` 為內部名稱，可加 `viewId`；欄位名稱需先用 `get_category_fields`），或請使用者在目標視圖點選後用 `get_selected_elements`（無參數）。來源參考的 `category`／`levelName` 用來決定查哪一類、哪一層。
- 量**樓層高度**時：工具說明引用作者的實測——參考 Level 的標註在剖面裡建得出來也量得到數值，但**不會顯示**。改用該高程上看得見的實體面（梁頂、牆頂、樓板面）（`stair-annotation-tools.ts` 工具說明；`StairAnnotations.cs:754–755` 註解）。

**Step 4：第一次確認（建立前）。** 把「來源標註 → 目標 stable、`line`（u/v）、預期數值」整理成清單給使用者看，**逐項確認後才建立**。預期數值應與來源 `segments[].value` 比較：不同層的級高、平台高度可能本來就不同，差異要標出來讓使用者判斷，而不是自行改數字。

**Step 5：建立尺寸標註。** `create_dimensions_from_references`；先建 1–2 個，檢查再續。每項檢查：`success`、`valuesMm` 是否與預期相符、`visibleInView` 是否為 true、`textWarnings` 是否有內容（見第 6 節）。

**Step 6：建立踏板編號。** `create_stair_tread_numbers`，`copyFromNumberSystemId` 填來源視圖的編號 id（來自 Step 1），`referenceOption` 與來源一致；起始編號等參數用 `parameterOverrides`。檢查 `paramWarnings`、`createdWith`。

**Step 7：第二次確認（建立後）。** 對目標視圖再呼叫 `get_view_dimension_references`，與 Step 4 清單逐項對照（參考的元件是否為**目標**樓梯、`stairsId` 是否正確、數值是否合理）。請使用者目視確認標註的版面。

## 6. 失敗模式（程式現在會回報的）

| 現象 | 來源 | 處理 |
|---|---|---|
| `visibleInView:false`，且 `textWarnings` 出現「標註建立了但在這張視圖上不顯示（常見原因：參考了 Level）…」 | `StairAnnotations.cs:756–760` | 項目仍回 `success:true`。刪除該標註，改用實體面重建（Step 3） |
| `textWarnings`：「標註已建立（id …），但調整文字位置失敗：…」 | `:787–790` | 標註已存在；只需調整文字位置，不要重建（會產生重複） |
| `textWarnings`：「第 N 段文字位置不能調整」「文字位置不能調整」 | `:776、:782` | 該段文字位置 Revit 不允許調整，接受預設位置或改標註方式 |
| 該項 `success:false`，`error` 為「references 至少要 2 個」「缺少 line」「textPositions[k] 必須是 {u, v} … 或 null」 | `:714–734` | 補正輸入；此類錯誤發生在建立前，不會留下標註 |
| `success:false`：「Revit 沒有建立標註（參考可能不平行或不在此視圖）」「標註建立後被 Revit 刪除（參考無效）」 | `:746、:749` | 檢查參考是否為同一方向的面、是否屬於目標視圖可見的元件 |
| `get_linked_stairs`／`get_element_faces_in_view` 錯誤：「找不到指定的連結實例」「指定的連結實例尚未載入」「連結模型沒有載入」 | `:459、:463、:578` | 確認 `linkInstanceId`，請使用者在 Revit 載入連結 |
| `get_element_faces_in_view`／`create_stair_tread_numbers` 錯誤：「找不到連結實體 ID」 | `:577、:842` | 確認 `linkInstanceId` 是連結實體（RevitLinkInstance）的 ID，而非連結模型內元件的 ID |
| `create_stair_tread_numbers` 對未載入的連結**不報**「未載入」，而是改在主模型找 `runId`（`li?.GetLinkDocument() ?? doc`，`:843`），通常回「找不到梯跑 ID」 | `:843–845` | 先用 `get_linked_stairs` 確認連結已載入 |
| `get_element_faces_in_view` 回傳面數為 0 或 `skippedNoReference` > 0 | `:629、:684–688` | 試 `withinCrop:false`、`axis` 不篩選；有些面沒有可用的 Reference，無法標註 |
| 踏板編號 `createdWith` 顯示 `reference（option+level 失敗：…）` | `:877` | 已用備援方式建立；請確認結果位置正確 |

## 7. 兩步確認（原則）

1. **建立前**：Step 4 的對照清單，使用者逐項點頭。
2. **建立後**：Step 7 的回讀比對與目視確認。

這兩步不可省略：本流程的主要風險是「看起來建成功、其實量到了錯的樓梯」，工具只會回報建成與否與數值，**不會**替你判斷量的是不是對的元件。

## 8. 驗證狀態與待辦

- 作者（@jw1210）在自己的模型上測試過。
- 2026-12-09，Revit 2025，範例模型（第三輪實測）：含軸線的參考現在可以建立標註，四個案例皆成功且 `datumReferenceSource` 都是 `elementReference`——牆面對軸線（53112.8 mm，與原標註相同）、五個參考含一條軸線（4 段、總值 53112.8 mm，`createdReferenceCount` 5，無【參考遺失】）、以 `get_element_faces_in_view` 的 `datum.stable` 取得的軸線參考、兩條平行軸線之間（8839.2 mm，與 `get_all_grids` 座標算出的間距相同）；要求的 `positionMm` 與實際位置偏移皆為 0。樓層（Level）參考與連結模型中的軸線未測。
- 2026-12-09，Revit 2025，範例模型（第二輪實測）：參考互相平行的面時，重建的標註落在要求的 `positionMm`（偏移 0），給錯的方向被自動修正並有警告；`createdLine`／`lineOffsetMm`／`visibleInView` 皆有值且與事實一致。先前回報的「32 m 誤差」來自測試用的來源標註本身（兩個參考不平行），不是座標轉換錯誤；**參考不平行的標註，線的位置由 Revit 決定，無法預測**。基準（Grid）參考在該版本失敗：兩個參考（牆面＋Grid）被 Revit 拒絕（"Invalid number of references."），五個參考含同一 Grid 時標註建出但**默默少了 Grid 那個參考**（4 段變 3 段）。已改為優先用元件參考 `new Reference(grid／level)`、保留其他取得方式為備援，並在參考數少於要求時回「參考遺失」警告（`requestedReferenceCount`／`createdReferenceCount`）；`get_element_faces_in_view` 的 Grid／Level datum 現在 `stable` 為元件參考（給本工具用）、另附 `curveStable`／`planeStable`。以上修正尚未在 live Revit 重測。
- 2026-12-09，Revit 2025，範例模型：重建的標註兩次量到的數值都正確（13522.8 mm、346.1 mm），但先前的介面只回標註線的 origin，沒有方向與位置座標軸，無法分辨該改 u 還是 v（改沿線方向的座標不會移動線）；`createdLine`／`lineOffsetMm` 當時為 null，`visibleInView` 對落在裁剪範圍外約 28 m 的標註仍為 true；牆面到軸線（Grid）的標註當時仍失敗（Revit 回 "Invalid number of references."，兩個參考型態皆為 REFERENCE_TYPE_SURFACE）。以上為本節後述程式修正（方向由參考推得、位置座標軸、`createdLine` 改讀 Origin／Direction、以標註自身幾何判斷裁剪、基準參考多路徑重試）前的狀態，修正尚未在 live Revit 重測。
- 2026-12-09，Revit 2025，Autodesk 範例模型的實機測試：`create_stair_tread_numbers` 為一個梯跑建出編號；`create_dimensions_from_references` 重現了量到的數值，但**標註線位置錯置**（要求的線與建出的線相差約 32 m、落在裁剪範圍外，`visibleInView` 卻回 true）；以「牆面到命名軸線」的兩個原始 `stable` 重建時 Revit 回 "Invalid number of references."。
- 對上述兩點的程式修正（尚未在 live Revit 重測）：`visibleInView` 改為納入裁剪範圍檢查並附警告；回傳 `createdLine`／`lineOffsetMm` 讓位置偏差可見；參考解析失敗與 Revit 拒絕時回具體診斷，Grid／Level 以原生參考重試。位置偏差的**根因未能單靠程式碼確定**：座標轉換本身是正確的反運算，且讀回端用的是標註線（有界線）的起點，標註線沿量測方向的範圍由參考決定、不由要求的線決定；需 live Revit 對照 `createdLine` 與參考實際位置才能釐清。
- 待查證：非鉛直剖面時 `v` 是否仍等於高程；將來源 `stable` 直接用於目標視圖時 Revit 的實際反應；多層樓梯（`multistoryStairsId`）情境下的行為。
- 待有實機環境時，以一座測試樓梯走完 Step 0–7，再提升本文版本號。

## 9. 來源與致謝

- @jw1210（原始實作，fork 收編）。
- 相關：圖紙與視埠的建立與標題位置見 `domain/sheet-viewport-management.md` 的「新建圖紙並放視圖」一節。
