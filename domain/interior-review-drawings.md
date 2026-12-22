---
name: interior-review-drawings
description: "室內裝修審查圖說（室裝審查）自動化 SOP：Room 牆心邊界面積分割與面積計算圖、天花材料數量計算、步行距離／重複步距檢討、防火區劃面積檢討文字、Project Information 基本資料寫入。當使用者提到室裝審查、室內裝修許可、面積計算圖、申請面積、天花材料數量、步行距離、重複步距、防火區劃檢討、基本資料／起造人時觸發。"
metadata:
  version: "1.0"
  updated: "2026-12-15"
  created: "2026-12-09"
  references:
    - "建築技術規則建築設計施工編 §79（防火區劃 1500㎡）"
    - "建築技術規則建築設計施工編 §93（步行距離、重複步行距離）"
    - "建築物室內裝修管理辦法（審查圖說）"
  related:
    - room-boundary.md
    - floor-area-review.md
    - fire-rating-check.md
    - corridor-analysis-protocol.md
  referenced_by: []
  tools: [create_interior_area_plan, get_view_wall_centerline_faces, get_room_area_decomposition, get_ceiling_boundaries, create_ceiling_quantity_review, create_area_calculation_drafting_view, create_walking_distance_review, create_egress_walking_distance_review, match_rooms_across_phases, create_partition_wall_review, tag_doors_windows_in_view, create_door_window_brief_schedules, create_scope_wall_legend, create_fire_compartment_review, set_project_information, create_text_note]
  tags: [室裝審查, 室內裝修, interior review, 面積計算, 申請面積, 面積分割, 天花材料, 步行距離, 重複步距, 防火區劃, 基本資料, Project Information]
---

# 室內裝修審查圖說（室裝審查）自動化

> 本檔定義 MCP 工具「怎麼算、怎麼寫」。各圖說的版面、顏色、圖號等繪製原則由使用者自己的圖說準則決定；本檔只收錄工具依賴的共通格式。
> 本文件對應的工具目前為實驗性（未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1）。
> 作者自述：工具已通過 C# 編譯（Revit 2022–2027 六個組態）與離線幾何測試，多數項目尚未在 Revit 中實測。

## 共通格式（工具內建）

| 項目 | 規則 |
|---|---|
| 計算式單位 | m，**固定 2 位小數、不去尾零** |
| 乘號 | 一律 `*` |
| 判定 | 一律 `.....OK`（5 個半形點＋大寫 OK）；不符合時工具輸出 `.....NG` 供人工檢查 |
| 面積結果 | `㎡`；面積計算圖（含 A3 source=ceiling）邊長以 **m** 標註（2 位小數加 m）、防火區劃圖邊長以 **m** 標註 |
| 編號 | 分割塊：畫圓（Detail Line）＋圓心數字 Text Note，不用 Unicode 帶圈字元（>50 無字可用）；計算式每行編號同樣畫圓；區劃總和 ⓐⓑⓒ 依序 |
| 面積取整 | 每塊面積＝「已四捨五入至 2 位的尺寸」相乘後再取 2 位，確保計算式可用計算機驗算；合計＝各塊之和 |

## 工具對照

| 工具 | 對應圖說 | 讀/寫 |
|---|---|---|
| `get_view_wall_centerline_faces` | A2 面積計算（視圖牆心線封閉面） | 唯讀 |
| `create_interior_area_plan` | A2 面積計算（封閉面 → Area Plan 的 Area＋非申請斜線） | 寫入（Area Plan、面積邊界線、Area、Filled Region；可加綁參數）；`dryRun` 唯讀 |
| `get_room_area_decomposition` | A2 面積計算（舊法）、A1 室內裝修面積計算 | 唯讀 |
| `create_area_calculation_drafting_view` | A2 面積計算（source=area；另有 wallCenterline、舊法 room）、A3 天花材料數量計算（source=ceiling，不上圖紙） | 寫入（新 Drafting View） |
| `get_ceiling_boundaries` | A3 天花材料數量計算 | 唯讀 |
| `create_ceiling_quantity_review` | A3 天花材料數量計算（Sheet／天花視圖分 Type 純計算式） | 寫入（Text Note Group）；`dryRun` 唯讀 |
| `create_walking_distance_review` | A2 步行距離、重複步距 | 寫入（Text Note） |
| `create_egress_walking_distance_review` | A2 步行距離、重複步距（自動路徑） | 寫入（Detail Line、Group、Text Note）；`dryRun` 唯讀 |
| `match_rooms_across_phases` | A2 裝修範圍（裝修後申請範圍帶入） | 唯讀；`apply:true` 寫 Room 參數 |
| `create_partition_wall_review` | A2 隔間牆尺寸標記、數量計算 | 寫入（參照線、Dimension、Text Note Group）；`dryRun` 唯讀 |
| `tag_doors_windows_in_view` | A2 門窗標籤 | 寫入（Door/Window Tag）；`dryRun` 唯讀 |
| `create_door_window_brief_schedules` | A2 門窗標籤（D/W/DW 簡表） | 寫入（Schedule）；`dryRun` 唯讀 |
| `create_scope_wall_legend` | A2 裝修範圍、隔間牆圖例表格 | 寫入（複製 Legend、Detail Line、Filled Region、Legend Component、Text Note）；`dryRun` 唯讀 |
| `create_fire_compartment_review` | A2 防火區劃平面圖檢討（裝修前／後） | 寫入（Text Note、分割線） |
| `set_project_information` | A1 基本資料 | 寫入（Project Information，可建參數） |
| `create_text_note`（既有，已擴充） | 任何需要自由文字的地方 | 寫入 |

## 1. 面積分割演算法（get_room_area_decomposition 等共用）

1. **取邊界**：Room 用 `SpatialElementBoundaryOptions.SpatialElementBoundaryLocation = Center`（牆心）；Ceiling 用 `Ceiling.SketchId` 的 Sketch Profile（Revit 2022+ 皆有），取不到時退回底面邊緣；Filled Region 用 `GetBoundaries()`。
2. **前處理**：相連共線邊合併；非直線非圓弧的曲線以折線近似（會產生警告）。
3. **弧段**：
   - 優先以「兩條半徑」取代弧 → 產生 **扇形** `π*r*r*θ/360`（外凸為加、內凹為扣，扣除塊以 `-` 前綴）。
   - 若改成半徑後面積對不上（圓心落在區域外，例如大半徑淺弧），改用「弦」＋ **弓形** `π*r*r*θ/360-弦長*弦心距/2`。
4. **梯形分割**：以掃描線在每個頂點高度切片（even-odd，可處理柱子等內洞），切出的每片是「上下兩邊平行」的梯形；上下相鄰且兩側邊共線者合併。結果分類：兩側皆垂直＝**矩形** `寬*高`；一邊長度 0＝**三角形** `底*高/2`；其餘＝**梯形** `(上底+下底)*高/2`。
5. **方向**：依各邊主要方向（取總長前 6 名）及其 +90° 逐一試算，取評分最低者：每塊 10 分、長寬比 >3 加 2√(比-3)、短邊 <0.30m 加 15、非矩形 +1、2 位進位誤差每 0.1㎡ +1；斜放的房間會自動轉正。可用 `sweepAngleDeg` 強制（強制時不做下一步）。
6. **細長塊改善**：細長塊（短邊 <0.30m，或短邊 <1m 且長寬比 >8）與相鄰塊聯集後改沿垂直方向重新掃描分割，評分較低則取代（最多 3 輪）；牆心錯開 5～7cm 的走廊邊條因此改在錯開處切開，不留細條。
7. **檢核**（對應繪製原則「分割加總＝Room 面積（誤差 <0.01㎡）」）：
   - 分割塊精確面積和 vs 邊界精確面積（Green 定理含弧段）不符 > 0.01 → 警告（邊界自交／重疊）。
   - 以 2 位小數尺寸計算的合計 vs 精確面積差 ≧ 0.01 → 警告（牆心尺寸非整 cm 或大半徑淺弧）。
   - `RevitRoomAreaM2` 依專案面積計算設定（多為牆面），與牆心面積不同屬正常，**不要**拿來比對。

> 分割結果是「可驗算的一種」分法，不保證與人工分法相同。若審查慣例需特定分法，請以 `sweepAngleDeg` 調整或人工修改 Drafting View。

## 1b. 視圖牆心線封閉聚合線 → Area（get_view_wall_centerline_faces、create_interior_area_plan，未在 Revit 實測）

A2 面積計算的計算範圍取**平面視圖的牆與帷幕牆牆心線**（非 Room 邊界）；每個牆所隔出的空間各自一條封閉聚合線，建成面積方案 `室內裝修執照申請面積` 的 Area；Room 只提供位置點、名稱、編號與 `室裝申請範圍`。

1. **取線**：視圖中剖切到（`cutPlaneOnly`）、**Room Bounding 開啟**的牆與帷幕牆（依視圖階段排除已拆除／未來牆；疊層牆取母牆）。定位線非牆中心者以 `CreateOffset` 兩側試算、用牆實體垂直穿刺判斷中心側。低於剖切面的矮牆（基準樓層＝視圖樓層、高 ≧ `lowWallMinHeightM` 0.6m、Room Bounding）預設也取（`includeLowWalls`，例：挑空女兒牆），列於 `LowWalls`。房間分隔線預設不取（`includeRoomSeparationLines`）；Agent 補線 `additionalLines`（m）。`excludeTypeNames`／`excludeWallIds` 排除薄型牆。
2. **柱處接合**（`joinAtColumns`，預設 true）：取剖切到的建築柱、結構柱 bbox。端點落在柱範圍（含半牆厚＋5cm）內者，延伸容許距離放大為柱對角長，接點須在柱附近：射線交到其他牆心線（或其延長，兩端同時延伸，處理柱處 L/T 角）；柱兩側平行（牆心錯開 ≤0.1m）的牆：FILLET 式，兩線各延伸至柱中心（無柱時為間隙中央）同一斷面，錯開時以垂直短線（`Bridge`）接合，不以端點斜接。未 Join 的轉角（兩牆端點皆自由、不平行）：兩線各自延伸取交點（FILLET），容許距離放寬至 0.6m（`CORNER_TOL`），延伸對象的端點須為自由端。
3. **一般延伸**：其餘自由端延伸 `extendToleranceM`（預設 max(0.3, 最大半牆厚+0.05)）。回傳 `Extensions`（含 `Column`、`Bridge`）；仍未接上者列 `FreeEnds`。
4. **切分／求面**：交點切分、1 mm 端點合併、重複段去除；懸空段剪除（不圍面）；half-edge 走訪求面，獨立連通塊落在其他面內即為孔。面 ID 依形心 Y 由大到小、X 由小到大。
5. **Room 對應**：視圖階段已放置 Room 的位置點落在哪個面；`Status`、`Sliver`（面積 <0.5㎡ 或平均寬 <0.3m）、`Neighbors`。
6. **Area**（`create_interior_area_plan`）：找面積方案（`areaSchemeName`，預設 `室內裝修執照申請面積`，找不到即錯誤）該樓層的 Area Plan，沒有則 `ViewPlan.CreateAreaPlan` 建立（視圖階段同來源視圖）。全部非懸空段畫面積邊界線（樓層高程 SketchPlane），每面放 1 個 Area（Room 位置點，無 Room 取形心或掃描線內點）：
   - 名稱／編號＝面內 Room（多個以「、」合併；編號重複寫入失敗只記錄）。
   - `室裝申請範圍`＝面內任一 Room 為 Yes（含申請與非申請 Room 的面附註需確認）；`faceOverrides:[{faceId, application, name, number, skip}]` 覆寫。
   - 無 Room 的夾縫面不建 Area（`skipSliverFaces`）；其他無 Room 面建 Area、申請範圍 No。
   - 參數：查 `doc.ParameterBindings`；未綁定 Areas 時 `bindApplicationParameter:true` 把 Areas 加入既有 InstanceBinding（`ReInsert`）；參數不存在即錯誤。
   - 非申請 Area 以面邊界（樓層高程）建 `室裝_非申請範圍` Filled Region，邊線不可見。
   - 該層已有 Area 時停止；`replaceExisting:true` 刪除既有 Area、面積邊界線、該 Type 斜線後重建。回傳每個 Area 的 Revit 面積與封閉面面積差異。
7. **出圖**：`create_area_calculation_drafting_view` `source:"area"`（`areaPlanId`，或 `levelName`＋`areaSchemeName`；並給 `viewId`＝來源裝修後 Floor Plan，決定圖面方向）：`室裝申請範圍`=Yes 的 Area 各自取邊界分割（第 1 節）；其餘 Area 畫單線底圖，非申請 Area 加斜線。`source:"wallCenterline"`（`areaGroups` 面組聯集）保留供不建 Area 時使用。

## 2. 面積計算圖（create_area_calculation_drafting_view）

流程：
1. `dryRun: true` 先看計算式與警告。
2. 正式建立：新 Drafting View（預設 `<樓層>_面積計算`，1:100）：
   - **方向**：與來源裝修後 Floor Plan 的 Crop View 一致，以 `viewId` 給該視圖 ID（`source:"area"` 也要給；未給時依 Area Plan 方向並警告）。底圖、分割線、斜線區、編號、邊長一起繞原點旋轉，文字保持正讀；分割與面積仍以未旋轉的牆心座標計算，數值不變。回傳 `OrientationViewId`、`ViewRotationDeg`；`Pieces` 為模型座標，`textX`/`textY` 為旋轉後的圖面座標。room 未給 `viewId` 時用 `contextViewId`；ceiling 優先用 `contextViewId`（`viewId` 用於篩選可見天花）。
   - 整層單線底圖（source=room，`includeContextRooms` 預設 true）：同樓層同建立階段的其他 Room（或 `contextViewId` 平面視圖可見的 Room）也畫牆心單線；非申請範圍（`室裝申請範圍`≠Yes）加斜線 Filled Region（`nonApplicationFilledRegionTypeName`，預設 `室裝_非申請範圍`，找不到不自動建立；邊線設不可見線型）。這些 Room 不編號、不標邊長、不列計算式；與已畫線重疊的線段不重複繪製。
   - levelName（未給 elementIds）只取 `室裝申請範圍`=Yes 的 Room，限單一階段（`phaseName`，預設最後階段）。
   - 外框 Detail Line（`lineStyleName`）＋分割線（`splitLineStyleName`，已扣除與外框重疊的部分，避免重疊線）。
   - 每塊中央圓圈編號：預設畫圓＋數字（半徑＝字高*(0.55+0.3*位數)*比例）；若有圓圈編號 Generic Annotation，給 `numberSymbolFamilyName`＋`numberParameterName`。
   - 編號順序（source=area／wallCenterline／room）：依旋轉後的圖面由左上到右下。上緣由上而下分列（與該列最高者高差 ≦0.5 m 為同一列），同列依左緣由左至右；整層分塊一起排，不依 Area／Room 編號。ceiling 依 Type 分組並於各 Type 內由左上到右下排序，編號跨 Type 連續。
   - 一加一減的相同分塊（形狀、頂點、算式相同，正負相反；弧牆兩側皆為申請範圍或同 Type 相鄰天花時出現）成對移除後再編號，合計不變，只屬於該分塊的分割線不畫（`cancelOppositePieces`，預設 true；回傳 `CancelledPairs`）。移除後分塊可跨越弧牆，不再能逐 Area 加總；要逐 Area 列出時設 false。
   - 圈號一律為加項：剩餘的扣除分塊（例：樓梯中空、天花開孔）併入完整包含它的加項分塊，算式為 `加項-扣除=淨面積`；跨越多個同圓心、同半徑相鄰扇形時先合併扇形。扣除形狀不編號，詳圖以虛線（`deductionLineStyleName`，預設 `<Hidden>`）畫出並標「扣 R… m」，該格跨 2 欄。回傳 `MergedDeductions`；找不到單一加項可包含者列於 `UnmergedDeductionNumbers` 並警告，須調整分割。
   - 計算式逐行放置：編號行＝畫圓＋數字＋算式 Text Note；標題/合計為 Text Note（ceiling 超過 15 列同樣向右換欄）。
   - 邊長：Text Note（m，2 位小數加 `m`），沿邊置中、朝塊內偏移 2.5 mm（圖面），垂直邊文字轉 90°。三角形／梯形的「高」放在塊內的高度位置。
   - 計算式 Text Note（預設圖形右上）：
     ```
     <樓層> 室裝 申請面積計算：
     1. 12.00*8.50=102.00
     2. 6.00*4.00/2=12.00
     申請面積合計：114.00 ㎡
     ```
   - source=ceiling 時依 Ceiling Type 分組：`<Type 名稱> 面積計算：`…`合計：xx.xx㎡`，編號跨組連續。
   - 邊長放不進自身分塊者與扇形／弓形，改列大圖正下方「局部面積詳圖」表（`drawDetailTable`，預設 true）；同一尺寸只標一次。
   - 重畫既有視圖：`targetViewId`＋`replaceGenerated:true`。先 `dryRun` 看 `TargetView`（既有圖元分類、比例、視埠），經使用者確認再執行；手繪 Detail Line 無法分辨，會一併刪除。
3. 合計數值回填 A1 室內裝修面積計算（千分位格式由 A1 表格處理）。

參數重點：`source`、`elementIds`/`levelName`、`viewName`、`existingViewPolicy`（suffix／reuse／error）、`textNoteTypeName`、`labelTextNoteTypeName`、`textX`/`textY`（mm）。

## 3. 天花邊界與數量計算（get_ceiling_boundaries、create_ceiling_quantity_review）

- 省略 Area Plan 與牆心線自動接合／延伸／補線，完全依 Ceiling 元素邊界（Sketch Profile 優先，退回底面邊緣）繪製單線圖與分割。
- 非 Ceiling 品類天花構件（`includeCeilingFamilies` 預設 true、`ceilingFamilyKeyword` 預設「天花」）：族群名稱含關鍵字的 FamilyInstance（燈具／設備／消防等品類除外）也列入，以族群名稱分組，取可見實體平面投影外接矩形（依元件 BasisX 方向）計算；樓層依視圖樓層（常以上層樓板為主體），無視圖時依高度判斷；明列 ID 時非 Ceiling 元件須符合族群名稱條件，否則報錯。回傳 `BoundarySource`=`family_projection`。
- 申請範圍篩選：`restrictToApplicationRooms`（未指定 `ceilingIds` 時預設 true）僅將與 `室裝申請範圍`=Yes 房間重疊（≥5%）的 Ceiling 列入計算；其餘 Ceiling 於 Drafting View 僅畫單線底圖，不編號、不標尺寸、不列計算式。
- Drafting View（`create_area_calculation_drafting_view` `source:"ceiling"`）：與 A2 面積計算新版一致（m 標註、局部面積詳圖、畫圓編號、同 Type 內一加一減成對移除、扣除併入算式虛線詳圖、Crop View 方向、15 列換欄、`targetViewId`＋`replaceGenerated:true`），該 Drafting View **不上圖紙**。
- Sheet／天花視圖純計算式（`create_ceiling_quantity_review`）：依 Ceiling Type 分組放置純計算式 Text Note（首行 Type 名、各塊算式以 `+` 串接並於 `textWrapWidthMm` 預設 100mm 換行、末行 `=<合計>㎡`，不列圓圈編號），包成 `<樓層>_天花材料數量計算` Group；先 `dryRun:true` 預覽。

## 4. 步行距離／重複步距（create_walking_distance_review）

前提（使用者繪製）：每條路徑以 Detail Line 繪製並組成 Detail Group，名稱 `步行距離L1`、`步行距離L2`…（可在數字後加 `(往B梯)` 作為標籤，或用 `labels` 參數）。主路徑線型 `步行距離_主路徑`，方向箭頭線型 `步行距離_方向箭頭`（箭頭不計長度）。

演算：
1. 在指定視圖找名稱符合 `<prefix><n>` 的 Group，依 n 排序。
2. 取主路徑線段（找不到主路徑線型時用所有非箭頭線並警告），串成連續路徑；相連共線線段合併成一項。
3. **起點判斷**：路徑兩端中，落在「出口房間」（名稱含 `exitRoomKeywords`，預設 梯／Stair）或不在任何房間者為終點，另一端為起點（居室最深處）。判斷不了時以群組順序為準並警告。
4. 步行距離＝各項（2 位小數）相加：`L1(往B梯): 12.00+15.50+8.25=35.75<50M.....OK`。
5. 重複步距：取**起點所在房間**，路徑線段「在房間內或與房間邊界相交」者**整段**計入（依繪製原則）；`repeatMeasure: "clipped"` 可改為只計房間內長度。輸出 `L1: 12.00<25M.....OK`，多段為 `a+b=c<25M.....OK`。回傳另含每個房間的重疊明細（`RoomOverlaps`）。
6. 限值 `walkingLimitM`（預設 50）、`repeatLimitM`（預設 25）**須依用途與構造確認法規值**；判定為「小於」限值才 OK。

## 4b. 自動步行距離（create_egress_walking_distance_review，作者自述已在其環境實測；本專案未驗證）

前提：房間實例參數 `室裝申請範圍` 與 `居室` 皆為 Yes 為起點居室；門 **Instance** Yes/No 參數 `逃生門`=Yes 為終點（以 `load_shared_parameters` 綁定 Doors Instance）。視圖須為裝修後階段平面圖。

演算：
1. 起點居室＝視圖中可見（符合視圖階段）且兩參數皆勾選的 Room。指定 roomIds 時同樣適用；路徑忽略家具與家具系統，全程以直線段連接。
2. 終點＝逃生門＋樓梯（`stairDirection`，預設 `auto`：避難層（`evacuationLevelName`，預設名稱 1F/1FL，否則標高最接近 0）不取樓梯；避難層以上只取本層為上端的往下梯段（終點後 0.3m）；避難層以下只取本層為下端的往上梯段（起點前 0.3m）；`down/up/any/none` 可強制；`useStairs:false`＝none；符合視圖階段；出口名用該點 Room 名含「梯」者，否則 Mark；與同名梯間逃生門重複時保留門）。逃生門取沿 FacingOrientation 兩側各取「半牆厚＋0.3m」的點，出口側＝不在起點居室內的一側（梯間 Room 優先）；路徑目的點取另一側（來向側），由此側接觸門實體，避免 Path of Travel 先穿門到出口側再折返；兩側同級且皆在室內時兩側皆列候選，由最短路徑決定。出口名稱：該側 Room 名含「梯」用室名，否則用門 Mark。
3. 候選起點＝居室邊界（Finish）角點；路徑計算暫以往房心內縮 `startInsetM`（預設 0.3m）的點代替，繪製時起點移回邊界角點（房間位置點僅在無角點候選時備用並警告）；`PathOfTravel.FindShortestPaths` 一次求每點到最近逃生門的最短路徑（自動繞過牆與障礙物），每間取最長者（最深處）。
4. 路徑簡化：可通行範圍＝室內 Room 淨邊界（Finish）∪ 門洞矩形 − 柱外框；任兩點直線落在範圍外 ≤5cm 即直連（最薄隔間牆 11cm 不會誤通過），只保留穿門、繞牆柱的折角；回傳 `BendOutsideM`（每個保留折點若直連會落在範圍外的長度）供校對。輸出 `L1(<房號>往<出口>): a+b=c<50M.....OK`；重複步距同第 4 節（起點居室內或相交線段）。
5. 複數逃生口：從同一起點對其他逃生門再求一次，於路徑第一個離開居室的點畫長 `arrowLengthM`（預設 1.5m）方向線＋空心三角箭頭（線型 `步行距離_方向箭頭`）。
6. 繪製：主路徑 Detail Line（`步行距離_主路徑`）、箭頭、起點 `L<n>` 文字、每段中點長度標註（`labelSegments` 預設 true，m 2 位小數、與線段平行；`segmentLabelSuffix` 後綴），組成 Group `<樓層>_步行距離L<n>(<房號>往<出口>)`（GroupType 名全專案唯一，故含樓層）；`clearExisting` 先刪同前綴舊 GroupType。檢討 Text Note 放在路徑右側或 `textX/textY`。
7. `dryRun:true` 只回傳路徑、長度與檢討文字，不建立元素。
8. 線型不存在時（`createMissingLineStyles`，預設 true）建立 Lines 子類別：主路徑紅色線寬 5、箭頭紅色線寬 2；既有線型不修改。
9. 外開逃生門（室內碰不到門扇）：終點改取門洞室內側邊緣（由室內側目的點朝門中心直走、仍在室內範圍內的最遠點），Warnings 註記。
10. 障礙實體（室外＋中庭）逐圈布林建立：外框減去偶數層室內輪廓、補回奇數層孔洞；先清除共線與近重合點、略過 <0.01㎡ 碎圈，單圈失敗只警告。
11. 重跑只清舊 Group，不清舊檢討 Text Note，需手動刪除。
9. 裁剪框外的出口自動排除（Path of Travel 對裁剪框外的點無解）；全部路徑失敗時以 `PathOfTravel.Create`（交易回滾）回傳各組 `PathOfTravelCalculationStatus` 於 `Diagnostics`。

## 4c. 跨階段房間比對（match_rooms_across_phases，未在 Revit 實測）

用途：使照階段與裝修後階段兩套 Room 同樓層並存時，把使照 Room 的 `室裝申請範圍`=Yes 依重疊面積帶到裝修後 Room。
- 以 Room 邊界（Finish）多邊形，在兩者 bbox 交集內以 0.05m 格網取格心計數求重疊面積（不用 Solid Boolean：邊界含 1~6mm 極短邊時 Boolean 失敗回傳 0）。
- 比例＝與來源 Yes Room 的重疊面積 ÷ 目標 Room 面積；≥ `threshold`（預設 0.05，部分重疊即整間 Yes）→ Yes，≥ `reviewMin`（預設 0.01）→ 需確認，其餘 No。
- `SourceCoverage` 列出被目標 Room 覆蓋 < 95% 的來源 Yes Room（可能缺 Room）。
- 預設唯讀；`apply:true` 寫入提案 Yes（`setNoForUnmatched` 另把無重疊的 Yes 改 No）。

## 4d. 隔間牆尺寸標記、數量計算（create_partition_wall_review，未在 Revit 實測）

- 選牆：視圖中同樓層、非帷幕牆；Type 名（移除 `__WallCut/__WallCustom/__WallGray…` 後綴後）預設不限（可用 `includeTypeKeywords`／`excludeTypeKeywords` 縮小），`excludeTypeNames` 排除與圖例相同的薄型完成面/立板；`newOnly` 時建立階段＝視圖階段；`restrictToApplicationRooms` 時牆中點兩側（半牆厚＋0.15m）任一點落在 `室裝申請範圍`=Yes 的 Room。
- 長度＝Location Curve（牆心）m 取 2 位；高度＝Unconnected Height。
- 計算式：同 Type 依高度分列 `(a+b+…)*h=A㎡*2=B㎡`（雙面）；`singleSidedKeywords`（單面／面層／吸音）不乘 2；每 Type `合計：`。說明＝Wall Type Description，空白時用 Type 名。
- 尺寸：`lengthMode:"net"`（預設，未在 Revit 實測）每道直牆取自身實體中與牆方向垂直、跨過牆心線的平面：a 端取外法向朝 -dir 的最小位置、b 端取朝 +dir 的最大位置（洞口側面法向相反不會被選），須在定位線端點 1.0m 內；以兩端面 Reference 建 Dimension，計算式用同一淨長，不建任何參照線。找不到者（弧牆／斜接）不標、計算式用牆心長度，列 `NoNetEndWallIds`。門窗封閉牆（Revit 自動 infill：無 WALL_BASE_CONSTRAINT，定位線沿用原牆整段）長度＝實體沿牆方向範圍、高度＝實體 Z 範圍，端面不受 1.0m 限制（`InfillWalls`）；實體體積 0 的牆不列入（`ZeroSolidWallIds`）。門窗扣除（`deductOpenings` 預設 true，未在 Revit 實測）：Host＝該牆且 `GetPhaseStatus(視圖階段)` 為 New/Existing/Temporary 的門窗，寬*高（`openingSize` nominal＝DOOR/WINDOW_WIDTH/HEIGHT、rough＝粗開口；寬高不超過牆淨長／牆高），直接寫進該牆所在高度列的算式 `牆長*高-(寬*高*樘數+…)=…`，不另列文字。計算只取 Wall Type 功能 Interior 的牆（`wallFunctions`，與圖例一致）；圖例同樣略過體積 0 的牆（`ZeroVolumeWallIds`）。實測：參照線被隱藏（HideElements 或 V/G 關閉類別）時參照它的尺寸一併消失；`<Invisible lines>` 畫面仍顯示灰色虛線，故淨長模式不建線。`lengthMode:"center"` 保留舊版牆心＋參照線（`<Invisible lines>` 或 `referenceLineStyleName`）。
- 計算式換行：`textWrapWidthMm`（紙面 mm，預設 100）超過時在 `+`、`-`、`=` 前換行，符號置於續行開頭；0＝不換行。
- 尺寸側：`dimensionOutward`（預設 true）放在 Room 外側：無房間 > 非申請範圍房間 > 申請範圍房間，同級放面積較大的房間側；回傳 `DimensionsFlippedOutward`。標註類型以 `dimensionTypeName` 指定（專案規範決定）。
- 計算式位置：未給 textX/textY 時放圖的右側（視圖裁切框右緣 + 紙面 10mm、頂端齊；未開裁切框時用本層所有牆最右緣）；視圖中已有 `<樓層> 步行距離檢討：` 文字時改放其下方、靠左對齊（回傳 `TextAlignedToNoteId`）。`create_egress_walking_distance_review` 建立文字後也會把既有的 `<樓層>_隔間牆數量計算` Group 移到其下方（`stackPartitionText`，預設 true），並在重跑時刪除同標題舊檢討文字（`DeletedOldReviewNotes`）。
- 重跑清除：詳圖線沒有 Comments 參數，改以「被本視圖尺寸參照、非 Filled Region 邊界、本視圖不可見線型（或舊版退回的 `<Thin Lines>`）、兩端點與本層牆定位線端點重合」辨識舊參照線（含 `室裝_標註參照線` 線型），尺寸隨之刪除；直接標牆端面的舊尺寸以「兩參照為本層同一道牆的面、尺寸線與牆平行」辨識並刪除；`dryRun` 回報 `OldReferenceLinesToDelete`。
- 計算式 Text Note 包成 Group `<樓層>_隔間牆數量計算`。

## 4e. 門窗標籤與簡表（tag_doors_windows_in_view、create_door_window_brief_schedules，未在 Revit 實測）

- 標籤：視圖中門窗，預設只標 From/To Room（視圖階段）為申請範圍者、略過已標；Tag 類型預設為該 Tag 類別的預設類型；位置在門窗中心沿 Facing 反向偏移半牆厚＋`offsetMm`。回報 Type Mark 空白或非 `D/W/DW+數字` 者。
- 簡表：依樓層實際出現的 Type Mark 前綴（最長前綴優先，DW 先於 D）建 Schedule：欄位 Type Mark（`編號`）、Description（`說明`）、Level（隱藏，篩選本層）；篩選 BeginsWith 前綴，D 另加 NotBeginsWith DW；不逐項、依編號排序；階段＝`phaseName`。回報缺說明的類型。

## 4f. 裝修範圍、隔間牆圖例（create_scope_wall_legend，未在 Revit 實測）

- 列：`室裝_申請範圍` → `室裝_非申請範圍` → `既有隔間牆`（一列，不分 Type）→ 新設牆（每 Type 一列；平面視圖中建立階段＝視圖階段、Wall Type 功能在 `newWallFunctions`（預設 `["Interior"]`，空陣列不篩選）的牆 Type，可再用 includeTypeKeywords 縮小）。功能不符者列於 `FunctionExcludedTypes`，不列圖例、不加剖切背景，並清除其先前同色的剖切背景覆寫；同名（去後綴）各變體功能不一致時整組排除並警告——功能須改在牆實際使用的 `__WallCut／__WallCustom` 變體 Type 上。
- `NewWallTypes` 回傳新設 Type 的厚度、層構造、功能、說明、`ThinCandidate`（≤ `thinWidthMm`，預設 50mm）；Agent 判斷完成面/立板等薄型 Type 以 `excludeTypeNames` 排除，判斷結果記錄於使用者專案紀錄（不寫入本資料庫）。
- 範圍圖塊＝Filled Region；牆圖塊＝複製專案中任一 Legend Component 後改 `LEGEND_COMPONENT` 為該 Wall Type、視圖方向設平面、長度＝圖塊寬（填充樣式沿用 Wall Type 設定，不另建）。
- 既有隔間牆圖塊：取平面中最多的既有 Type，只在 Legend 視圖以元素覆寫設為實心填滿灰 RGB(160,160,160)（`existingWallColor`），不改 Type／材料。
- 新設牆剖切背景：在該平面視圖以 Override by Element 設實心填滿 RGB(255,128,0)（`overrideNewWallBackground` 預設 true、`newWallBackgroundColor`），圖例新設牆圖塊同步覆寫；不改 Type／材料，保留元素其他既有覆寫。
- 新設牆剖切前景檢查：每個新設 Type 主體層（結構→核心→最厚）材料的剖切前景須已設定，且「型式」彼此不同（型式＝各組線角度 mod 180＋實線/虛線；實心＝Solid；不比間距、密度、顏色——同型式不同間距視為重複，確保出圖高度可辨識）；結果在 `CutPatternCheck`、`DuplicateCutPatterns`。未通過時不建立圖例（`Blocked`），請使用者自行設定，或經同意以 `set_wall_type_cut_patterns`（`patternMode:Hatch` 或 `Custom` 的 `cutForeground`）設定後重跑；確認無誤可 `allowDuplicateCutPatterns:true` 強制建立。
- Revit API 無法憑空建 Legend：複製元素最少的既有 Legend（或 `seedLegendName`）後清空；同名已存在時清空重畫。
- 天花圖例列序：申請範圍 → 非申請範圍 → 既有天花（圖塊只畫外框詳圖線、無填充；`includeExistingCeilingRow` 預設 true，`existingCeilingText` 預設「既有天花」）→ 天花 Type。
- Legend 預設名稱：`室裝審查_圖例_隔間牆_<區域><樓層>`（create_scope_wall_legend）、`室裝審查_圖例_天花_<區域><樓層>`（create_ceiling_legend）；後綴取來源視圖名稱開頭的區域＋樓層（例「宿舍1FL_規劃平面圖_裝修後」→宿舍1FL、「餐廳2F」→餐廳2FL），名稱無區域時以 `zoneName` 指定，否則只有樓層並警告。
- Legend 詳細程度沿用平面視圖（平面為粗略時改中等）：粗略只顯示 Type 的 Coarse Scale Fill Pattern，不畫材料剖切前景，圖塊會只剩剖切背景色。
- 版面：圖例欄 30mm、說明欄 110mm、列高 12mm（紙面），表頭 `圖例｜說　明`。

## 3b. 裝修範圍 Filled Region 邊界與失敗備援（create_room_filled_regions）

| Type（以名稱開頭判斷） | 邊界 | 失敗備援 | 框線 |
|---|---|---|---|
| `室裝_申請範圍` | 強制 Room Finish（牆內線）；傳入其他 `boundaryLocation` 會忽略並警告 | 只清理極短邊（<5mm）與共線點；**不內縮、不改用牆心**，仍失敗則列入 `Skipped` | 不可見 |
| `室裝_非申請範圍` | 預設 Finish，可用 `Center`（牆心） | 完整備援 | 不可見 |
| 其他 Type | 預設 Finish，可指定 | 完整備援 | 依 Type |

要求框線不可見時，找不到不可見線型或設定失敗即整批停止，不變更模型。

合併與樓板裁切（`RfrRunSolidPath`，未在 Revit 實測）：
- `mergeRegions`（`室裝_` Type 預設 true）：同一次呼叫的 Room 邊界拉伸成實體後聯集，取頂面迴圈建**一個** Filled Region（多圈）；每視圖每 Type 各一個。聯集或建立失敗的 Room 單獨成區並警告。
- `geometryEngine`（預設 `polygon`）：Room 邊界與樓板朝下面細分為折線（弧線依 Revit 細分），以 Clipper2（0.01mm 整數座標）做聯集／交集／差集，判斷出範圍後**重繪一組聯集邊界線**建 Filled Region；Room 以房間分隔線相鄰、邊界重合或毫米級錯位都不會失敗。整理：`mergeGapMm`（預設 5）以下縫隙閉合、<1mm 細條去除、`minPieceAreaM2`（預設 0.01）以下碎塊移除、邊長 ≥1mm。上方覆蓋含 Structural Framing 樑底（`slabIncludeBeams` 預設 true；樓板被樑切開或畫到樑邊時，樑下才不會漏畫），樑不套厚度篩選。申請範圍（`slabAbove:"covered"`）另併入緊貼申請 Room 的同層天花片（`includeAdjacentCeilings` 預設 true；距申請 Room ≤`ceilingAdjacentMm` 預設 50mm、不在申請 Room 內的部分 ≥0.01㎡、與其他 Room 重疊 ≤max(0.02㎡,2%)），例：牆頂樑底粉刷條；仍與上方覆蓋取交集。畫回時連續 ≥3 點落在同一條來源弧（Room 邊界或樓板邊，誤差 ≤0.8mm）上的段落還原為真弧線，其餘直線。建立失敗時整體內縮 0.5mm 再試，仍失敗才依外圈分開。`solid`＝舊實體 Boolean 路徑（以下各點）。
- `slabAbove:"covered"`（天花平面）：Room 實體與「上方樓板投影」取交集，只留有樓板的部分。
  - 樓板＝Floors（`slabIncludeRoofs` 預設含 Roofs），視圖階段 New/Existing，bbox 底在 樓層＋`slabMinHeightM`(1.0) ～ 上一個建築樓層（須高於本層 `slabMinStoryGapM`(2.1)，略過多棟交錯的近距樓層）＋`slabSearchExtraM`(1.5)（或 `slabSearchTopM`）；厚度 < `slabMinThicknessMm`(100) 的薄板（飾板）不算。Room 高度常設到兩層以上，不可用 Room 頂判斷
  - 投影＝每個朝下平面面（含開口內圈）各自壓平，不聯集；Room 實體逐塊 Difference（失敗則投影外擴 1mm 再試），得上方無樓板部分；有樓板部分＝Room − 無樓板部分（拉高後扣，避免水平面重合）
  - 合併外框某面建立失敗：多圈時內孔外擴 1mm 再試；單圈改水平分塊；仍失敗回報 `LoopAreasM2`、`FirstPointMm`
- Room 邊界無法直接拉伸（自交、頂點接觸）時：每圈沿邊界水平分塊拉伸後聯集，最大圈減內孔，面積誤差 ≤0.005㎡；合併外框無法建 Filled Region 時，單圈改水平分塊建立。
- `uncoveredFromRoomIds`：這些 Room（Finish）上方沒有樓板的部分併入本區域；用於天花 `室裝_非申請範圍` 呼叫，與申請範圍裁切結果互補。
- `dryRun`：回傳 `Rooms`（RoomAreaM2／SlabCoveredAreaM2／FilledAreaM2）、`SlabsAbove`（找到的樓板）後回復交易。

完整備援依序嘗試：原邊界 → 清理極短邊（<5mm）與共線點 → 每圈往內縮 2mm（分開互相接觸的內外圈）→ Finish 邊界；使用的備援列在 `Fallbacks`。

圖樣：`fillPatternName` 只在 Type 不存在、需新建時生效（找不到名稱會退回實心）。Type 已存在要換圖樣：
1. `list_fill_patterns`（唯讀，`target:"Drafting"`、可加 `nameContains`）列出 Id、名稱、各組線角度與間距 mm
2. `modify_element_parameter`：Type 的 `Foreground Fill Pattern` = 圖樣 Id（所有使用該 Type 的區域與圖例同步）

非申請範圍斜線建議線距約 2mm；內建 `Diagonal up` 線距僅約 0.3mm，出圖呈灰塊。

## 5. 防火區劃面積檢討（create_fire_compartment_review）

輸入每個區劃：
- `filledRegionIds`：區劃 Filled Region，工具自動分割，每塊標 `①` 與 `<長>*<寬>=<面積>㎡`、邊長 m（2 位小數），並畫分割線；或
- `pieces`：手動分割塊面積（＋選填算式）；或 `areaM2`：只有總面積。

輸出：
```
ⓐ=①+②+③
=60.00+24.00+16.00
=100.00㎡                     ← 放在該區劃分割塊中心（或 sumX/sumY）
■本層依建築技術規則第79條防火區劃檢討：
區劃一ⓐ=100.00㎡≦1500㎡.....OK
本層申請區劃為區劃二.....OK
```
分割塊編號跨區劃連續；ⓐⓑⓒ 依區劃順序。上限 `limitM2` 預設 1500。

## 6. 基本資料（set_project_information）

| fields 鍵 | 寫入位置 |
|---|---|
| 起造人 / Owner / ClientName | Project Information 內建 Client Name |
| 申請位置 / Address | 內建 Project Address |
| 其他（地號、原核准使用執照號碼、簽證建築師…） | 依名稱尋找；不存在且 `createMissing=true` 時建立**文字型** Project Parameter（Instance，綁 Project Information，群組 Identity Data） |

- 建立參數時使用暫存共用參數檔，完成後還原使用者原本的共用參數檔設定並刪除暫存檔。建出的參數在 Revit 中屬 Shared Parameter（GUID 為新產生）。
- 若要與其他專案共用同一 GUID（例如標題欄 Label 綁定），請先用 `load_shared_parameters` 載入既有共用參數檔，再用本工具寫值（`createMissing: false`）。
- 先 `dryRun: true` 確認現值與將建立的參數。

## 7. 通用文字（create_text_note）

既有工具，已擴充 `textNoteTypeName` / `textNoteTypeId`、`rotationDeg`、`horizontalAlignment`；文字中的 `\n` 轉為 Revit 段落換行。未指定類型時行為與原本相同（專案第一個 TextNoteType）。

## 已知限制

- 未在 Revit 中實測；首次使用請在測試檔先跑 `dryRun` 與小範圍。
- 面積計算圖邊長目前只產生 Text Note，不產生 Dimension（Tick=None 的 Dimension 需依賴可參照的幾何，留待後續）。
- 面積計算圖依來源視圖方向旋轉，其餘繪製以模型 XY 原位放置；多樓層或多房間的版面排列需人工調整。
- Room 邊界在 Center 模式下會跟隨 Room Bounding 元素（柱、Room Separation Line），內洞（柱）會被扣除。
- 步行距離起點判斷為啟發式；路徑有分岔或斷開時依群組順序加總並警告。
