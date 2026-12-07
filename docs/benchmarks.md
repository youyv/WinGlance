# 测试体系与性能基准

WinGlance 内置四个零外部测试框架依赖的自动化回归项目及多组实机/受控负载基准，所有测试默认通过 `DiagnosticIsolation` 将数据与诊断输出重定向至独立临时目录，绝不读写用户本机的 `%LOCALAPPDATA%\WinGlance` 数据或开机启动注册表项。

---

## 一、自动化测试矩阵

在仓库根目录执行 `.\scripts\build.ps1` 会启用 `-warnaserror` 自动跑完以下四个核心测试集并构建发布产物：

| 测试项目 / 脚本 | 覆盖范围 | 当前规模 |
| :--- | :--- | :--- |
| `tests/WinGlance.Tests` | 软件路径/包身份分组、共享宿主隔离、GPU 物理引擎聚合、缺测传播、`SnapshotWire` 分片/截断/去重协议、父进程缓存与可逆 EcoQoS 状态机（加 `-- --windows-smoke` 执行本机签名、图标、包身份与受控子进程保护实机烟测） | 84 项核心检查 + 96 项实机烟测 |
| `tests/WinGlance.Telemetry.Tests` | `ProcessLifetimeMap` 事件时间代际匹配、延迟 Start/Stop 乱序防护、未知创建时间围栏、PID 复用防串账与 ETW 丢事件重置 | 153 项生命周期检查 |
| `tests/WinGlance.Statistics.Tests` | 跨午夜 `Int128` 守恒拆分、三端点并发区间积分、同帧峰值 Top 3 归因、源版本图标去重与孤儿清理、SQLite 触发器回滚注入、子进程三阶段强杀迁移恢复、受控整小时 WAL 帧/校验和预算门禁、CSV/JSON 原子导出竞态矩阵 | 66 组集成回归用例 |
| `tests/WinGlance.App.Tests` | 采集通道新鲜度与休眠恢复状态机、双栈 TCP/UDP 端点搜索与防抖取消、四种悬浮条预设在 100%–225% 文字缩放与 100%–275% DPI 下的 GDI/WinUI 像素级布局校验、全局热键事务回滚与 8 DIP 边缘磁吸、会话结束排空协调 | 1,254 项服务回归检查 |
| `scripts/verify-accounting.cs` | 本机普通权限下真实物理网卡、物理磁盘、GPU 适配器与受控退出子进程终态 CPU 的端到端采样一致性核验 | 25 项实机基线断言 |

---

## 二、SQLite v3 存储与整小时 SSD 写入基准

基准测试在独立子进程中回放完整的 **3,600 秒（1 小时，每秒 1 帧）** 负载，每个应用同时携带 CPU、内存、GPU、两项显存及四项网络/磁盘指标。预热写入应用目录并执行 `PRAGMA wal_checkpoint(TRUNCATE)` 归零起点后，禁用自动 checkpoint，通过纯托管 WAL 解析器（校验 32 字节头、双 salt 与滚动 checksum）精确统计已提交 WAL 帧数 $F$ 与落盘字节 $32 + F \times (24 + 4096)$，同时用 Windows `GetProcessIoCounters.WriteTransferCount` 做进程级写字节交叉校验。

### 1. 整小时受控负载写入对比（v2 30s 落盘 vs v3 300s 边界对齐落盘）

| 整小时测量指标（4 KiB 页） | 100 应用 (v2) | 100 应用 (v3) | 250 应用 (v2) | 250 应用 (v3) |
| :--- | ---: | ---: | ---: | ---: |
| **定时提交事务次数** | 120 | **12** | 120 | **12** |
| **已提交 WAL 总帧数 ($F$)** | 23,248 | **586** (`-97.48%`) | 55,873 | **1,000** (`-98.21%`) |
| **已提交 WAL 总字节** | 95,781,792 B | **2,414,352 B** | 230,196,792 B | **4,120,032 B** |
| **每小时写入体积** | 91.35 MiB/h | **2.30 MiB/h** | 219.53 MiB/h | **3.93 MiB/h** |
| **进程级 `WriteTransferCount` 增量** | 95,781,792 B | **2,414,352 B** | 230,306,400 B | **4,120,032 B** |
| **周期内唯一脏页数 / 总 `page_count`** | 943 / 951 | **194 / 222** | 2,203 / 2,214 | **356 / 412** |
| **桶载荷 UTF-8 序列化总字节** | 2,556,610 B | **612,530 B** | 5,847,831 B | **1,083,601 B** |
| **预热后 `applications` 目录写入** | 12,000 行 | **0 行** | 30,000 行 | **0 行** |
| **新封口桶前置旧载荷读取次数** | 全量读取 | **0 次** | 全量读取 | **0 次** |
| **空闲 Flush 写事务 / 新增 WAL 帧** | 每次均写 `meta` | **0 / 0** | 每次均写 `meta` | **0 / 0** |

> **测试门禁阈值**：`WinGlance.Statistics.Tests` 在 CI/构建期强制断言 100 与 250 应用整小时负载均不超过 **1,018 帧/h（4 MiB/h）** 绝对上限及各自参考基线的 $+10\%$。按每天连续运行 24 小时折算，250 个活跃应用的统计落盘总量仅约 **94 MiB/天**。

### 2. 高频开发机实机存量库升级收益
在连续 5 天频繁运行 `git`、`pwsh`、`dotnet` 等短命命令的开发机实测中，双层有界统计身份与源版本图标去重将存量库从 **21,688 个应用实体 / 105,459 行覆盖水位 / 175.9 MiB 库体积** 收敛至 **160 个真实应用实体 / 2.24 MiB 活跃数据页**，`StatisticsIcons` 缓存目录从 **7,130 个 PNG（16.06 MiB）** 收敛至 **136 个 PNG（0.38 MiB）**，冷启动 `Ready` 耗时约 **44 ms**。

---

## 三、交互与采集器稳态开销

以下数据测自 Windows 11 x64（Intel Core i5-8400 6C/6T，16 GB RAM，约 308 个活动系统进程）：

- **统计服务高频交互基准**（`--benchmark`：300 个应用 × 2 子进程 = 600 并发进程，每秒投递 1 帧并连续执行 2 次全范围查询）：
  - `Accept` 入队延迟 P95：**0.025 ms**
  - 当前会话全量查询延迟 P95：**5.56 ms**（缓存命中与常规帧多在 **0.85–2.2 ms**）
  - 预热后稳态占整机 CPU：**0.62%**，强制 GC 后托管堆净增 **4.29 MiB**
- **独立采集进程（`WinGlance.Collector`，无追踪稳态运行）**：
  - 单帧采样含身份解析中位数：**~18–30 ms**，`SnapshotWire` 序列化中位数 **2.46 ms**（单帧载荷约 **570 KiB**）
  - 采集进程私有工作集中位数：**~55 MiB**，内核句柄数稳定在 **~1,053**（无句柄泄漏）

---

## 四、复现基准命令

```powershell
# 运行整小时 WAL 写入预算门禁与 300 应用交互基准（输出 JSON 报告至指定目录）
.\.tools\dotnet\dotnet.exe run --project tests/WinGlance.Statistics.Tests -c Release -- --benchmark --output artifacts/benchmark-run

# 测量真实采集进程在无追踪与带 EventPipe 追踪下的采样耗时与内存开销
.\scripts\measure-real-collector.ps1 -CollectorPath artifacts/app/WinGlance.Collector.exe -OutputDirectory artifacts/collector-bench -NoTrace
```
