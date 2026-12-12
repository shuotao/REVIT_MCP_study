---
name: rc-wall-volume-takeoff
description: "RC 牆體積（m³）數量計算方法：牆長 × 毛高 - 宿主開口後乘以牆厚，並扣除未接合的樑／柱／樓板重疊；含 RC 類型關鍵字比對、牆高取 Revit 幾何毛高、開口證據、接合狀態判準、跨房間牆體切割分攤、牆面明細與驗證清單。適用於 RC 牆體積、混凝土量、澆置量估算、concrete wall volume takeoff、房間別 RC 牆量。與面積類算量（輕隔間、粉刷）共用報表骨架但規則不可互相套用。"
metadata:
  version: "1.0"
  updated: "2026-12-02"
  references:
    - "Autodesk Revit API: Wall.FindInserts"
    - "Autodesk Revit API: JoinGeometryUtils.AreElementsJoined"
    - "Autodesk Revit API: BooleanOperationsUtils.ExecuteBooleanOperation"
    - "Autodesk Revit API: SpatialElement.GetBoundarySegments"
  related:
    - quantity-takeoff-excel.md
    - revit-partition-takeoff.md
    - room-boundary.md
    - beam-penetration-algorithm.md
    - unjoin-geometry-workflow.md
  referenced_by: []
  tags: [Revit, quantity-takeoff, RC, 混凝土, 牆體積, 體積, 開口, 接合, Join Geometry, 房間分攤, Grid, 數量計算]
---

# RC 牆體積數量計算

## 目的與適用範圍

估算 RC 牆的混凝土體積（單位 m³），並依房間彙整成可稽核的報表。每個數字要能回答：這面牆為何被列為 RC、牆高與開口從哪裡來、跟哪些樑柱板的重疊被扣掉、以及這面牆有多少算在哪個房間。

適用：RC 牆體積、澆置量估算、房間別 RC 牆量。不適用：以面積計量的輕隔間、踢腳、內牆粉刷（見 `quantity-takeoff-excel.md`、`revit-partition-takeoff.md`）；樑柱板本身的體積也不在本文範圍。

## 與 quantity-takeoff-excel 的關係

RC 體積與輕隔間共用 `quantity-takeoff-excel.md` 的報表骨架（可稽核中間資料、保留公式、表尾總計、就地更新、回報警示與備援數量），但**量的單位、牆高來源、開口證據、重複計算的處理都不同，規則不可互相套用**：面積類算量的「牆高＝樓層到上層樓板底」、「開口只認 Door/Window 宿主」、「周長取完成面」在這裡都不成立。共通規則（欄位位址由欄名解析、寫入前備份、回讀驗證）仍以該檔為準。

## 資料契約

先建立可稽核的中間資料，不要直接拼 Excel 列。每面牆至少保留：

```text
WallId, WallType, ThicknessM, LengthM, GrossHeightM, HeightSource, WallAreaM2,
Openings[], JoinedPairs, UnjoinedDeductions[], IgnoredSmallOverlaps[], VolumeM3, NativeVolumeM3,
RoomShares[], GridPosition, PourZone, Warnings[]
```

開口記錄至少保留 `ElementId`、Category、TypeName、WidthM、HeightM 與所屬牆。`UnjoinedDeductions[]` 每筆保留重疊元素的類別、`ElementId` 與扣除體積；`IgnoredSmallOverlaps[]` 保留低於門檻而未扣除的重疊元素類別、`ElementId` 與重疊體積。`NativeVolumeM3` 是 Revit 原生 `體積` 參數，只作對照，不作為計算來源。

## 計算規則

### 1. 體積公式與厚度

`體積 = (牆長 × 牆高 - 開口面積) × 牆厚`，單位 m³。厚度取 `Wall.Width`（型別厚度）；缺厚度的牆不得以任何預設值補，列為缺料並回報。

### 2. 類型篩選是 runtime parameter

預設關鍵字為 RC／混凝土／CONCRETE，執行時可由使用者改寫。英數關鍵字必須落在拉丁字詞邊界上，否則 `RC` 會誤中 `ARCH`、`PORCH`、`SRC`，把非 RC 牆算進混凝土量；中日文關鍵字維持子字串比對。

### 3. 牆高取 Revit 幾何毛高

不套用輕隔間的「樓層到上層樓板底」推算，改取模型裡實際存在的高度：

```text
毛高 = (Revit 牆面積 + 開口面積) / 牆長
```

`面積` 已反映貼附頂／底與斜板；面積不可用時才退回不連續高度或 BoundingBox，並保留 `HeightSource` 標記。

### 4. 異形牆不需要另一套規則

牆高是 `面積 / 牆長` 的平均毛高，輪廓編輯過的牆（山形、斜頂、局部挖空）總體積本來就正確，只是「牆高」欄呈現平均值。不要為了讓牆高看起來整齊而改用名目樓高。

## 開口扣除

RC 牆常被 `牆開口`、`通風格柵開口` 這類一般模型族群切開，只掃 Doors/Windows 會少扣；但凡「牆上宿主族群」就扣，又會把不切牆的壁掛設備誤扣。判準是**同時滿足**：

1. `Wall.FindInserts(true, true, true, true)` 命中；
2. `Host.Id == 本牆`。

非族群的開口元件（Opening／豎井）沒有寬高參數，不得用 BoundingBox 反推尺寸，一律列為人工確認。

## 未接合的樑、柱、樓板重疊要扣掉

牆直接頂到樓板或穿過樑、而兩者沒有 Join Geometry 時，兩個元素各自回報完整體積，同一塊混凝土會被算兩次。判準是**先問接合狀態，再算幾何**：

- `JoinGeometryUtils.AreElementsJoined` 為真 → **跳過，不扣**。Revit 已決定誰保留共用體積：樑贏，則牆的實體（連帶由 `面積` 回推的牆高）本來就已短少；牆贏，則那塊混凝土本來就屬於牆。且接合會讓兩者實體融合（見 `beam-penetration-algorithm.md`），此時量交集並不可靠。
- 未接合 → 以 `BooleanOperationsUtils.ExecuteBooleanOperation(..., Intersect)` 取實際重疊體積並扣除。候選範圍沿用 `unjoin-geometry-workflow.md` 的 BoundingBox 外擴 1 ft ＋ `BoundingBoxIntersectsFilter`。
- 取實體用 `ViewDetailLevel.Fine`：Coarse 的結構構架只是一條線，沒有實體。
- 最小扣除體積門檻可調，預設為 0.0005 m³（0.5 公升，作者經驗值，非 Revit 幾何精度）。低於門檻的重疊不扣除，但必須記錄於 `IgnoredSmallOverlaps[]`，不得靜默丟棄。
- 報表同時列出「已接合 N 對／未接合扣除 M 對／低於門檻未扣除 K 對及其重疊體積合計」，並提供逐項扣除與未扣除明細（類別＋ElementId＋體積）。未接合代表模型本身有重疊實體，出圖前仍應回頭接合；本表只是先把重複的量扣掉，不是替代接合。

## 房間歸屬與跨房間分攤

**房間歸屬一律用 `Room.GetBoundarySegments(Finish)`，不得用 BoundingBox 判斷。** 例如 L 形房間 R-A 的 BoundingBox 完全包住相鄰的 R-B，每面屬於 R-B 的牆也「碰到」R-A，最近中心點的 tie-break 把牆判給 R-A，連帶把牆上的百葉窗一起帶走，使用者在 R-B 那一列看不到任何開口扣除。

一支牆常同時是多個房間的邊界（外牆沿路經過三間房；內牆兩側各一間）。原則是**切割分攤，不是整支歸一間，也不是每間都算一次**：

1. 每個房間對這面牆的 boundary segment 長度就是它的權重。
2. 各房間分攤長度 = `牆長 × (自身 segment 長 / 各房間 segment 長總和)`。分攤長度加總**恆等於牆的實際長度**，所以同一支牆只被計一次：外牆經過三間房大致依實際分界切開；內牆夾在兩間房中間，兩間都回報整支牆長、各得一半。
3. **開口跟著自己的位置走，不跟著牆。** 把開口中心投影到牆的定位線取得參數，落在哪個房間的 segment 區間就歸哪一間；落在所有區間之外時，退回分攤比例最大的那間並標記——開口沒被扣會讓混凝土量灌水，不可直接丟棄。
4. 樑柱板重疊扣除量無法逐段重新量測，依各房間分攤比例帶過去。
5. 沒有任何房間邊界認領的牆進入「（未分配到房間的 RC 牆）」群組，不得從報表消失；體積總量必須等於所有命中牆的總和。
6. 牆面清單分頁維持**一面牆一列**（真實長度與總體積），另設欄位寫出分攤結果（`R-A:3.20m(33%) / R-B:2.70m(27%) / R-C:4.00m(40%)`），讓「分攤」與「實體」兩邊都追得回去。

牆長、面積、開口、重疊扣除、房間分攤與總量的計算均保留完整精度，只在畫面或 Excel 顯示時四捨五入至兩位小數。以顯示值加總時，可能與使用未四捨五入值計算的總量不同；應按實際資料回報差異並標明為顯示精度差，不設定固定百分比，也不得在中間計算步驟反覆四捨五入。

## 牆面明細

牆面明細分頁保留 `牆面ID`、`位置標記`（最近的兩向 Grid ＋偏移，如 `X1(2.6)/Y3(1.5)`）、`澆置分區`、逐開口尺寸、`合計計算式` 與 Revit 原生 `體積` 對照欄。Grid 偏移的正負號要與 Grid 曲線的繪製方向無關，否則同一面牆會因 Grid 反向繪製而報到相反側。

## 交付驗證

- 抽查一面有門窗的 RC 牆，確認 `(長×高-開口)×厚` 與該牆 Revit 原生 `體積` 接近；差異明顯時先查開口是否漏扣、牆是否被接合切掉，不得回頭調牆高。
- 確認類型欄沒有 SRC／ARCH 這類非 RC 牆，且退回備援歸屬的開口數、「未分配到房間」的牆數與總量都有回報。
- 抽查一面「牆穿過樑但沒有接合」的牆，確認扣除明細列出該樑的 ElementId 與體積；再抽查一面已接合的牆，確認它**沒有**被重複扣除。另確認低於門檻的重疊有列出筆數與體積合計，且調整門檻後會在「已扣除／未扣除」清單間正確移動。
- 抽查一間被 L 形房間的 BoundingBox 包住的房間，確認它牆上的開口記在自己這一列；再確認被切割的那支牆，各房間分攤長度加總等於牆的實際長度。

## 實作說明

本文件描述的是方法規格。目前沒有對應的 RC 牆體積計算與報表工具，需自行實作；實作時請以本文的資料契約、扣除規則與驗證步驟為準。



