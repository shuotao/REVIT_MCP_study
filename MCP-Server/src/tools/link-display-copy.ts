import { RevitSocketClient } from "../socket.js";

const automaticJobs = new WeakMap<RevitSocketClient, Map<string, Promise<void>>>();
const terminalStatuses = new Set(["completed", "failed", "cancelled"]);

async function send(client: RevitSocketClient, command: string, parameters: Record<string, any>): Promise<any> {
    const response = await client.sendCommand(command, parameters);
    if (!response.success) throw new Error(response.error || "連結顯示複製命令失敗。");
    return response.data;
}

/** One already-authorized open owns the job until the user confirms, cancels or disconnects. */
function startAutomaticExecution(client: RevitSocketClient, initial: any): void {
    if (terminalStatuses.has(initial.status)) return;
    const requestId = initial.requestId;
    if (typeof requestId !== "string" || !requestId) throw new Error("Revit 未回傳有效的工作 ID。");
    let jobs = automaticJobs.get(client);
    if (!jobs) {
        jobs = new Map();
        automaticJobs.set(client, jobs);
    }
    if (jobs.has(requestId)) return;

    async function run(): Promise<void> {
        let failures = 0;
        while (true) {
            await new Promise(resolve => setTimeout(resolve, 1000));
            if (!client.isConnected()) return;
            try {
                let result = await send(client, "copy_link_display_settings", { action: "status", requestId });
                if (result.status === "ready") {
                    result = await send(client, "execute_link_display_copy", { requestId });
                }
                failures = 0;
                if (terminalStatuses.has(result.status)) return;
            } catch (error) {
                console.error(`[LinkDisplayCopy] 工作 ${requestId} 自動執行查詢失敗`, error);
                // After a lost execution response, query the job before attempting execution again.
                if (++failures >= 3) {
                    await send(client, "copy_link_display_settings", {
                        action: "cancel", requestId,
                        reason: "MCP 自動執行連續連線失敗，尚未執行的工作已取消，請重新開啟工具。"
                    });
                    return;
                }
            }
        }
    }

    const task = run()
        .catch(error => console.error(`[LinkDisplayCopy] 工作 ${requestId} 背景等待已結束`, error))
        .finally(() => { if (jobs.get(requestId) === task) jobs.delete(requestId); });
    jobs.set(requestId, task);
}

/** Each tool call returns promptly. Execution is driven by the Server, independently of AI polling. */
export async function executeLinkDisplayCopy(
    args: Record<string, any>,
    client: RevitSocketClient
): Promise<any> {
    const action = args.action ?? "open";
    if (!["open", "status", "cancel"].includes(action)) {
        throw new Error("action 必須為 open、status 或 cancel。");
    }
    if (action !== "open" && (typeof args.requestId !== "string" || !args.requestId.trim())) {
        throw new Error("status、cancel 必須提供 open 回傳的 requestId。");
    }

    const parameters = { action, requestId: args.requestId };
    const result = await send(client, "copy_link_display_settings", parameters);
    if (action === "open") startAutomaticExecution(client, result);
    return result;
}
