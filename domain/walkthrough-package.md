---
name: walkthrough-package
description: "建築走動展示交付包 SOP：在 Revit 排好 WALK-01、WALK-02… 透視相機站點（可手動排站，也可用 create_camera_stations 讓 AI 直接從零建立），匯出沿路徑逐格影格、平面圖與剖面圖（含像素對位）、glTF 3D 模型、逐格深度圖與離線網頁，讓影片、平面、剖面、3D 四視窗連動拖曳講解；並可把網頁站點編輯模式調整過的站點整批寫回 Revit。涵蓋排站規則、AI 直接建站、四步驟匯出流程、視角校準、站點微調與回寫、深度圖匯出（AI 風格化前置）、跨樓層與效能限制、第二階段 AI 風格化接口。觸發於走動展示、漫遊、walkthrough、相機路徑、四視窗連動、建立相機站點、create_camera_stations、影格匯出、glTF 匯出、站點回寫、apply_camera_stations、深度圖、depth map、export_walkthrough_depth。"
metadata:
  version: "1.3"
  updated: "2026-09-20"
  references:
    - "Autodesk Revit API Developer's Guide — View3D（透視視圖裁剪框為以眼點為頂點的角錐體）"
    - "https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html"
  related:
    - sheet-viewport-management.md
    - tool-capability-boundary.md
  referenced_by: []
  tags: [walkthrough, 走動展示, 漫遊, 相機路徑, camera, perspective, glTF, 影格, Revit, create_camera_stations]
---

# 建築走動展示交付包 SOP

> 本文件對應的工具目前為實驗性（未經本專案 Revit 實機驗證；需 REVIT_MCP_EXPERIMENTAL=1）。文中「已驗證」「實機」等字樣為作者自述。
> 本版刪除原文中依賴離線網頁檢視器的章節（網頁操作）與 `export_walkthrough_depth`（依賴外部 Node 腳本，未收編）。

把 Revit 裡排好的相機站點，匯出成一個走動展示交付包資料夾：沿路徑的逐格影格、平面圖與剖面圖（含像素對位）、glTF 模型與 manifest.json／data.js。

- 對應工具：（排站可用 `create_camera_stations` 讓 AI 直接建立，見第 1 節「由 AI 直接建站」）`get_camera_stations` → `export_walkthrough_package` → `export_walkthrough_frames` → `export_model_gltf`；站點微調回寫另有 `apply_camera_stations`（見第 3 節），深度圖匯出另有 `export_walkthrough_depth`（見第 4 節）。
- 對應實作：`MCP/Core/Commands/CommandExecutor.Walkthrough.cs`、`MCP/Core/Walkthrough/*.cs`。
- 本專案不附離線網頁檢視器與其資料契約文件；交付包只含資料（manifest.json、data.js）與圖片。


---

## 1. 排站規則（在 Revit 裡先做好）

| # | 規則 | 為什麼 |
|---|---|---|
| 1 | 每站建一個 3D 視圖，命名 `WALK-01`、`WALK-02`…（前綴加數字，不跳號） | 工具依數字排序；改順序＝改名 |
| 2 | 一定要是**透視**視圖（用「相機」工具放，或 3D 視圖切換為透視） | 等角視圖沒有眼點與視角，會被略過 |
| 3 | 各站眼高建議一致（樓板面 +1.55 m），必要時可不一致（樓梯、坡道、看挑空的站本來就該變） | 平路上下晃是缺陷；樓梯/坡道/挑空的眼高變化是真實的，硬拉平反而失真 |
| 4 | 各站裁剪區域大小與比例相同：先做好 `WALK-01`，其餘站「複製視圖再改方向」，建議 16:9 | 所有影格共用同一個視角；各站視角不同會讓 3D 與影格對不上 |
| 5 | 直線段每 5–8 m 一站，**轉角前後各放一站** | 轉角只放一站，路徑會切內角 |
| 6 | 第一階段請排在**同一樓層** | 平面視窗只有一張平面圖；跨層請拆成兩包 |
| 7 | 在 `WALK-01` 把視覺樣式（著色或寫實）、陰影、剖面框、隱藏類別調到最終狀態 | 影格用的暫存視圖複製自第一站 |
| 8 | 另外準備一個平面視圖（裁剪框框住走動範圍）與一個剖面視圖，記下視圖名稱 | 匯出時用名稱指定 |
| 9 | 排完存檔 | 交付包預設放在專案檔同一個資料夾 |

建議單段 8–15 站。每段預設 24 格，10 站約 217 格。

### 由 AI 直接建站（`create_camera_stations`）

上面 9 條規則預設使用者已經在 Revit 裡手動排好站。若專案還沒有任何站點（例如全新專案、或使用者直接說「幫我排幾個人視高的相機站點」），AI 可以改用 `create_camera_stations` 從零建立，不需要使用者先手動放相機：

- **輸入**：每站給眼點 `eye`（公尺）＋朝向（`target` 目標點或 `fwd` 方向向量，二擇一）；`name` 不給就依 `stationPrefix`／`startNumber` 自動編號（`WALK-01`、`WALK-02`…，符合規則 1 的命名格式）。
- **眼高預設**：本工具不自動加眼高，`eye.z` 就是最終相機高度——請依規則 3 自行算好（樓板面 +1.55 m 是常見基準，樓梯／坡道／挑空可依實際高程給不同值）。
- **視角預設**：`fovYDeg=50`、`aspect≈16:9`（1.7778），對應規則 4「各站視角一致」——批次建立時所有站點會套用同一組 FOV，天生滿足這條規則，不需要再手動複製視圖對齊。
- **與手動排站的關係**：`create_camera_stations` 建立的視圖與手動用「相機」工具放的站點是同一種東西（`View3D`、`IsPerspective=true`、名稱符合前綴＋數字），兩者可以混用——例如 AI 先批次建一輪初稿，使用者再手動微調個別站點，或用第 3 節的 `apply_camera_stations` 整批回寫。
- **`copySettingsFromViewName`**：若專案已有一個調好視覺樣式（著色/寫實、陰影、隱藏類別）的 3D 視圖，指定它可以讓新站沿用同一套顯示設定，呼應規則 7；不指定則用預設 3D 視圖類型新建，仍要事後手動調整顯示設定。
- **`overwrite`**：預設 `false`，同名視圖已存在時略過並在 `skipped` 附原因，不會誤改使用者已經調好的站點；確認要用新座標覆蓋既有站點才設 `true`。
- **建完務必接著跑**：`create_camera_stations` 只建立/改寫相機，**不會**自動檢查間距、跳號、跨層——建完第一件事永遠是回到步驟 1 的 `get_camera_stations`，走一次完整的 warnings 檢查清單，再進步驟 2 的匯出流程。

---

## 2. 匯出流程（四步，逐步確認）

### 步驟 1：檢查站點 `get_camera_stations`

先看回傳的 `warnings`，常見訊息與處理：

| warnings 內容 | 處理 |
|---|---|
| 不是透視視圖 | 用相機工具重建該站，或切換為透視 |
| 各站垂直視角不一致 | 回到規則 4，把各站裁剪區域設成一樣大 |
| 各站眼高差 N m | 平路就統一眼點高度；樓梯、坡道、挑空的高低差是正常的，可忽略 |
| 站號跳號 | 確認沒有漏站，或重新命名 |
| 相距超過 15 m | 中間補站 |
| 裁剪區域未置中 | 重設相機 |

> AI 協作斷點：把站數、路徑概略長度與 warnings 複述給使用者，確認後再進下一步。

### 步驟 2：建立交付包 `export_walkthrough_package`

必填 `planViewName`，建議填 `sectionViewName`。會產生：

```text
WalkPackage_YYYYMMDD_HHMM/
  plan.png  section.png    匯出時暫時關閉裁剪框線與註解裁剪，讓圖邊界等於裁剪框
  manifest.json  data.js   路徑、相機、平面與剖面的像素對位
```

這一步還沒有影格與 3D 模型，這是正常的；本專案不附離線網頁檢視器，warnings 會說明沒有 index.html。

### 步驟 3：逐格匯出影格 `export_walkthrough_frames`

- 預設一次跑完：MCP server 每 24 格送一批給 Revit，直到完成。
- **Revit 在匯出期間會暫時沒有回應**；每格約數秒，200 格可能要 10 分鐘以上。進度寫在 `%APPDATA%\RevitMCP\Logs\RevitMCP_日期.log`。
- 中斷後用 `startIndex` 續跑，已完成的格不會重做。
- 匯出時會建立暫存視圖 `WalkRender_時間戳`，全部完成後自動刪除；中途失敗會保留供續跑。
- 每一批（而非每一格）留下一筆復原紀錄；單批最多跑 4 分鐘，超過就自動分到下一批。

### 步驟 4：匯出 3D 模型 `export_model_gltf`

- 預設沿用第一站視圖的可見性（隱藏的類別不會匯出），暫時切成等角並關閉裁剪後匯出。
- 只有材質顏色與透明度，**沒有貼圖**。3D 視窗的角色是定位與講解；寫實畫面看影格視窗。
- **預設 `bounds="path"`：依交付包的相機路徑自動算出剖面框**（水平外擴 `marginMeters` 預設 25 m、垂直 `belowMeters` 2.5 m／`aboveMeters` 8 m），只匯出走動看得到的範圍。這是大模型的標準解法——用**空間裁切**換取**類別完整**，門窗、帷幕牆、家具全部保留。挑空或大廳可調大 `aboveMeters`；模型仍太大就調小 `marginMeters`。
- `bounds="none"` 才會完全沿用來源視圖範圍（舊行為），只在刻意要整棟模型時使用。

> 🔴 **撞到三角面上限時不要改用「只含部分類別」的來源視圖**（例如某個只有樓板與牆的協調視圖）。那確實能壓低面數，但 3D 視窗會變成一堆灰盒子——沒有門窗就看不出開口、沒有家具就分不出室內外，等於讓 3D 視窗失去它唯一的用途。先調 `bounds` 的範圍參數；真的還是太大，才在來源視圖隱藏家具／植栽／機電等**單一類別**，並在回報時明講少了什麼。

---

## 3. 站點微調與回寫（`apply_camera_stations`）

排站當下很難一次到位；更常見的做法是先出一版交付包、用外部工具（例如自備的網頁檢視器）邊看邊調站點，調完再整批寫回 Revit。

### 流程

1. 用外部工具調整站點位置／朝向（本專案不附網頁檢視器）。
2. 把調整結果存成 `stations.json`（每筆 `{name, eye:[x,y,z], fwd:[x,y,z], up:[x,y,z]}`，座標預設為交付包模型座標，即已扣除 `manifest.units.originOffset`）。
3. 呼叫 `apply_camera_stations`，先用預設 `mode="preview"`：只回報每站的 `moveMeters`／`heightDeltaMeters`／`headingDeltaDeg`，**不改動 Revit 模型**。把位移量複述給使用者確認，離譜的位移（例如整段跳到另一個房間）通常代表座標系或站名對錯。
4. 確認合理後，帶 `mode="apply"` 再呼叫一次，才會真的把 `WALK-NN` 視圖的相機方位寫回去。
5. 寫回後**交付包裡的影格與路徑資料是舊的**——相機動了，但已匯出的 PNG 影格還是照舊相機拍的，manifest 也會被標記警告。必須重新執行 `export_walkthrough_package`（重新取樣路徑、重算平面/剖面對位）與 `export_walkthrough_frames`（重出影格），網頁畫面才會跟新相機一致。

### 參數判讀

| 參數 | 判讀 |
|---|---|
| `coordinates` | 提供 `packageDir` 時預設 `"package"`（交付包模型座標，`stations.json` 的原生座標系）；沒有 `packageDir` 就只能用 `"revit"`（Revit 專案座標，公尺，未扣 offset）——手動湊 Revit 座標容易出錯，優先走 `packageDir` 這條路 |
| `createMissing` | 外部編輯一般不會新增站，只調整既有站；只有刻意在 stations.json 多加一個站名才需要 `true`，且需要 Revit 裡至少存在一個既有站點視圖當樣板 |
| `unlockLockedViews` | 站點視圖若曾被鎖定方位（例如手動精修過），預設會略過並在 `warnings` 提示；確認要用 stations.json 覆蓋才開 |

### 眼高不一致的實務判讀（呼應第 1 節規則 3 的修正）

- **平路走動**：眼高忽高忽低是缺陷，代表排站時沒對齊，`get_camera_stations` 的「各站眼高差」warning 要處理。
- **樓梯、坡道、看挑空**：眼高本來就該隨梯級/坡度變化，這種差異是寫實的一部分，不要為了消除 warning 硬拉平——拉平了反而看起來像懸浮。判讀原則：先看站點之間是否有實體高程變化（樓梯、坡道、跳層看挑空），有就允許眼高差；沒有就當缺陷修。

### 已知限制

- 只認透視視圖（`View3D.IsPerspective`）；等角視圖會被略過並記在 `warnings`。
- 一次呼叫只處理 `stations` 陣列裡列出的站；沒列到的站點視圖不受影響。
- `mode="apply"` 是整批一個 `TransactionGroup`，中途失敗會整批復原，不會留下半套修改。

---

## 4. 已知限制與判讀

1. **視角換算**：透視視角由裁剪框推算（manifest `camera.source = cropbox-derived`）。若 3D 與影格邊線有偏移，用校準模式修正一次即可。
2. **平面對位前提**：矩形裁剪框。非矩形裁剪會出 warnings，標記可能偏移。
3. **樓層高程**：`levelElevation` 以專案基準點為準，僅供顯示；若專案基準點高程不為 0，數值與內部座標會差一個常數。
4. **大模型**：三角面超過 200 萬會**提前停止**——注意這代表 glb **不完整且截斷點由收集順序決定**（可能砍掉相機正前方的牆），不是「只是少一點細節」，必須重匯而不是將就。首選解法是步驟 4 的 `bounds="path"` 空間裁切；glTF 超過 150 MB 則不會嵌入網頁（3D 視窗會空白）。
5. **跨樓層**：平面圖只有一張，跨樓層路徑的平面標記僅供參考。

---
