# 采集架构与指标口径

WinGlance 将数据采集隔离在独立的 `WinGlance.Collector` 进程中，按每秒一次的节拍（基于 `Stopwatch` 单调时钟计算真实时间差）生成快照并通过命名管道推送给主界面。

---

## 一、双进程通信与协议（`SnapshotWire`）

- **单向受限管道**：主程序启动时创建名称随机化的 `NamedPipeServerStream`，启用 `PipeOptions.CurrentUserOnly` 访问控制，确保仅当前登录会话内的对等进程能够连接。采集子进程同时监听父进程句柄与创建时间，主程序退出后自动终止。
- **紧凑帧传输**：跨进程快照采用 4 字节小端长度头 + 源生成 UTF-8 JSON（单帧上限 16 MiB）。`SnapshotWire` 在序列化时将同一帧内进程引用的 `SoftwareIdentity` 提取为去重字典表，进程条目仅传输整型索引，显著降低每帧带宽与 GC 分配开销。

---

## 二、各项指标采集实现

| 指标 | 采集接口 | 口径与处理细节 |
| :--- | :--- | :--- |
| **进程 CPU** | `OpenProcess(0x1000)` + `GetProcessTimes` | 复用存活进程的受限查询句柄读取内核 + 用户态 100ns ticks 增量，按整机活动逻辑处理器总数归一化。进程退出时通过保留句柄或 ETW 启动句柄捕获取精确退出时刻与尾帧 CPU 耗时。 |
| **整机 CPU** | `GetSystemTimes` | 计算总时间扣除 Idle 后的忙碌占比；超过 64 逻辑处理器时将历史整机 CPU 标为 `Unsupported`，避免单处理器组截断产生偏差。 |
| **进程内存** | PDH `Process V2(*)\Working Set - Private` | 统计进程私有工作集（驻留物理内存）。在支持 `Process V2` 的系统上直接按带 PID 的实例读取并在就绪后卸载旧版回退计数器；旧系统回退 `Process(*)` 时仅匹配无重名的唯一实例。 |
| **整机内存** | `GlobalMemoryStatusEx` | 读取物理总内存与当前可用内存，差值即为整机已用物理内存。 |
| **进程网络** | 内核 ETW TCP/UDP Send & Recv（IPv4/IPv6） | 累计应用传输层实际收发字节（使用 `TraceEvent` 从 TCP/UDP 载荷修正后的真实进程 PID，而非内核工作线程 Header PID）。普通权限下状态标记为 `PermissionRequired`。 |
| **整机网络** | `NetworkInterface.GetIPStatistics` | 实时概览默认自动挑选吞吐最高的活动物理网卡（带 25% / 4 KiB 切换迟滞防抖，并支持用户手动锁定接口）；历史运行统计则汇总本机全部物理硬件网卡的字节差分，排除隧道与虚拟过滤接口避免重复计账。 |
| **进程磁盘** | 内核 ETW `DiskIORead` / `DiskIOWrite` | 依据磁盘 I/O 完成事件与内核线程-进程映射表归属字节。命中内存文件缓存的读写不产生磁盘事件；内核延迟刷脏页按实际提交线程归属 `System`。 |
| **整机磁盘** | PDH `PhysicalDisk(*)\Disk Read/Write Bytes/sec` | 汇总各物理磁盘实例的原始字节计数差分（排除 `_Total` 防止重复累加），支持在界面中筛选查看单块物理磁盘。 |
| **GPU 利用率** | PDH `GPU Engine(*)\Utilization Percentage` | 解析实例名中的适配器 LUID、物理引擎编号与引擎类型（如 3D、Copy、VideoDecode）。多进程应用先在同一物理引擎内求和，再取最忙引擎作为该应用的 GPU 占用率。 |
| **GPU 显存** | PDH `GPU Process Memory` + DXGI 适配器查询 | 分别采集进程专用显存（Dedicated）与共享显存（Shared）；整机显存与总容量直接取自 DXGI / WDDM 适配器级计数器，不将共享映射可能重叠的进程显存简单相加。 |

> **英文计数器与状态校验**：所有 PDH 查询统一通过 `PdhAddEnglishCounterW` 注册，不受系统显示语言影响；每次采样逐项检查缓冲区状态与实例 `CStatus`，单次缓冲区扩容上限为 16 MiB。

---

## 三、内核 ETW 会话、短命进程恢复与生命周期防串账

Windows 的 PID 会在进程退出后迅速回收复用。为了在高并发短命进程（如构建脚本频繁拉起的 `git.exe`、`conhost.exe`、`rg.exe`）场景下既不串账又不丢失路径与耗时，采集层实现了以下机制：

1. **独立无干扰的 ETW 会话**：增强采集启动时创建名为 `WinGlance-{PID}-{GUID}` 的独立内核会话（`NoRestartOnCreate`，8 MiB 缓冲池 / 64 KiB 缓冲块），退出时仅关闭自身会话，绝不触碰系统或其他诊断工具正在运行的跟踪会话。
2. **原生设备路径回退（`VolumeDevicePaths`）**：短命 CLI 进程常在 ETW 缓冲块刷到用户态前便已退出。`ProcessStarted` 在同一已验证 `creation <= eventTicks` 的进程句柄上优先调用 `QueryFullProcessImageNameW(handle, 0)`；若因进程处于退出态导致 Win32 路径查询失败，立即回退 `QueryFullProcessImageNameW(handle, 1 /* PROCESS_NAME_NATIVE */)` 获取 NT 设备路径（如 `\Device\HarddiskVolume3\...`），并通过按完整路径段最长前缀匹配的卷挂载缓存表还原为标准盘符或挂载点路径。
3. **终态 CPU 单次回收（`TerminalCpuAccounting`）**：`ProcessStarted` 打开句柄校验创建时间时同步保留 `exit / kernel / user` 时间。对于在两次 1 秒轮询之间启动并已退出的短命进程，只要完整生命周期落在当前连续记录窗口内，即可直接恢复其精确 CPU ticks，并通过每代唯一消费表与 `CaptureExitedCpu` 互斥，杜绝重复计账。
4. **事件时间代际映射（`ProcessLifetimeMap`）**：按每个 PID 维护带起止时间围栏与内核 `UniqueProcessKey` 的多代生命周期表（每 PID 最多保留最近 4 代、15 秒窗口）。所有网络包与磁盘事件严格按事件发生时间戳匹配对应代际：
   - 若无法确认新进程创建时间，则插入未知代际围栏，后续无法确认归属的字节转入整机质量指标的「未归属事件/字节」账目，绝不污染前一代或后一代同 PID 应用；
   - 若内核报告 `EventsLost` 增长，当窗口立即标记为不完整并清空代际映射表，由下一帧进程快照重新建立干净基线。

---

## 四、参考资料

- [TraceEvent `KernelTraceEventParser` 源码（TCP/UDP PID 修正与 DiskIO 映射）](https://github.com/microsoft/perfview/blob/v3.1.21/src/TraceEvent/Parsers/KernelTraceEventParser.cs)
- [Microsoft Learn：`PdhAddEnglishCounterW`](https://learn.microsoft.com/en-us/windows/win32/api/pdh/nf-pdh-pdhaddenglishcounterw) 与 [`PdhGetFormattedCounterArrayW`](https://learn.microsoft.com/en-us/windows/win32/api/pdh/nf-pdh-pdhgetformattedcounterarrayw)
- [Microsoft Learn：`QueryFullProcessImageNameW`（Win32 与 Native 路径格式）](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-queryfullprocessimagenamew)
- [DirectX Developer Blog：GPUs in the Task Manager（GPU 引擎与显存记账模型）](https://devblogs.microsoft.com/directx/gpus-in-the-task-manager/)
