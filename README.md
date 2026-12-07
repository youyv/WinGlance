# WinGlance

WinGlance 是一款面向 Windows 10 / 11 的轻量级桌面系统资源监控工具，基于 **C# / .NET 10** 与 **WinUI 3** 构建。

它采用**普通权限主界面 + 按需提权独立采集进程**的双进程架构：日常启动无需弹出 UAC 即可查看整机与应用的 CPU、内存、GPU 及显存占用；当需要按进程归因网络流量与物理磁盘读写时，只需一键开启增强采集，仅对后台采集子进程提权，界面始终运行在当前用户的普通权限下。

---

## 核心特性

### 1. 实时资源概览与峰值溯源
- **全维度实时采样**：每秒刷新 CPU、私有工作集内存、GPU 物理引擎负载、专用/共享显存，以及活动网卡和物理磁盘吞吐。
- **网卡与磁盘自由切换**：顶部网络与磁盘卡片支持自动选择活动设备，也可手动锁定指定网卡或物理磁盘。
- **60 秒趋势与同帧峰值归因**：顶部趋势抽屉展示最近 60 秒实时曲线；鼠标悬停任意时刻即可查看当时的整机读数与 **Top 3 贡献应用**，点击贡献者直接定位到对应进程。
- **严谨的状态区分**：无权限、计数器缺失或采样预热均明确显示为 `—` 并附上原因说明，绝不与真实的 `0` 读数混淆。

### 2. 应用聚合、端点直查与进程管控
- **智能软件身份聚合**：自动读取本地化应用名称、高清 Shell 图标与 Authenticode 数字签名；多进程应用按可执行路径或 MSIX 包身份自动合并并支持展开子进程，默认折叠经过微软签名验证的系统核心组件。
- **端口与 IP 直查**：主搜索框除了匹配应用名与路径外，还支持直接输入 `:8080`、`tcp:443`、`udp:5353`、`127.0.0.1:8080` 或 `[::1]:8080`，即时定位占用对应 TCP/UDP 端点的进程。
- **服务与父进程上下文**：自动解析 `svchost.exe` 承载的 Windows 服务列表及进程父子关系，并在应用详情中按需刷新双栈网络连接列表（支持协议/状态筛选与右键复制端点）。
- **可逆效能模式（EcoQoS）与安全结束任务**：支持对普通应用一键开启或关闭 Windows 效能模式（退出时自动还原原始节流与优先级状态）；结束进程前在同一内核句柄上复核创建时间与系统关键进程标记，避免 PID 复用造成误杀。

### 3. 桌面置顶悬浮条
- **四种内容预设**：提供「仅网速 / 标准 / 含内存 / 全部」四档布局，与主界面共享所选网卡与磁盘。
- **鼠标穿透与热键控制**：支持调节背景不透明度（交互态采用 Acrylic 半透明材质）与开启鼠标点击穿透，可配置全局快捷键随时显隐悬浮条或切换穿透状态。
- **边缘磁吸与多屏适配**：拖动释放时在当前显示器工作区 **8 DIP** 范围内自动吸附边缘，记住上次位置并在分辨率或 DPI 变化时自动防越界恢复。

### 4. 低磨损历史统计与导出
- **多时间维度统计**：支持查看「本次运行 / 今日 / 近 7 天」的整机累计用量、趋势曲线（悬停同样可回溯历史峰值 Top 3 贡献者）及应用综合、网络、算力内存、磁盘四大排行。
- **SSD 友好的 SQLite v3 存储引擎**：采用双层有界统计身份收敛短命进程与共享宿主，结合 `WITHOUT ROWID` 整数键双 B-Tree、稀疏载荷编码、源版本去重图标缓存与默认 **300 秒**对齐批量落盘，250 个活跃应用连续运行一小时的数据库写入量低于 **4 MiB**。
- **一致性快照导出**：支持将当前筛选范围与排行一键导出为 **CSV**（含 UTF-8 BOM 与表格公式前缀保护）或 **JSON**。

---

## 快速开始

### 直接运行便携构建
如果已生成发布目录，直接运行 `artifacts/app/WinGlance.App.exe`，或在仓库根目录执行：

```powershell
.\scripts\run.ps1
```

> **提示**：分发或移动程序时请保留完整的 `artifacts/app` 目录（内含独立打包的 .NET 10、Windows App SDK 运行时与 XAML 资源，目标机器无需额外安装 SDK）。目标环境为 Windows 10 22H2 / Windows 11 (x64)。

### 从源码构建

```powershell
.\scripts\setup.ps1
.\scripts\build.ps1
.\scripts\run.ps1
```

- `setup.ps1` 会将固定版本的 .NET 10 SDK 下载至项目本地 `.tools/dotnet` 并校验 SHA-512，不污染系统全局环境变量。
- `build.ps1` 会依次运行全部自动化回归测试，随后将主程序与采集器发布至 `artifacts/app`。

---

## 使用说明与常用配置

- **开启增强采集**：点击界面右上角或统计页提示栏的 **增强采集**，通过当前管理员账户的 UAC 授权后即可开启内核 ETW 进程级网络与磁盘统计；随时可点击 **恢复普通采集** 退回无提权模式。
- **端点搜索语法**：在概览页搜索框输入 `:端口号`（匹配 TCP + UDP）、`tcp:端口号`、`udp:端口号`、`IP` 或 `IP:端口`（IPv6 请写为 `[地址]:端口`），即可检索当前持有该端点的进程（UDP 仅匹配本地绑定端点）。
- **开机自启与静默驻留**：在 **设置** 中可开启当前用户登录自启，勾选「开机启动时静默运行」后会以 `--minimized` 启动并直接驻留系统托盘。
- **自定义存储落盘周期**：配置文件位于 `%LOCALAPPDATA%\WinGlance\settings.json`。其中 `StatisticsFlushSeconds` 控制统计数据库定时落盘间隔，支持 `30`、`120`、`300`（默认 `300` 秒，修改后重启生效；系统关机/注销或正常退出软件时均会自动立即保存）。所有数据仅保存在本地，不包含任何联网遥测。

---

## 指标口径速览

| 维度 | 应用行口径 | 顶部整机卡片口径 |
| :--- | :--- | :--- |
| **CPU** | 进程内核 + 用户态时间差分，按整机全部逻辑处理器归一化（0–100%） | `GetSystemTimes` 忙碌时间占比 |
| **内存** | 进程私有工作集（Private Working Set） | 物理总内存减可用物理内存 |
| **网络** | 内核 ETW TCP/UDP（IPv4/IPv6）传输层收发字节（需增强采集） | 实时概览取当前选定网卡速率；运行统计汇总全部物理硬件网卡 |
| **磁盘** | 内核 ETW 磁盘 I/O 完成事件归属字节（需增强采集；系统缓存延迟写回归属 System） | PDH 物理磁盘设备计数器总吞吐（支持切换单块物理盘） |
| **GPU** | 先按同一物理适配器与引擎合并子进程负载，再取最忙引擎百分比 | 全局最忙物理 GPU 引擎利用率 |
| **显存** | 进程专用显存（Dedicated）与共享显存（Shared）分开展示 | DXGI / WDDM 适配器级显存记账与物理容量 |

---

## 仓库结构与技术文档

```text
src/
  WinGlance.Core         跨进程快照协议、核心数据模型、实时聚合与滑窗历史缓冲
  WinGlance.Windows      Win32 / ETW / PDH 采样、软件签名与包身份解析、Shell 图标缓存
  WinGlance.Collector    独立采集子进程与当前用户专属命名管道服务端
  WinGlance.Statistics   运行统计聚合、峰值归因、SQLite v3 存储引擎与 CSV/JSON 导出
  WinGlance.App          WinUI 3 主界面、系统托盘、置顶悬浮条与进程操作服务
tests/                   核心、遥测、统计存储与应用服务四大自动化回归测试集
scripts/                 SDK 安装、构建发布、实机验证与诊断基准脚本
```

深入了解各子系统设计细节，请参阅：

- [采集架构与指标口径](docs/telemetry.md) — 双进程管道协议、PDH/ETW 采样细节、短命进程路径与终态 CPU 回收、PID 代际防串账机制
- [软件身份识别与进程聚合](docs/identity.md) — 实时/统计双层身份模型、Authenticode 签名分类、图标缓存、端点关联与进程安全操作
- [运行统计与 SQLite v3 存储引擎](docs/statistics.md) — 跨午夜拆分、并发区间积分、双 B-Tree 紧凑存储、在线迁移与快照导出
- [测试体系与性能基准](docs/benchmarks.md) — 自动化测试矩阵、采集器资源开销与 SQLite v3 整小时 SSD 写入实测数据
- [诊断与基准辅助工具](scripts/tools/README.md) — EventPipe 追踪、协议基准与桌面 UI 自动化校验工具说明

---

## 开发测试命令

```powershell
# 运行四大核心回归测试集
.\.tools\dotnet\dotnet.exe run --project tests/WinGlance.Tests -c Release
.\.tools\dotnet\dotnet.exe run --project tests/WinGlance.Telemetry.Tests -c Release
.\.tools\dotnet\dotnet.exe run --project tests/WinGlance.Statistics.Tests -c Release
.\.tools\dotnet\dotnet.exe run --project tests/WinGlance.App.Tests -c Release

# 运行本机 Windows 签名、图标、包身份与进程保护实机烟测
.\.tools\dotnet\dotnet.exe run --project tests/WinGlance.Tests -c Release -- --windows-smoke
.\.tools\dotnet\dotnet.exe run --file scripts/verify-accounting.cs -c Release

# 运行统计存储整小时 WAL 写入门禁与交互基准
.\.tools\dotnet\dotnet.exe run --project tests/WinGlance.Statistics.Tests -c Release -- --benchmark
```

---

## 当前限制

- 当前以绿色便携目录形式分发，暂未提供签名安装包（MSIX/安装程序）或自动更新功能。
- 增强采集目前仅支持当前已属于管理员组的 Windows 账户通过 UAC 提权，暂不支持在标准账户下跨账户输入其他管理员凭据启动采集器（因命名管道仅限同一用户访问）。
- 在超过 64 个逻辑处理器（跨 Windows 处理器组）的工作站上，基于 `GetSystemTimes` 的历史整机 CPU 统计会自动标记为不支持，避免将单组数据误算为整机负载。
- `svchost`、`conhost`、`pwsh` 等共享宿主在实时列表中按独立进程实例展示，暂不支持自定义跨可执行文件的手动合并规则。
