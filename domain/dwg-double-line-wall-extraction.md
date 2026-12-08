---
name: dwg-double-line-wall-extraction
description: "從 CAD/DWG 圖層取出雙線牆（或女兒牆）中心線並交給 create_wall 的 SOP：重用樑的雙線辨識（preview_dwg_beams includeGeometry），審查中心線與原始線段後，再逐批建牆。當使用者提到 DWG 建牆、CAD 雙線牆、牆中心線、女兒牆翻模、includeGeometry、centerlines、rawLines、create_wall 批次、從圖面建牆時觸發。"
metadata:
  version: "0.1"
  updated: "2026-12-08"
  created: "2026-12-08"
  contributors:
    - "郭軍廷 @sx89514（提案，issue #150）"
  references:
    - "MCP/Core/DwgBeamExecutor.cs"
    - "MCP-Server/src/tools/dwg-beam-tools.ts"
    - "MCP-Server/src/tools/wall-tools.ts"
    - "MCP/Core/CommandExecutor.cs (CreateWall)"
  related:
    - dwg-beam-import.md
    - dwg-column-import.md
    - session-context-guard.md
  referenced_by: []
  tags: [DWG, CAD, 牆, 雙線, 中心線, 女兒牆, create_wall, preview_dwg_beams, includeGeometry, centerlines, rawLines, issue-150]
---

# DWG 雙線牆中心線擷取（重用樑辨識）

把 CAD 圖層上以「兩條平行線」畫出的牆，借用樑的雙線辨識取出中心線，再逐支交給 `create_wall`。辨識本身沿用 `preview_dwg_beams`，**沒有牆專用的辨識工具**；牆的用法是呼叫端（人與 AI）自行串接的延伸用法。

> **驗證狀態**：提案者回報在 Revit 2023 可行；**維護者尚未在實機 Revit 上驗證牆的整條流程**。`includeGeometry` 的程式碼已讀過（見第 6 節依據），但「辨識結果能直接建出正確的牆」未經維護者驗證。首次使用請在測試模型（不存檔）上先做少量。

樑端的完整說明（回傳欄位表、`maxRawLines` 語意）見 `domain/dwg-beam-import.md` §3.6，本文不重複，只講牆的串接。

---

## 1. 適用情境

- 牆或女兒牆在 CAD 上以**兩條近乎平行的直線**表示（含多段線 PolyLine 的各段）。
- 要的是**直線牆**，且接受由人審查後再建。

## 2. 步驟

**Step 0：錨定狀態（Active State Re-Anchoring）。** 先呼叫 `get_active_view`。`preview_dwg_beams` 要求目前視圖是平面視圖，否則丟「請在平面視圖中執行」（`DwgBeamExecutor.cs:87`）；且只讀取「該平面視圖中可見」的 CAD（`FilteredElementCollector(doc, vp.Id)`，`DwgBeamExecutor.cs:340`，另設 `Options.View = vp`）。不要沿用上一輪的視圖或樓層。

**Step 1：找圖層。** `get_dwg_beam_layers`，與使用者確認哪個圖層是牆線。圖層以 CAD 圖層名稱完全相符比對（`DwgBeamExecutor.cs:358`）。

**Step 2：預覽並取幾何。** 呼叫 `preview_dwg_beams`，帶 `layerName` 與 `includeGeometry: true`。
- 回傳 `centerlines`：每筆 `{ sx, sy, ex, ey, width_mm }`（公釐），以及 `rawLineCount`、`rawLines`（`[x1,y1,x2,y2]`，公釐）、`rawLinesTruncated`（`DwgBeamExecutor.cs:123–143`）。
- `maxRawLines` 預設 5000，`0` = 不限制，負值被拒（`DwgBeamExecutor.cs:101–102`）。只截斷 `rawLines`，`centerlines` 不受影響；`rawLineCount` 仍是實際總數。**若 `rawLinesTruncated` 為 true，後續用 `rawLines` 檢查漏配時要知道自己只看到一部分**，需要時調高或設 0。
- 此工具唯讀，不建立任何元素。

**Step 3：審查辨識結果（必做，不可跳過）。** 把 `centerlines` 與 `rawLines` 對照：
- 有沒有**漏配**：`rawLines` 中存在、但沒落在任何 `centerlines` 兩側的線。
- 有沒有**誤配**：例如柱外框等封閉矩形被配成一支「很寬的牆」（見第 5 節）、不同牆的線被互相配對。
- L／ㄈ形多段線轉角處每段中心線可能比實際短（見第 5 節）。
- 把可疑項列給使用者裁決，不要自行補線或刪除。

**Step 4：欄位對應到 `create_wall`。** `create_wall` 的參數名稱與單位（`MCP-Server/src/tools/wall-tools.ts:9–26`）：

| 來源（centerlines） | `create_wall` 參數 | 備註 |
|---|---|---|
| `sx` | `startX` | 公釐，必填 |
| `sy` | `startY` | 公釐，必填 |
| `ex` | `endX` | 公釐，必填 |
| `ey` | `endY` | 公釐，必填 |
| （無） | `height` | 公釐；未給預設 3000（`CommandExecutor.cs:1178`）。圖面不含牆高，須向使用者確認 |
| （無） | `levelId` / `levelName` | 見 Step 5 |
| `width_mm` | `wallTypeId` / `wallType`（間接） | 見下方「牆類型」 |

**牆類型。** `width_mm` 是 CAD 兩線的垂直距離，**不會**自動換成牆類型。`get_wall_types` 只回傳類型名稱與 ElementId，**不含厚度**（`CommandExecutor.WallType.cs:31–35`），所以不能只靠它依寬度自動挑。作法：把不同的 `width_mm` 分組（建議先四捨五入到合理的值給使用者看），請使用者指定每組對應哪個基本牆類型；必要時用 `get_wall_info`／`get_element_info` 讀既有牆確認其厚度。`create_wall` 只接受**基本牆（Basic）**，帷幕牆或堆疊牆會被拒（`CommandExecutor.cs:1237–1238`）；名稱必須唯一且存在，否則報錯（`CommandExecutor.cs:1228`）。未指定類型時使用專案預設牆類型，並於回傳的 `WallTypeSource` 揭露。

**Step 5：與使用者確認樓層。** `create_wall` 解析樓層的優先序：`levelId` → `levelName`（需唯一）→ 目前平面視圖的 `GenLevel`；都沒有就報錯，**不會**退回第一個樓層（`CommandExecutor.cs:1183–1209`）。牆的基準點固定放在該樓層標高（`level.Elevation`），基準偏移為零，定位線為牆中心線（`CommandExecutor.cs:1241–1242、1253、1256`）。因此：
- **CAD 圖上的 Z 值完全不參與**，牆一律從所選樓層標高起算。
- 明確把 `levelName`／`levelId` 帶進每一次呼叫，並在回傳的 `LevelName`／`LevelSource` 核對，而不要依賴「目前視圖剛好是對的樓層」。

**Step 6：小批次建立。** 先建 1–3 支，檢查位置、長度與牆類型，再分批進行（每支 `create_wall` 各自一個 Transaction，失敗會丟錯，指示勿自動重試：`CommandExecutor.cs:1260`）。不要一次丟整層。

**Step 7：驗證。** 以 `get_wall_info`／`get_element_info` 讀回幾組牆的位置線座標與長度，對照 `centerlines`；請使用者目視與 CAD 疊圖確認。轉角、T 接、牆端相接的處理見第 5 節。

## 3. 座標系

- `centerlines`／`rawLines` 為 **Revit 內部座標**，公釐；來自 `GetInstanceGeometry()`，已套用 CAD 匯入／連結實例的放置變換（`DwgBeamExecutor.cs:352`；121 行註解「與建樑/建牆使用的專案座標系相同」）。
- **不是共用座標（Shared Coordinates）**，也不是測量點座標。
- 與 `create_wall` 的 `startX/startY/endX/endY`（公釐，`CommandExecutor.cs:1241–1242` 除以 304.8 後直接作為模型 XY）屬同一座標系，所以數值可直接傳遞，不需自行換算——但**欄位名稱不同，需呼叫端自行對應**（Step 4）。
- 若 CAD 實例在 Revit 中被移動、旋轉過，輸出已含該變換；反過來，若使用者預期的是共用座標下的位置，需自行換算（待查證：本文未驗證共用座標與內部座標不同的專案）。

## 4. 辨識規則與門檻（取自程式碼）

依據：`MCP/Core/DwgBeamExecutor.cs` `ExtractBeamCenterLines`（378–475）與 `CollectLayerLines`（337–376）。

- **來源線段**：只收圖層名稱完全相符、且型別為 `Line` 或 `PolyLine`（多段線拆成逐段直線，零長段被過濾）的幾何。其他曲線型別（例如弧）**不會被收集**。
- **兩線視為一對的條件**（逐項皆須成立）：
  - 方向夾角：兩線單位向量的 `|內積| ≥ 0.95`（小於 0.95 即略過；約等於夾角在 18° 內）。
  - 垂直距離：`≥ 100 mm`（`dist < 100` 略過），且必須 `< 2000 mm`（見下方說明）。
  - 沿線方向的重疊長度 `> 300 mm`。
- **配對方式**：依線段順序，每條線取「符合條件且距離最近」的一條，已配對的線不再使用（貪婪式）。
- **中心線端點**：取兩線沿線方向重疊區間的兩端，再移到兩線正中。
- **`width_mm`**：兩線的垂直距離（以第二條線起點到第一條線的垂直距離計，`DwgBeamExecutor.cs:410`；兩線不完全平行時為近似值，內積門檻 0.95 允許兩線相差約 18°）。
- **X／Y 向旗標**：只用來分類計數（`xAlignedCount`／`yAlignedCount`／`otherCount`），**不是過濾條件**；斜向的線只要符合配對條件也會被配出來。
- **程式碼與 §3.6 的出入（以程式碼為準）**：程式碼先寫了 `dist > 2500 mm` 的排除，但候選的初始上限 `bestDist` 是 `2000 mm` 且比較用嚴格小於（`DwgBeamExecutor.cs:397、412、427`），所以**實際有效寬度範圍為 100 ≤ 寬 < 2000 mm**，2500 這個數字實際不會生效。`domain/dwg-beam-import.md` §3.6 的「寬度範圍 100–2500mm」已據此修正。

## 5. 辨識限制與注意事項

來自程式碼可證實者：
- 貪婪式最近配對：圖面上有三條以上互相接近的平行線（例如牆旁還有其他線）時，結果取決於線段順序，可能誤配（程式碼行為；實際發生機率待實測）。
- 不處理牆與牆的相交：每一對線各自產出一條中心線，端點是重疊區間的兩端；轉角、T 接處不會自動延伸或修剪。`create_wall` 建出的牆在轉角需要使用者檢查是否相接。
- 只取直線：弧牆的線不會被收集。
- 一條 `Line` 只會配對一次，因此一道牆兩側各被不同牆共用的線（例如一條線同時是兩道牆的邊）只會屬於其中一道。

來自提案者實測、本文未獨立驗證：
- 柱外框等封閉矩形可能被誤配成「很寬的」中心線；L／ㄈ 形多段線轉角處每段中心線會短少半個厚度。

## 6. 不適用情境（程式碼明確做不到者）

- **曲線牆（弧）**：`CollectLayerLines` 只收 `Line`／`PolyLine`；`create_wall` 也只建直線（`Line.CreateBound`，`CommandExecutor.cs:1251`）。
- **單線牆**（只用一條線代表牆）：辨識需要成對的兩條線，單線沒有配對對象，不會產生中心線。
- **兩線垂直距離 < 100 mm 或 ≥ 2000 mm 的牆**：配不到對（見第 4 節）。
- **帷幕牆、堆疊牆**：`create_wall` 只建基本牆。
- **以填充圖樣（hatch）表示的牆**：辨識只讀線段（`Line`／`PolyLine`）；hatch 不是這類幾何，不會被處理。

## 7. 驗證狀態

- 提案：郭軍廷 @sx89514（issue #150）；其回報在 Revit 2023 可行。
- 維護者：已讀過 `DwgBeamExecutor.cs` 與 `create_wall` 的程式碼並據以撰寫本文，但**尚未在實機 Revit 驗證牆的整條流程**。
- 待辦：以測試模型實測一組雙線牆，確認中心線、牆類型分組、樓層標高與轉角行為，再提升本文版本號。

## 8. 來源與致謝

- 郭軍廷 @sx89514（提案，issue #150）。
- 樑端實作與 `includeGeometry` 選項：見 `domain/dwg-beam-import.md` §3.6。
