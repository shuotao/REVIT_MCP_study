---
name: archicad-runtime-contract
description: "Archicad 外接 MCP 的執行期契約：用於 opt-in 設定、版本固定、識別範圍、能力確認、寫入前後驗證與停損。"
metadata:
  version: "1.0"
  updated: "2026-12-20"
  references:
    - "https://github.com/shuotao/REVIT_MCP_study/issues/98"
    - "https://github.com/shuotao/REVIT_MCP_study/issues/98#issuecomment-6337805248"
    - "https://github.com/shuotao/REVIT_MCP_study/issues/98#issuecomment-5587981377"
  related:
    - archicad-adapter-boundary.md
    - archicad-terminology-map.md
    - archicad-portability-matrix.md
    - bim-data-provenance.md
    - bim-data-sync.md
    - tool-capability-boundary.md
  referenced_by: []
  tags: [archicad, runtime, contract, mcp, opt-in, schema, 同步]
---

# Archicad Runtime Contract

## 定位

本文件是 issue [#98](https://github.com/shuotao/REVIT_MCP_study/issues/98) 的 Domain 解讀，不是原設定參考或腳本已完整交付的聲明。它定義安全的 opt-in 邊界。Tapir 的現行發布狀態見 [Adapter Boundary](archicad-adapter-boundary.md#tapir-current-version-and-usage)。ArchwizPF Lite 的公開能力邊界見 [tool-capability-boundary.md](tool-capability-boundary.md#archwizpf-lite)。其他獨立 APX 只可依已安裝版本的 schema 判讀。

## 設定契約

`.mcp.json` 的受管理目標是 `mcpServers`，`.vscode/mcp.json` 的受管理目標是 `servers`。這兩個容器都不是各自檔案唯一允許的頂層 key。兩者預設維持 Revit-only，既有 `revit-mcp` 與無關物件必須以深層物件相等性比對保留。使用者明確選擇後，才可在對應容器新增唯一的本機 `archicad-mcp` key。

- 先讀檔並拒絕 JSON 解析失敗、同名 key、容器型別不符、缺少或已變更的 `revit-mcp`，或無法保留未知欄位的情況。
- 先做不寫檔的唯讀預檢，列出將新增的一個 key 與保持不變的物件。預檢通過後才建立復原基準，並再次確認沒有競爭中的本機編輯。不得留下完整設定或含秘密資訊的紀錄。
- 任何部分失敗都停止。只在確認使用者其後未改動同一檔時，復原本次可證實由流程新增或修改的欄位，不可用舊整檔覆寫使用者編輯，因為兩檔不具跨檔原子性。
- Tapir 路線的每次執行須固定 `tapir-archicad-mcp`、版本與 `archicad-server` entry point，版本以 [版號表](archicad-adapter-boundary.md#tapir-current-version-and-usage) 為準。只可記錄 package、版本、entry point、受管理 key、檔案 revision 或 hash 與遮罩欄位。不得記錄完整設定、command arguments、env values 或 secret。其他 provider 不沿用這組 package 與 entry point，只依其已安裝版本與 schema 判讀。升級前重新核對上游 metadata、entry point、schema、兩份設定的最小差異、停用與唯讀連線測試。
- 本 repo 沒有已收編的設定腳本。停用只可移除受管理的 `archicad-mcp` entry，不假設 `uv` 存在，也不刪除 package cache、其他 server 或使用者檔案。

## 連線、識別與能力

所有識別都限定於 provider、instance、project 與 session。Revit `ElementId` 不可替代 Archicad GUID。相同 port 切換專案後，含前案資料的讀取批次須全部捨棄，舊的 GUID、分頁、job 與預覽一律失效。名詞與單位依 [archicad-terminology-map.md](archicad-terminology-map.md)，可攜性分級依 [archicad-portability-matrix.md](archicad-portability-matrix.md)。

先確認 instance、project 與版本，再 discovery、查 command schema，最後才呼叫。未檢查的能力是 `unverified`。完成當版 discovery 與全分頁證據後仍找不到能力，才可列為 `unsupported`，並提出矩陣更新。分頁、job、permission、`IsEditable`、Teamwork 與 lock 都是每次 run 的條件。`IsEditable` 的行為只適用已支援 schema 與較早證據，須重測。專案格式化的 Property 顯示值不可混同幾何單位。逐項結果和 read-back 才能確認寫入。

專案切換後的舊結果一律標為 `stale`，並立即停止後續寫入。逾時、取消或斷線不代表未執行或已取消，未完成的寫入仍可能完成，因此原嘗試維持結果不明且不重播。舊 job handle 不可在新專案使用，也不可把原始 handle 當作長期復原鍵。若要保留關聯，只記錄遮罩或雜湊值，並在回到原 provider、instance、project 及權威目標後用於對照。只有重新確認原專案身分與目標對照，才能回讀核對。否則轉人工處理，不可在新專案查詢或重播舊操作。依 [bim-data-sync.md](bim-data-sync.md) 處理結果不明，依 [bim-data-provenance.md](bim-data-provenance.md) 保存範圍、版本、遮罩 token 與證據。無法確認時停止，退回唯讀報告或人工流程。

## 合成驗收例

|情境|預期結果|最低證據|
|---|---|---|
|相同 port 切換專案|停止寫入。舊 GUID、page token、job 與預覽在新專案作廢，原寫入維持 unknown。只可回到原 provider、instance、project 後 read-back，否則人工處理。|前後 project/session、provider、port、原目標對照與失效原因。|
|寫入被權限或 lock 拒絕|逐項列為未寫入，不重送，不把工具層回覆當批次成功。|目標識別、拒絕原因、寫入前狀態與 read-back。|

貢獻者回報的 Archicad 28 於 2026-12-17 的唯讀樣本，僅支持讀取狀態分流。另有離線故障注入涵蓋儲存後回讀失敗，未提供可公開的實機寫入驗證。兩者都不構成本 repo 的實機能力聲明。
