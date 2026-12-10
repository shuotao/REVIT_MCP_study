---
name: view-crop-and-section-box-level-locking
description: "以「標高＋偏移(mm)」鎖定立面／剖面裁剪框上下緣與 3D 剖面框上下緣的方法；含套用範圍（目前視圖／所有立面／只限某樓層平面上可見標記的立面）、平面轉 3D 剖面框、以及框選連結模型元素開 3D 剖面框（依連結總變換換算、外擴）。觸發：裁剪框對齊樓層、立面裁剪上下緣、剖面裁剪高度、鎖定標高、3D 剖面框、平轉3D、section box from plan、連結元素剖面框、選取方框連結、crop box to level。"
metadata:
  version: "0.1"
  updated: "2026-12-09"
  references: []
  related:
    - section-datum-adjustment.md
    - detect-range-box.md
    - dependent-view-crop-workflow.md
    - plan-and-room-elevation-view-creation.md
  referenced_by: []
  tags: [crop-box, section-box, level, ProjectElevation, elevation, section, 3d-view, linked-model, transform, 裁剪框, 剖面框, 連結模型]
---

# 裁剪框／3D 剖面框鎖定到標高，與連結元素選取方框

## 1. 目的

- 立面、剖面的裁剪框上下緣手拉既慢又不準 → 以「上緣標高＋偏移、下緣標高＋偏移」精確鎖定。
- 3D 剖面框同理，且可直接由平面圖的裁剪範圍產生。
- 原生「選取方框」不接受連結模型元素（選到的是另一文件的 Reference）→ 自行換算後開 3D 剖面框。

## 2. 共通座標規則（最重要）

- 標高高程一律用 **`Level.ProjectElevation`**（相對專案內部原點），因為 CropBox 與 SectionBox 都在內部座標。**不可用 `Level.Elevation`**——它依標高類型的高程基準，可能與內部座標相差數公尺。
- 上緣 Z = 上標高 + 上偏移；下緣 Z = 下標高 + 下偏移；偏移單位 mm，空白 = 0、可負值、非數字報錯並指出欄位。
- 上緣須高於下緣至少 1 mm，否則報錯、不寫入。
- 世界 Z → 框局部座標：`local = worldZ − box.Transform.Origin.Z`（僅在框的「上方向」等於世界 Z 時成立，見下）。

## 3. 立面／剖面裁剪框鎖定

### 3.1 前置判斷（逐視圖，不符即略過並記原因）

1. 是視圖樣板 → 略過。
2. `VIEWER_VOLUME_OF_INTEREST_CROP` 指定了範圍框 → 略過（「裁剪框由範圍框控制」），不偷改範圍框。
3. `CropBox.Transform.BasisY.Z ≈ 1`（局部 Y 沿世界 Z，即垂直視圖）→ 才處理；否則略過。

### 3.2 寫入

保留 CropBox 的 Transform 與 X、Z（左右、深度）不變，只換 Y 範圍為局部上下緣；`CropBoxActive = true` 後寫回 `CropBox`。

### 3.3 套用範圍

| 範圍 | 取得方式 |
|---|---|
| 目前視圖 | 須為立面或剖面 |
| 所有立面 | 所有非樣板 `ViewSection` 且 ViewType=Elevation |
| 本樓層平面上的立面 | 在目前平面以 `FilteredElementCollector(doc, planId)` 收集**可見的** `ElevationMarker`，逐一 `GetViewId(i)`（跳過 Invalid、去重）——多樓層專案可讓各層立面分別鎖 F1–F2、F2–F3 |

一個 Transaction、每張視圖一個 SubTransaction；單張失敗只略過該張。回報「已調整 N 張、略過 M 張（原因）」。

## 4. 3D 剖面框

- **平面轉 3D**：從目前平面的 `CropBox` 複製 Transform 與 XY，只換 Z 為上下緣（須 `BasisZ.Z ≈ 1`，否則報「範圍框不是水平放置」）；建立等角 3D 視圖（取第一個 ThreeDimensional 的 ViewFamilyType），`SetSectionBox` + `IsSectionBoxActive = true`，並切換為作用中視圖。
  - 「暫存」模式：重用固定名稱的暫存 3D 視圖（覆寫）。
  - 「另存」模式：命名 `3D-{平面名}`，撞名加 ` (2)`、` (3)`。
- **鎖現有 3D 剖面框**：保留其平面範圍，只換上下緣。
- **全局**：若剖面框開著則關閉，再縮放至全部。

## 5. 連結元素選取方框

1. 讀取事先選取的本專案元素（一併框入）。
2. 讓使用者以 `ObjectType.LinkedElement` 多選連結元素；取消且沒有事先選取時結束。
3. 每個連結元素：`linkInstance.GetLinkDocument().GetElement(ref.LinkedElementId).get_BoundingBox(None)`；以 `linkInstance.GetTotalTransform().Multiply(bbox.Transform)` 變換 **8 個角點**（不是只變換 Min/Max——連結有旋轉時兩點會框錯）。
4. 所有角點取聯集成世界軸向方框，各面外擴（預設 300 mm，可改）。沒有任何邊界框時報錯。
5. 目前是非樣板、非透視的 3D 視圖就直接套用；否則找固定名稱的暫存 3D 視圖，沒有就建立。單一 Transaction：`SetSectionBox` + 啟用。
6. 切到該視圖並縮放到方框。

## 6. 邊界情況

| 情況 | 處理 |
|---|---|
| 上緣 ≤ 下緣 | 報錯，不寫入 |
| 視圖裁剪由範圍框控制 | 略過，原因寫出範圍框名 |
| 非垂直視圖（例如傾斜剖面） | 略過 |
| 目前不是平面卻要平轉 3D | 報錯 |
| 連結已卸載（無 LinkDocument） | 該選取略過 |
| 互動視窗為非強制回應 | 所有寫入須經外部事件送進 API context；處理中再按不疊加（避免雙擊執行兩次） |

## 7. 驗證方式

- 純邏輯（偏移解析、Z 帶計算與反向報錯、局部帶換算、垂直／水平判斷、角點、聯集、外擴、命名去重）應有離線單元測試。
- 寫入後讀回 CropBox／SectionBox，確認局部 Y（立面）或 Z（3D）範圍 = 預期 − Origin.Z。
- 對「標高類型高程基準 ≠ 內部原點」的模型抽測一次，確認沒有整體偏移。

## 8. 與現有 MCP 工具的關係

| 步驟 | 現有工具 | 備註 |
|---|---|---|
| 讀標高 | `get_all_levels` | 需確認回傳的是否為 ProjectElevation |
| 讀裁剪框與範圍框指定 | †（上游無此工具） | |
| 平移裁剪框 | `shift_view_cropbox` | 只平移，不鎖標高 |
| 裁剪框對齊元素 | `align_view_cropbox_to_element` | |
| 剖面基準／裁剪調整 | `adjust_section_datums` | 見 `section-datum-adjustment.md` |
| 立面／剖面裁剪上下緣鎖標高（含「本樓層平面上的立面」範圍） | †（上游無此工具） | 建議 dryRun 預設 |
| 3D 剖面框直接設值 | `set_section_box`（世界座標 mm 或相對位移） | 可由呼叫端以 ProjectElevation 算好 Z 後呼叫 |
| 3D 剖面框對齊元素 | `set_3d_section_box` | 本專案元素；連結元素未說明支援 |
| 平面裁剪轉 3D 剖面框 | †（上游無此工具） | |
| 連結元素選取方框 | `query_linked_elements`（座標已套連結 Transform）＋ `set_section_box` | 可組合；互動點選版 †（上游無此工具） |
| 範圍框指定 | `set_scope_box_for_views`；範圍框清單 †（上游無此工具） | 被範圍框控制的視圖應改範圍框，見 `detect-range-box.md` |
