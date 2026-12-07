# 软件身份识别与进程聚合

WinGlance 对每个进程实例均以 `(PID, StartTimeUtcTicks)` 作为底层唯一代际标识，并在此之上构建了**实时交互分组**与**历史统计分组**双层身份模型，兼顾实时进程管控的精确性与长期历史数据库的紧凑性。

---

## 一、双层软件身份模型

### 1. 实时概览分组（`Software.Key`）
实时列表需要支持展开子进程、查看网络连接、切换效能模式以及结束任务，分组策略强调**不误合并不相关的宿主实例**：
- **常规桌面应用**：按「Windows 会话 ID + 规范化可执行文件完整路径」合并（例如同一浏览器的主进程与渲染子进程自动归为一行，不同安装目录下的同名 EXE 保持独立）。
- **打包应用（MSIX / AppX）**：在同一句柄核验创建时间后读取 Package Family 与 Application User Model ID (AUMID)；仅当 AUMID 与包家族匹配时采用 `package:<SessionId>:<Family>|<AppId>` 分组，使同一包内的不同应用入口保持区分。
- **共享宿主进程（`IdentityPolicy.SharedHosts`）**：对于 `svchost`、`conhost`、`pwsh`、`powershell`、`cmd`、`dotnet`、`node`、`python`、`msedgewebview2`、`rundll32`、`dllhost`、`taskhostw`、`wsl` 等通用宿主，在没有包应用身份时按单进程实例 `process:<SessionId>:<Pid>:<StartTicks>` 独立展示，方便逐个查看其承载的服务、父进程或单独操作。

### 2. 历史统计有界分组（`Software.StatisticsKey`）
如果将成千上万次短命脚本或控制台宿主按单次 PID 写入 7 天历史库，会导致数据库行数与图标缓存急剧膨胀。因此采集端在进程代际 `(CollectorRunId, Pid, StartTicks)` **首次发布统计帧时一次性粘性绑定** `StatisticsKey`：
- **普通应用与打包应用**：沿用跨 OS 会话稳定的 `file:<NormalizedPath>` 与 `package:<Family>|<AppId>`，与既有公共 `AppId`（SHA-256）完全一致。
- **`svchost.exe` 服务组细分**：若首帧已取得经枚举前后双重存活代际核验（排除枚举期 PID 复用）的 SCM 服务集合，且去重排序后的服务组合命中固定版本化准入表，则绑定为 `service-host:<Path>:<Services>`（展示为 `svchost（初始服务组 ...）`）；其余情况绑定为 `host:<Path>`。整个进程生命周期内归属保持冻结，后续刷新的服务名仅更新实时上下文，避免同一存活进程在历史统计中分裂。
- **其他已验证路径共享宿主**：在历史统计中按 `host:<NormalizedPath>` 归并（如所有 `conhost.exe` 实例在统计页汇总为一行），并在摄入首帧按多成员区间并集精确计算并发时长与峰值。
- **路径未验证的短命进程**：若极短命进程在句柄查询前已彻底销毁而未能取得完整路径，按固定版本化的常见进程名白名单映射至 `unverified-image:<NAME>`（显示名称标注 `（路径未验证）`，不与已验证安装路径混算）；白名单以外的未知短命进程统一归入 `unverified-image:@OTHER`（`其他未验证路径短命进程`），从算法上严格锁死历史实体总数的上界。

---

## 二、异步元数据提取、签名分类与图标缓存

耗时较大的文件 I/O、签名验证与 Shell 图标提取全部在独立的后台 STA 工作线程（有界队列容量 256）中异步完成，永不阻塞 UI 线程或每秒采样循环：

1. **友好名称优先级**：依次取 `AppsFolder` 包本地化显示名 → 可执行文件 `FileDescription` → `ProductName` → 进程名。提取前后会二次校验文件修改时间、创建时间与文件大小，防止程序更新覆盖期间读到混合元数据。
2. **基于数字签名的系统分类**：
   - `WindowsSystem`（默认随「隐藏 Windows 系统进程」开关折叠）：必须**同时满足**位于 `System32` / `SysWOW64` 目录、命中核心系统组件名单，且通过本地 `WinVerifyTrust` + Microsoft Root 根证书策略验证（支持嵌入式签名与系统 Catalog 目录签名，纯离线校验不发起网络 CRL 请求）。仅文件属性 `CompanyName` 写有 Microsoft 不会被视作可信系统组件。
   - `ThirdPartyService`：由服务控制管理器（SCM）识别且不属于上述 Windows 核心组件的后台服务。
   - `Application` / `Unknown`：普通桌面应用、Microsoft 发行的常规应用以及签名尚未完成或路径不可读的进程均保持默认可见。
3. **两级图标缓存**：
   - 采集端通过 `IShellItemImageFactory`（`SIIGBF_ICONONLY`，64×64 PNG）提取高清图标，按文件路径与时间戳指纹保存在 `%LOCALAPPDATA%\WinGlance\Icons`（内存元数据缓存上限 1,024 项，磁盘上限 512 个 PNG）；
   - 主界面按目标逻辑像素尺寸维护有界 `BitmapImage` LRU（上限 256 项），避免列表滚动时重复解码图像。

---

## 三、实时聚合与滑窗历史

- **保守完整性原则**：实时列表中对同一应用的多个子进程汇总 CPU、内存、网络或磁盘时，只要任一存活子进程该项数据缺失（如权限不足或首帧预热），整行即显示为 `—` 并说明原因，避免用残缺的部分子进程之和误导用户。展示层对瞬时单帧抖动提供最多 2 个周期的温和预热保留，而底层历史曲线与统计入账始终使用未经修饰的原始观测值。
- **最近 60 秒真实时间滑窗**：概览曲线按快照真实时间戳保留 60 秒窗口（最多 2,048 个序列 × 600 点，基于环形双端队列 `BoundedDeque` 实现零拷贝滑窗淘汰）。当进程退出或采样间隔超过 2.5 秒（如系统休眠唤醒）时自动插入断点，图表如实绘制断线而不做虚假连线。

---

## 四、上下文洞察与安全进程管控

- **服务与父进程提示**：后台每 15 秒刷新一次 SCM 服务映射与 Toolhelp 进程快照。父进程关联会在同一句柄上校验父进程创建时间早于子进程且身份未发生复用，结果按存活子进程代际缓存，既消除重复内核查询，也避免父 PID 被新进程复用后显示错误的父进程名称。
- **双栈端点搜索与连接详情**：基于 IP Helper API（`GetExtendedTcpTable` / `GetExtendedUdpTable`，支持 IPv4 与 IPv6 Scope ID）查询套接字表，并在返回前逐一复核命中 PID 的创建时间与当前快照身份一致。主搜索框输入端口/IP 语法时启用 250 ms 防抖与代际取消；详情抽屉仅在展开时每 3 秒按需轮询。
- **可逆 EcoQoS 效能模式**：调用 `SetProcessInformation(ProcessPowerThrottling)` 与优先级接口前，会拒绝操作自身、系统核心组件及 Windows 关键进程（`IsProcessCritical`），并记录目标进程原有的节流掩码与优先级类别。用户手动关闭效能模式或正常退出 WinGlance 时，仅在目标仍为同一进程代际且状态仍由本程序设置的前提下精确还原初始状态。
- **防复用结束进程**：点击结束任务并确认后，在执行 `TerminateProcess` 的**同一个进程句柄**上再次核对创建时间与 `IsProcessCritical` 状态，确保即使目标进程在弹窗确认瞬间退出且 PID 已被系统分配给新进程，也绝不会误杀新进程。
