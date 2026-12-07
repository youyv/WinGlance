# 诊断与基准辅助工具

本目录包含一组按需编译的本地诊断与性能测量辅助工具，仅用于开发期剖析与自动化桌面回归，不会随 WinGlance 发布目录打包分发。

---

## 构建工具

使用仓库内置的 `.tools/dotnet`（或本机已安装的 .NET 10 SDK）即可单独编译：

```powershell
.\.tools\dotnet\dotnet.exe build scripts/tools/diagnostic-reader/diagnostic-reader.csproj -c Release
.\.tools\dotnet\dotnet.exe build scripts/tools/diagnostic-live/diagnostic-live.csproj -c Release
.\.tools\dotnet\dotnet.exe build scripts/tools/protocol-benchmark/protocol-benchmark.csproj -c Release
.\.tools\dotnet\dotnet.exe build scripts/tools/endpoint-benchmark/endpoint-benchmark.csproj -c Release
```

---

## 常用工具与脚本说明

- **`diagnostic-live` 与 `diagnostic-reader`**：通过 EventPipe 挂载隔离运行的诊断实例，采集阶段耗时（`collector.sample`、`app.render`、`Flush` 各子阶段）、线程级 GC 分配与托管调用栈热点，并输出中位数与线性插值 P95 汇总 JSON：
  ```powershell
  .\scripts\trace-ui-diagnostics.ps1 -AppPath artifacts/app/WinGlance.App.exe -OutputDirectory artifacts/ui-trace
  .\scripts\measure-flush-diagnostics.ps1 -AppPath artifacts/app/WinGlance.App.exe -OutputDirectory artifacts/flush-trace
  .\scripts\measure-real-collector.ps1 -CollectorPath artifacts/app/WinGlance.Collector.exe -OutputDirectory artifacts/collector-run -NoTrace
  ```
  > 建议将开启 EventPipe 追踪的阶段分析与 `-NoTrace` 下的纯净 CPU 占用分开对比，避免追踪器自身开销影响 CPU 读数。

- **`protocol-benchmark` & `endpoint-benchmark`**：分别用于评测 `SnapshotWire` 跨进程快照帧的序列化吞吐/内存分配，以及大规模 TCP/UDP 原生连接表筛选与进程句柄身份匹配的微基准开销。

- **`handle-snapshot`**：按指定诊断进程 PID 快照统计各类内核句柄数量，配合 `scripts/measure-overlay-handles.ps1` 验证悬浮条反复显隐与预设切换期间句柄数是否平稳无泄漏。

- **桌面 UI 自动化校验脚本**（均在独立 `WINGLANCE_DIAGNOSTICS_DIR` 隔离目录下启动回放实例，不触碰本机真实配置与开机启动项）：
  - `scripts/verify-save-dialog.ps1`（配合 `save-dialog-smoke`）：校验原生保存对话框的新建、覆盖确认与取消分支；
  - `scripts/verify-export-ui.ps1`：驱动完整的统计 CSV/JSON 导出交互流程；
  - `scripts/verify-features-ui.ps1`：校验连接详情筛选、剪贴板复制、悬浮条双渲染模式与启动项隔离；
  - `scripts/verify-batch5-ui.ps1`：校验全局热键模拟触发、UDP 端点搜索、实时/历史峰值归因浮层定位及 8 DIP 屏幕边缘磁吸。
