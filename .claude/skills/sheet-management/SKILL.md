---
name: sheet-management
description: "圖紙與視圖埠管理：批次建立圖紙、自動修正圖號衝突、語義化重新排序、依網格裁剪建立從屬視圖。觸發條件：使用者提到圖紙、圖號、titleblock、viewport、renumber、重新編號、從屬視圖、dependent view、分區出圖、網格裁剪、視圖放圖紙、批次放視埠、出圖預排、view to sheet。工具：get_all_sheets、get_titleblocks、create_sheets、auto_renumber_sheets、get_viewport_map、calculate_grid_bounds、create_dependent_views、create_sheet_with_views、arrange_viewports_on_sheet、get_sheet_viewport_details。"
---

# 圖紙與視圖埠管理

## Available Tools

| 工具 | 用途 |
|------|------|
| `get_all_sheets` | 列出所有圖紙的編號與名稱 |
| `get_titleblocks` | 列出可用的圖框族群類型 |
| `create_sheets` | 批次建立圖紙（指定圖框） |
| `auto_renumber_sheets` | 修正 `-1` 後綴衝突 + 語義化排序 |
| `get_viewport_map` | 取得視圖與圖紙的對應關係 |
| `calculate_grid_bounds` | 依網格交會計算裁剪範圍 |
| `create_dependent_views` | 建立從屬視圖並設定裁剪框 |

## Workflow 1：批次建立圖紙

1. `get_titleblocks` → 記下 `titleBlockId`
2. `get_all_sheets` → 確認沒有圖號衝突
3. `create_sheets` 帶入 `titleBlockId` + 圖紙陣列 `[{number, name}]`

## Workflow 2：修正圖紙編號

1. `get_all_sheets` → 找出有 `-1` 後綴的圖紙
2. `auto_renumber_sheets` → 執行：
   - 第 0 階段：回復 `_MCPFIX` 殘留
   - 連鎖位移：來源 → 目標，被位移的 → 下一個可用號碼
   - 語義排序：依 `(一)/(二)/(三)` 或 `(1/3)/(2/3)/(3/3)` 在連續號碼組內排序
   - 兩段式執行：暫時名稱 → 最終名稱（避免衝突）

## Workflow 3：依網格裁剪建立從屬視圖

1. `calculate_grid_bounds` 指定網格名稱（`xGrids`、`yGrids`）+ `offset_mm`
2. `create_dependent_views` 帶入母視圖 ID + 上一步的裁剪範圍
3. 系統自動命名：`{母視圖名稱}-1`、`{母視圖名稱}-2`...

### 網格裁剪邏輯
- 同軸 2 條網格 → 以其座標為範圍 ± 偏移量
- 同軸 1 條網格 → 中心 ± 偏移量（容差模式）
- Z 軸設定極大值（-100m 到 +100m）確保涵蓋所有範圍

## Naming Convention

```
[專業代碼]-[圖紙類型][流水號]
範例：ARB-D0408（建築-詳圖-0408）
```

## Reference

## Workflow 4：視圖批次放置到圖紙（預排計畫）

方法定義見 `domain/view-to-sheet-placement-plan.md`（輕量輸入、篩選與自然排序、「一視圖一圖紙」不變式、配對不猜、版面計算、單一交易放置）。單張圖紙內排列繪圖視圖用 `viewport-arrangement`；已放置視埠對齊錨點用 `align-views-on-sheets`；依剖面編號自動排版見 `domain/auto-sheet-layout.md`。

### 工具可用性
- 建立預排計畫、無痕量測視圖外框、計畫 Excel 往返、把視圖放到**既有**圖紙：目前無工具；計畫在對話中建立，既有圖紙請在 Revit 手動放置或依 domain 實作。
- `create_sheet_with_views` 建立**新**圖紙並放入視圖（支援 `dryRun`）。
- `arrange_viewports_on_sheet` 只處理單張圖紙上的繪圖視圖。

### 流程
1. 確認 Revit MCP 連線；以 `get_active_view`、`get_project_info` 重新錨定。
2. 輕量輸入：`get_all_views`、`get_all_sheets`、`get_titleblocks`、`get_viewport_map`（哪些視圖已放置）。
3. 依 domain 建立計畫：篩選、自然排序、配對不猜，列成表（圖號／圖名、視圖順序、比例、狀態：新增／已在此圖紙／衝突），使用者明確確認；無法配對的保持未指派。
4. 放置：新圖紙先 `create_sheet_with_views`（`dryRun: true`）看結果，再 `dryRun: false`；單張圖紙的繪圖視圖用 `arrange_viewports_on_sheet`；既有圖紙的其他視圖類型目前無工具。
5. 位置與圖名（選用）：`position_viewports_on_sheet` 依錨點定位；`move_viewport_titles`（`mode: below-view-center`，先 `dryRun: true`）或 `set_viewport_title_position` 讓圖名置中。
6. 依 domain 第 10 節驗證：`get_sheet_viewport_details`（中心與外框在圖框內、數量等於計畫）與 `get_viewport_map`（每個視圖在計畫的圖紙上），不以「沒有例外」當作成功。

### 安全
- 計畫確認前不寫入；工具支援 dry-run 時一律先跑。
- 不自動儲存專案；寫入依序執行。

詳見 `domain/sheet-viewport-management.md`、`domain/dependent-view-crop-workflow.md` 和 `domain/view-to-sheet-placement-plan.md`。
