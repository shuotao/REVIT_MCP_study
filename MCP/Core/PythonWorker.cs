using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace RevitMCP.Core
{
    /// <summary>
    /// 啟動 bridge/python/skills 底下的 Python worker（ezdxf_worker.py、dwg_audit_worker.py）。
    ///
    /// 直譯器順序 REVITMCP_PYTHON → py -3 → python（2026-10-30 定案）。PATH 上的 python 在這台是
    /// 沒有 ezdxf 的 venv，所以排最後。只在「啟動不了」時換下一個；啟動了但缺 ezdxf 由 worker 回報，不換。
    /// 柱、樑翻模原本直接呼叫 "python"，標籤因此讀不到（實機冒煙測試發現，2026-11-03 改為共用這裡）。
    /// </summary>
    public static class PythonWorker
    {
        public class Result
        {
            public string Python;
            public int ExitCode;
            public string Stdout;
            public string Stderr;
        }

        /// <param name="worker">worker 腳本的完整路徑</param>
        /// <param name="args">接在腳本後面的參數，呼叫端自行加引號</param>
        /// <param name="timeoutMs">逾時就終止程序並拋例外</param>
        public static Result Run(string worker, string args, int timeoutMs)
        {
            var tries = new List<(string exe, string pre)>();
            string env = Environment.GetEnvironmentVariable("REVITMCP_PYTHON");
            if (!string.IsNullOrWhiteSpace(env)) tries.Add((env.Trim().Trim('"'), ""));
            tries.Add(("py", "-3 "));
            tries.Add(("python", ""));

            var notFound = new List<string>();
            foreach (var (exe, pre) in tries)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"{pre}\"{worker}\" {args}",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    CreateNoWindow = true
                };
                Process proc;
                try { proc = Process.Start(psi); }
                catch (Win32Exception) { notFound.Add(exe); continue; }
                if (proc == null) { notFound.Add(exe); continue; }

                using (proc)
                {
                    // 兩條管線都要非同步讀，否則 stderr 寫滿緩衝區時 worker 會卡住
                    var err = proc.StandardError.ReadToEndAsync();
                    var outp = proc.StandardOutput.ReadToEndAsync();
                    if (!proc.WaitForExit(timeoutMs))
                    {
                        try { proc.Kill(); } catch { }
                        throw new Exception($"worker 超過 {timeoutMs / 1000} 秒未結束（{exe}），已終止");
                    }
                    proc.WaitForExit();
                    return new Result
                    {
                        Python = (exe + " " + pre).Trim(),
                        ExitCode = proc.ExitCode,
                        Stdout = outp.Result,
                        Stderr = err.Result
                    };
                }
            }
            throw new Exception("找不到可用的 Python（試過 " + string.Join("、", notFound) +
                                "）。請安裝 Python 3 與 ezdxf：py -3 -m pip install ezdxf，或設定 REVITMCP_PYTHON");
        }
    }
}
