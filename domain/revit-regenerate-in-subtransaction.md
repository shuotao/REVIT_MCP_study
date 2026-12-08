---
name: revit-regenerate-in-subtransaction
description: "Revit 2027 剖面 Key Plan 崩潰（0xc0000005）的防呆 SOP：不要在 SubTransaction 內為了驗證／計數而呼叫 doc.Regenerate()，剖面視圖不要逐元素 SetElementOverrides。供撰寫、移植、審查 handler 的人與 AI 對照。當使用者提到 Regenerate、SubTransaction、0xc0000005、Revit 2027 崩潰、剖面 Key Plan、SetElementOverrides、GRep、Issue 141 時觸發。"
metadata:
  version: "0.1"
  updated: "2026-12-08"
  created: "2026-12-08"
  contributors:
    - "啟敏 @CyberPotato0416（診斷與修正，fork commit 9c7410ed）"
  references:
    - "docs/camera-manager/adr.zh-TW.md D-047"
    - "docs/camera-manager/adr.zh-TW.md D-008"
    - "MCP/Core/CameraKeyPlanService.cs"
  related:
    - tool-capability-boundary.md
  referenced_by: []
  tags: [Regenerate, SubTransaction, 0xc0000005, Revit2027, crash, 崩潰, SetElementOverrides, Key Plan, 剖面, 防呆, pitfall]
---

# Revit：不要在 SubTransaction 內 Regenerate（防呆 SOP）

這是一份**踩雷／防呆**文件，不是工具流程。它記錄一次在 Revit 2027 觀察到的崩潰、貢獻者診斷的兩個成因、目前程式的處理方式，以及之後寫或審 handler 時該遵守的規則。

> **驗證狀態（務必先讀）**：維護者**尚未在實機 Revit 2027 重現該崩潰，也未驗證修正有效**。證據僅是貢獻者的回報與其 diff；編譯驗證涵蓋實作者與檢查者合計的 R22、R24、R26、R27，皆 0 錯誤，**沒有任何實機 Revit 2027 測試**（依據：`docs/camera-manager/adr.zh-TW.md` D-047「誠實聲明」）。因此本文的因果關係是「貢獻者的診斷」，不是已證實的 Revit 行為。請用「在 Revit 2027 觀察到（貢獻者回報）」的口吻轉述，不要寫成「Revit 2027 一定會崩潰」。

---

## 1. 症狀

- 貢獻者回報：在 Revit 2027 產生**剖面** Key Plan 時，Revit 以 `0xc0000005`（存取違規）崩潰（Issue #141；依據：D-047「背景」）。
- 與 D-008 的崩潰（`0xe0434352`、開檔後數秒）是**不同的錯誤碼、不同的觸發情境**，不要混為一談。

## 2. 貢獻者診斷的兩個成因

| # | 成因（貢獻者診斷） | 原程式位置 |
|---|---|---|
| 1 | 在 SubTransaction 內呼叫 `doc.Regenerate()`，目的只是「為了計數驗證」（`SetLinksByHostView` 內用 `FilteredElementCollector` 數連結中可見的 Level 數量） | `SetLinksByHostView` |
| 2 | 對**剖面視圖**逐面牆呼叫 `View.SetElementOverrides`（貢獻者指為 HostObj 的 layerIdx 不合法；程式註解稱剖面視圖的 GRep 未完成時易引發） | `ApplyModelCategoryOverrides` |

兩者都是貢獻者的診斷，維護者未重現（見上方驗證狀態）。

## 3. 目前程式做了什麼（可對照原始碼）

依據：`MCP/Core/CameraKeyPlanService.cs`（行號為 2026-12-08 當日）。

1. `SetLinksByHostView`（3209 起）：不再呼叫 `Regenerate()`，只回報「已套用連結視圖設定 (N 個連結)」；註解寫明避免在 SubTransaction 中 Regenerate（3251–3252）。
2. `ApplyModelCategoryOverrides`（3380 起）：逐牆 `SetElementOverrides` 整段包在 `if (!isSection)`（3442），剖面視圖不做；剖面牆線寬仍由 `OST_Walls` 等類別層級取代控制（3440–3441 註解）。
3. 在 `CreateOrUpdateFourViewsCore`（531 起）套用剖面樣式前，補一次 `try { doc.Regenerate(); } catch { }`（657）。該呼叫位於外層 `Transaction`（`using (Transaction t = TransactionHelper.Begin(...))`，`t.Start()` 於該函式內，提交於 677），**不在** SubTransaction 內。
4. `DrawMarkerSafely`（4615 起）把每個標記／樣式步驟包進 `SubTransaction`，失敗則回滾該步並繼續。這代表 `ApplyKeyPlanStyle`（經 `ApplyKeyPlanStyleSection`，658）整個都在 SubTransaction 內執行——所以規則 1 的重點是：**在這類 `draw` 回呼裡不要為了驗證／記錄而 Regenerate**。

> 提醒：`SetLinksByHostView` 是從 `ApplyKeyPlanStyle` 內呼叫（2777），而後者由 `DrawMarkerSafely` 包成 SubTransaction（658–659）。這個「呼叫鏈隱含在 SubTransaction 內」的關係用 grep 單看檔案區塊看不出來，審查時要沿呼叫鏈往上看。

## 4. 規則（寫／移植 handler 時）

1. **不要為了驗證、計數或寫 log 而在 SubTransaction 內呼叫 `doc.Regenerate()`。** 要驗證就改用不需要重新生成的讀取，或接受不驗證（D-047 的取捨即是放棄該 log 驗證）。
2. **若 Regenerate 可以移到外層 `Transaction`，優先放外層（例：657 行）。**
3. **對剖面視圖中的牆（HostObject）逐元素 `SetElementOverrides`**：貢獻者在 Revit 2027 回報會崩潰（未經維護者重現）。新寫的 handler 若需對剖面裡的牆做圖形取代，優先用類別層級 `SetCategoryOverrides`；其他元素／視圖類型沒有已知問題回報，本規則不延伸到既有工具（如 `override_element_graphics`）。
4. **不要把本規則延伸成「所有 SubTransaction 都不能 Regenerate」。** 該規則只針對「為了驗證／記錄而 Regenerate」。目前程式中仍有在 SubTransaction 內 Regenerate 的程式（見第 7 節），是否在 Revit 2027 造成問題為**待查證**。
5. 與 D-008 的關係：專案規則「`DocumentChanged` / `ViewActivated` 觸發的工作只能設 dirty flag，實際讀取與重繪留到下一次 `Idling`」（見 `CLAUDE.md` Code Conventions，其引用 D-008）是**另一類**防護——避免在文件開啟中做重活。本文規則處理的是「交易內」的 API 呼叫順序。兩者互補，不互相取代。

## 5. 審查 handler 的檢查清單

- [ ] `grep -n "Regenerate(" MCP/Core -r`：每一處，往上找最近的 `new SubTransaction` / `DrawMarkerSafely(` / 以 `Action` 傳入的回呼，確認它是否落在 SubTransaction 內。
- [ ] 若在 SubTransaction 內：這個 Regenerate 的目的是「驗證／記錄」（違反規則 1，應移除）還是「後續步驟需要新幾何」（需個案判斷，標待查證）？
- [ ] `grep -n "SetElementOverrides" MCP/Core -r`：呼叫端是否可能收到剖面視圖？是否有 `!isSection` 之類的保護？
- [ ] 看呼叫鏈：被 `DrawMarkerSafely` 包住的函式，其內部再呼叫的函式也在 SubTransaction 內。
- [ ] 新增 Regenerate 時，註解寫明「為什麼需要」與「為什麼在這個交易層級」。

## 6. 取捨與已知殘留（照 D-047 所述）

- 失去「連結中可見樓層數」的 log 驗證（該計數本來就標註「未經實機驗證」）。
- 剖面視圖的外牆／內牆不再有逐面牆的線寬差異，只剩類別層級線寬。
- 逐牆迴圈（含「還原原始樣式」時清除逐牆取代的路徑）現在都在 `if (!isSection)` 內：本次修改**之前**產生的剖面視圖若已被舊版套上逐牆取代，切回原始樣式後**不會被清掉**（log 的「清除牆元素取代」對剖面顯示 0 面）。需手動重設，或刪除該剖面視圖讓它重建。

## 7. 目前程式碼中仍存在的 SubTransaction 內 Regenerate（事實清單）

以下皆為閱讀 `MCP/Core/CameraKeyPlanService*.cs` 所見（2026-12-08），D-047 未涵蓋：

- `CameraKeyPlanService.cs` 的 `moveSt`（`SubTransaction`，1421–1511）內有 `doc.Regenerate()` 於 1443、1451、1480、1501；並於 1489、1506 呼叫 `DescribeSectionExtentCheck`，該函式本身在 1650 執行 `doc.Regenerate()`。這是**驗證用**的 Regenerate，其結果決定程式是否丟例外並回滾（`dev > SectionExtentToleranceMm` 時 `throw`，約 1509–1510）。
- `CameraKeyPlanService.Overview.cs:373` 位於逐樓層 `SubTransaction`（約 143–148，`BuildOneOverview` 於其中執行）之內。
- `CameraKeyPlanService.MarkerA.cs` 的 411、603、617：經由 `DrawMarkerSafely(doc, "UpdateAMarkers", ...)`（`CameraKeyPlanService.cs:4273`）抵達時，執行於 SubTransaction 內。其中 617 位於 `VerifyFanGraphicsStyle`（610 起），是**驗證用**的 Regenerate，符合規則 1 所禁止的型態。
- 其餘 `Regenerate()` 呼叫（`CameraKeyPlanService.Sheet.cs`、`ViewHygiene.cs` 等）的交易層級未逐一確認，**待查證**。

目前程式碼**並未**完全遵守規則 1；這些呼叫是否在 Revit 2027 造成問題待實機查證。

## 8. 驗證狀態與待辦

- 貢獻者回報崩潰於 Revit 2027；維護者未重現、未實機驗證修正。
- 待有 Revit 2027 環境時：實測剖面 Key Plan 產生；確認平面視圖的牆線寬未受影響（D-047）。
- 實機驗證通過之前，本文規則視為「貢獻者建議的保守作法」而非已證實的 Revit 行為。

## 9. 來源與致謝

- 啟敏 @CyberPotato0416（診斷與修正，fork commit 9c7410ed，Issue #141）。
- 決策紀錄：`docs/camera-manager/adr.zh-TW.md` D-047。
