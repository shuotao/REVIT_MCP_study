---
name: pdf-plan-to-model
description: "PDF 平面圖轉 Revit 一整層的 SOP：AI 在對話裡讀 PDF 寫成 plan_data.json（mm），疊回 PDF 檢查（plan_data_overlay.py），preview_plan_data 對類型與風險，使用者確認後 create_floor_from_plan_data 一次建好軸網、柱、牆、門窗、樓板、房間（整層一個復原步驟）。當使用者提到 PDF 建模、PDF 平面轉 Revit、平面圖翻模、plan_data、plan_data.json、疊圖預覽、preview_plan_data、create_floor_from_plan_data 時觸發。"
metadata:
  version: "0.1"
  updated: "2026-12-22"
  created: "2026-12-16"
  contributors:
    - "jw1210"
  references:
    - "MCP/Core/PlanData/PlanDataPrepare.cs"
    - "MCP/Core/Commands/CommandExecutor.PlanData.cs"
    - "MCP-Server/src/tools/exp-plan-data-tools.ts"
    - "scripts/plan_data/plan_data.schema.json"
    - "scripts/plan_data/plan_data_overlay.py"
    - "tests/RevitMCP.Tests.PlanData/Program.cs"
  related:
    - dwg-double-line-wall-extraction.md
    - room-boundary.md
    - session-context-guard.md
  referenced_by: []
  tags: [PDF, 平面圖, 翻模, plan_data, 疊圖, overlay, preview_plan_data, create_floor_from_plan_data, 牆, 門窗, 房間]
---

# PDF 平面圖轉 Revit（plan_data）

> 本文件對應的工具目前為實驗性（未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1）。2026-12-22 自 @jw1210 的 fork 收編。下文「驗證狀態」與第 7 節的測試結果為**作者自述**，本專案收編時另行重跑了整理規則單元測試與工具契約測試。

把一張 PDF 平面圖變成 Revit 的一整層。AI 負責「讀圖、寫數字」，程式負責「檢查、建模」，中間有兩道關卡給人看：疊圖預覽、類型確認。

> **驗證狀態**（2026-12-16）：整理規則有單元測試（`tests/RevitMCP.Tests.PlanData`，59 項）；疊圖程式有自我測試與差異測試；工具定義有契約測試；Revit 2024、2025 編譯通過。**尚未在 Revit 實機建過一整層**——窗台高、牆中心線、單件失敗只略過該件、Ctrl+Z 一次撤銷整層，都還沒實機確認。實測結果補在第 7 節。

## 目錄

1. 適用與不適用
2. 紅線
3. 流程（六步）
4. 讀圖寫 JSON 的規則
5. 工具會自動做的整理
6. 建模時的行為
7. 驗證紀錄
8. 依據

## 1. 適用與不適用

- 適用：一張樓層平面圖（建築平面、施工平面），要在 Revit 建出軸網、柱、牆、門窗、樓板、房間的**初步模型**。
- 不適用：
  - 有 DWG 可用時——改用 DWG 系列工具（`domain/dwg-*.md`），DWG 的座標是準的，PDF 是讀出來的。
  - 剖面、立面、詳圖、結構配筋。
  - 斜牆、弧牆：目前只建直線牆，弧牆要拆成直線段或建完手動改。
  - 多樓層：一次一層，每層各一份 JSON。

## 2. 紅線

1. **PDF 只在 AI 對話裡讀。** 不送第三方 OCR、轉檔網站、其他 AI 服務。含業主資料、報價、未公開標案的圖，讀之前先問使用者。
2. **類型不靠猜。** 圖上代號（例：`EXT_200`）只照 `type_map` 或專案裡**完全同名**的類型對；對不到就整批不建。`preview_plan_data` 列的「厚度最接近」只是建議，要使用者選過、寫進 `type_map` 才算數。原因：只看厚度換類型，可能把有基礎、有面層的牆換上去，量和面積全錯。
3. **只收公釐（mm）。** 寫公尺、英吋直接拒收，不換算。
4. **不建樓層。** 樓層名稱對不到就報錯並列出現有樓層。
5. **先看疊圖、再預覽、最後才建。** `create_floor_from_plan_data` 的 `dryRun` 預設是 `true`；改 `false` 前要使用者明確同意。
6. **公開 repo 不放案子的東西。** 真實案子的 PDF、`plan_data.json`、疊圖 PNG 放案子資料夾，不放進這個 repo。`scripts/plan_data/sample_plan_data.json` 是自己畫的範例。

## 3. 流程（六步）

| 步 | 做什麼 | 誰 | 工具 |
| :-- | :-- | :-- | :-- |
| 0 | 確認 PDF 是向量還是掃描、哪一頁、比例尺、要建哪個樓層；敏感資料先問 | AI 問、使用者答 | — |
| 1 | 讀圖，寫 `plan_data.json`（含 `pdf_calibration`） | AI | 讀 PDF |
| 2 | 疊圖預覽：把 JSON 畫回 PDF 那頁，看比例、看可疑牆 | AI 跑、使用者看 | `scripts/plan_data/plan_data_overlay.py` |
| 3 | 對類型與風險 | AI 跑、使用者選類型 | `preview_plan_data` |
| 4 | 建模 | 使用者同意後 AI 跑 | `create_floor_from_plan_data`（`dryRun: false`） |
| 5 | 讀回核對：略過清單、窗台高、房間面積差 | AI 報、使用者看 | 回傳值 |

### 第 2 步：疊圖預覽

```powershell
python -I scripts\plan_data\plan_data_overlay.py <plan_data.json> <plan.pdf> --out <overlay.png>
```

- 第一行印出**推算比例**（例：`scale 1:100.0`）。跟圖上標的比例不合，就是 `pdf_calibration` 兩個點取錯，先修這裡，後面都不用看。
- 向量 PDF：每道牆的兩個牆面（中心線 ± 半厚）會去找圖上平行、重疊、距離在 `--tol`（預設 30 mm）內的線；**兩面都找不到**的牆列為可疑，圖上用黃色標出。這只是「這裡沒畫線」的提示，不代表一定錯（例：牆用填色畫、沒有邊線）。
- 掃描 PDF：沒有向量線，自動檢查會跳過，只能靠眼睛比對圖。
- 圖例：紅＝牆（半透明是牆厚）、橘＝推測（`inferred`）、藍＝軸線、紫＝柱、綠＝門窗與房間名、灰虛線＝樓板外框。
- 自我測試：`python -I scripts\plan_data\plan_data_overlay.py --selftest`（含差異測試：故意偏 500 mm 的牆必須被抓到）。

### 第 3 步：preview_plan_data

看三樣：

1. `unresolvedTypes` 要是空的。不是空的，把 `suggestions` 給使用者選，選定的寫進 JSON 的 `type_map`，再預覽一次。
2. `risks` 逐條念給使用者聽：預設牆高、收點、T 形接頭、略過的項目、推測構件與它的算式、尺寸衝突、沒寫窗台高的窗。
3. `level`：用哪個樓層、從哪裡決定的（`source`）。

### 第 5 步：讀回核對

- `skipped`：哪幾件沒建、Revit 給的原因。單件失敗只略過那一件，其他照建。
- `windows`：`requestedSillMm` 對 `actualSillMm`，不一樣就要查族群。
- `rooms`：`modelAreaM2` 對 `drawingAreaM2`。`enclosed: false` 代表房間沒有被牆圍起來（多半是牆沒接上）。
- 不滿意：在 Revit 按**一次** Ctrl+Z，整層撤銷（復原步驟名稱「PDF 平面建模：樓層名」）。

## 4. 讀圖寫 JSON 的規則

完整欄位見 `scripts/plan_data/plan_data.schema.json`，範例見 `scripts/plan_data/sample_plan_data.json`。重點：

- **座標系**：單位 mm；原點取一個軸線交點（建議 A/1）；x 向右、y 向上。JSON 的 (0,0) 會落在 **Revit 專案的內部原點**——專案若已有共用座標或其他模型，建之前要確認原點對不對得上。
- **牆寫中心線**：`p1`、`p2` 是牆中心線兩端；`thickness_mm` 寫圖上量到的厚度（只拿來建議類型，不拿來選類型）。
- **門窗**：`offset_from_p1_mm` 是宿主牆 `p1` 到門窗**中心**的距離；窗要寫 `sill_height_mm`（圖上沒標就問，或標 `inferred` 並在 `note` 寫依據）。
- **讀不清楚的照實標**：猜的構件加 `"inferred": true`，`note` 寫推算過程（例：`"6000-2400=3600"`）；圖面自相矛盾的地方寫進 `conflicts`（例：總尺寸與分段和不符）。不確定的不要硬寫成確定值。
- **校準點**：`pdf_calibration.points` 寫兩個軸線交點在 PDF 上的座標（點，原點左上、y 向下）與在模型的座標（mm）。兩點離越遠越準，建議取對角。
- **類型**：圖上有代號就寫代號，在 `type_map` 寫代號 → Revit 類型全名（`族群: 類型`）。不知道 Revit 的類型名稱，就先留代號、讓第 3 步的預覽列出來。

## 5. 工具會自動做的整理

`preview_plan_data` 與 `create_floor_from_plan_data` 用同一套整理（`MCP/Core/PlanData/PlanDataPrepare.cs`），順序：

1. `skip_inferred: true` 時，先拿掉所有推測構件（略過原因保留 `note`）。
2. 拿掉短於 `min_wall_mm`（預設 50）的牆。
3. **收點**：相距 `snap_mm`（預設 15）內的牆端點合成一點（取平均）。
4. **T 形接頭**：落單的牆端點，若在另一道牆線段**中間**、距離 ≤ `snap_mm`，移到那道牆的中心線上；被接的那道牆不動。端點在另一道牆的**延長線**上（超出它的端點）不算。
5. 收點後再檢查一次短牆。
6. 柱中心靠近牆端點時收到端點上。
7. 樓板外框：點收到牆端點、去掉重複點與首尾重複，少於 3 點的外框拿掉，統一成逆時針。
8. 門窗綁宿主牆：宿主牆不存在或太短（≤ 60 mm）就略過；位置超出牆長 ±300 mm 略過；稍微超出的夾回牆內 30 mm 並記一筆；門窗中心 ± 半寬超出牆的兩端只記一筆。
9. 軸線名稱重複或長度不到 100 mm 的拿掉。
10. 什麼都建不出來、或有房間卻沒有牆，直接報錯。

每一件被移動、合併、略過的，都會出現在回傳的 `risks` 或 `dropped`。

## 6. 建模時的行為

- 整層包在一個 `TransactionGroup`，最後合成一個復原步驟；每一件構件各自一筆 `Transaction`。
- 每筆交易掛失敗處理器：Revit 警告收下來（回傳 `revitWarnings`）、不跳視窗；**錯誤只回滾那一件**，記進 `skipped`，其他照建。一件都沒建成就整組回滾。
- 建的順序：啟用族群類型 → 牆 → 柱 → 軸線 → 樓板 → 門窗 → 房間 → 房間標籤。
- 牆：定位線設為牆中心線（`WALL_KEY_REF_PARAM` = 0，與 `create_wall` 相同），`Mark` 寫 JSON 的 id。
- 柱：有 `top_level` 就把柱頂接到那個樓層；沒有就用「本層＋`height_mm`（或整層牆高）」。
- 窗：放在「樓層高程＋窗台高」，再寫 `INSTANCE_SILL_HEIGHT_PARAM`；窗台高參數不能寫的族群，該窗略過並說明原因。沒寫 `sill_height_mm` 的窗，程式不設窗台高、插入點在樓層高程，實際窗台高由 Revit 放置決定（**尚未實測，可能是 0**），建完照讀回值報告。所以窗一律建議寫 `sill_height_mm`。
- 房間標籤：放在該樓層第一張非樣板的樓層平面；沒有這種視圖就不放標籤。
- 已有同名軸線的不重建，記進 `skipped`。
- 類型有任何一個對不到，`create_floor_from_plan_data` 整批拒絕，不會建一半。

## 7. 驗證紀錄

| 日期 | 範圍 | 結果 |
| :-- | :-- | :-- |
| 2026-12-16 | 整理規則單元測試（`tests/RevitMCP.Tests.PlanData`，Release.R24） | 59/59 通過；6 個刻意改壞的版本全部被測試抓到 |
| 2026-12-16 | 疊圖程式 `--selftest`，以及用範例 JSON 配自畫的 1:100 向量 PDF | 比例讀成 1:100.0；對得上的 0 支可疑；東側牆故意偏 300 mm 時抓到 W2 |
| 2026-12-16 | 工具契約測試（`npm run test:plan-data-contract`） | 通過 |
| 2026-12-16 | 編譯 Release.R24、Release.R25 | 0 error，新檔沒有 CS0618 |
| — | Revit 實機：建範例一整層、窗台高讀回、單件失敗只略過、Ctrl+Z 整層撤銷、牆中心線位置 | **[待補]** |

## 8. 依據

- 整理規則：`MCP/Core/PlanData/PlanDataPrepare.cs`、`MCP/Core/PlanData/PlanDataModel.cs`
- Revit 端：`MCP/Core/Commands/CommandExecutor.PlanData.cs`
- 工具定義：`MCP-Server/src/tools/exp-plan-data-tools.ts`；契約測試 `MCP-Server/scripts/test-plan-data-contract.mjs`
- 格式與疊圖：`scripts/plan_data/`
- 這套流程由 @jw1210 開發（作者自述：參考一份來源不明、沒有授權聲明的分享包的**構想**重寫，程式與文字都沒有照抄）。
