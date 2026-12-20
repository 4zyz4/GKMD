# GKMD

[English](README.md) | **简体中文**

GKMD 是 **[HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 的纯 USB/IP 版本**，
并且同时支持 Linux。它只保留 USB/IP 一种传输后端，以 NativeAOT 共享库分发，通过虚拟主机控制器（vHCI）
在用户态模拟 USB 设备：Windows 上使用
[usbip-win2](https://github.com/vadimgrn/usbip-win2)，Linux 上使用主线内核自带的
`vhci_hcd`。两者都会向内核上层的 HID / XInput / DirectInput / SDL / Gamepad API
呈现真实硬件身份。

## 平台支持

| 平台 | 主机控制器 | 准备步骤 |
| --- | --- | --- |
| Windows 10 / 11（x64、ARM64） | usbip-win2 0.9.8.1 vHCI | `net10.0-windows` NativeAOT 构建；usbip-win2 的签名主机控制器包（`usbip2_ude` inf/sys/cat）内嵌在 native 库里，按需安装（仅探测策略） |
| Linux（主线内核 4.x+） | 内核自带 `vhci_hcd` | `net10.0` NativeAOT 构建；`sudo modprobe vhci_hcd`（或调用 `GKContext.InstallUsbipBackend`），attach 需要 root |

Linux **无需 GKMD 自己的驱动，也无需下载安装器**：主线内核自带 USB/IP 两端，
`vhci_hcd` 就是把导入设备枚举成真实设备的虚拟主机控制器。GKMD 自己在托管代码里完成
USB/IP 的 import 握手，再把已连接的 socket 通过
`/sys/devices/platform/vhci_hcd.0/attach`（`port sockfd devid speed`）交给内核，
因此不需要调用 `usbip` 工具。用户手动执行
`usbip --tcp-port <server 端口> attach -r 127.0.0.1 -b 1-N` 也能工作：
server 允许任意 root 进程从 loopback 端口导入。

与 Windows 构建的行为差异：

- **准入按 uid，而不是 System PID。** Linux 的导入由用户态发起（不存在内核客户端），
  并且把 socket 交给 `vhci_hcd` 需要 root。server 从 `/proc/net/tcp` 读取对端 uid，
  放行 root 或本进程自身。
- **Detach 是异步的。** 断开由内核 hub 线程执行，因此
  `UsbipBackendHandle.Dispose` 轮询端口直到状态回到 `VDEV_ST_NULL`（4），而不是期待
  同步 ioctl。
- **没有需要取消的 re-attach attempts。** 连接断开后 `vhci_hcd` 会断开设备并释放端口，
  `StopAttachAttempts` 为空操作。
- **`UsbipReceiveMode` 被忽略。** 传输两端都由内核掌管。
- **`GKOemNameOverride` 为空操作。** Linux 没有 joy.cpl / DirectInput 的 OEM 名称
  注册表可写。

## 来源声明

GKMD **修改自 [hifihedgehog/HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 1.5.1**
（tag `v1.5.1`，MIT License），提取自 HIDMaestro 的 `sdk/HIDMaestro.Core`，并在其上做了大量
面向「纯 USB/IP 后端 + 固定内建 profile」的删减、改写与新增。

- 上游项目：https://github.com/hifihedgehog/HIDMaestro
- 来源版本：`v1.5.1`
- **对比的上游基线：`v2.4.2`**（2026-11-30），API 与行为的对比以其为准。2.0 已把设备行为迁到 JSON profile +
  编译程序，并带有 identity key、传输自动安装、卸载、VR 与 ARM64 载荷；2.1.0 重做了帧投递（每帧只到一次、按序、
  高负载下也不丢），让 Xbox 360 家族在系统睡眠后仍存活，提高驱动宿主进程与设备时钟的优先级，把 profile 对象改为
  快照返回，并削减 SDK、驱动与 USB/IP 传输中每帧的工作量。2.2.0–2.4.2 又扩展了 USB/IP 后端（2.3.0 起
  Windows on ARM64 上每个 profile 都走 USB/IP，x64 也可按 profile 选择），新增 XUSB / GIP 设备函数、PID 块与
  USB 记录账本、usbip-win2 根集线器过滤器、64 字节以上的 feature 应答与 1024 字节的宽帧通道；2.4.2 补齐
  DualSense 蓝牙输出的两种 `0x31` 帧式与 `0x32–0x39` 载波报文解码（新增 `CrcChecked`），并让 UMDF2 下的蓝牙
  控制器使用真实蓝牙设备的设备路径。公开 API 在 2.0 已改动，1.x 程序必须迁移到 2.0。
- 上游许可：MIT License（见 `LICENSE`，GKMD 保留原始版权声明）
- 命名空间：`HIDMaestro` / `HIDMaestro.Internal` / `HIDMaestro.Internal.Usbip`
  → `GKMD` / `GKMD.Internal` / `GKMD.Internal.Usbip`
- 类型 / 文件前缀：`HM`（HIDMaestro 的缩写）→ `GK`，例如 `HMContext` → `GKContext`、
  `HMController` → `GKController`、`HMContext.cs` → `GKContext.cs`、`HMLayout.cs` → `GKLayout.cs`
- 运行时标识：`Global\HIDMaestro*`、`HIDMAESTRO_TIMEOUT_SCALE`、`HKLM\SOFTWARE\HIDMaestro*`
  → `Global\GKMD*`、`GKMD_TIMEOUT_SCALE`、`HKLM\SOFTWARE\GKMD*`

> 注意：GKMD 是 GKME 项目内长期演进后的驱动分支的独立化产物，**不是** HIDMaestro 1.5.1 的
> 逐行精简单文件拷贝。架构差异表与同步清单都以 **最新上游 v2.4.2**（2026-11-30）为对比基线；GKMD 的分支点
> 仍是 2.1.0，但表中列出的上游行为已按 2.4.2 更新。
> 由于 GKMD 停留在 1.5.1 派生 API 上，它缺少上游 1.6.0 至 2.4.2 中依赖 2.0 数据模型、UMDF2 驱动或
> 新增 profile 的改动；其中适用于纯 USB/IP 的运行时修复已同步，未同步项见第 7 节。

## 与 HIDMaestro 2.4.2 的差异

### 1. 传输 / 驱动架构

| 维度 | HIDMaestro 2.4.2 | GKMD |
| --- | --- | --- |
| 控制器创建路径 | `HMBackend.Auto` 按 profile 与机器选择后端：带 `usbip` 标记的 profile 走 USB/IP，其余在 x64 上默认 UMDF2、在 Windows on ARM64 上走 USB/IP；也可按 context 或单个 create 强制 `Umdf2` / `Usbip`。`HIDMAESTRO_BACKEND` 只改变 Auto 的结果 | **无分支，全部走 USB/IP**（`CreateController` / `CreateControllerAt` 均调用 `CreateUsbipController`） |
| 驱动模型 | 两套后端：UMDF2 用户模式驱动 `HIDMaestro.dll` + XUSB companion / `xinputhid`（x64 默认），以及 usbip-win2 虚拟主机控制器（ARM64 默认，x64 可选）。无内核态驱动。2.1.0 驱动在创建设备前放弃 power policy，因此 10 个 Xbox 360 profile 能在系统睡眠后存活；2.4.0 起 USB/IP 后端在自己的 root hub 上运行 filter | 纯 USB/IP：Windows 上为 usbip-win2 虚拟主机控制器 + vHCI，Linux 上为主线内核自带的 `vhci_hcd`，**无 UMDF2 驱动、无 INF、无 PnP 设备节点** |
| 设备节点 | UMDF2 路径创建 root-enumerated / SWD PnP devnode，写入 friendly name / ControllerIndex；2.4.2 起蓝牙控制器使用真实蓝牙设备的设备段（经典 `{00001124-...}` / LE `{00001812-...}`，XInput 再带 `&IG_00`），HID 子设备路径因此与真实设备一致；USB/IP 路径是 vhci USB 设备，HID 路径为 `HID\VID_...` | 无 PnP devnode，设备字符串直接来自 USB 描述符 |
| 传输安装 | 2.0.1 起直接嵌入未修改的 x64 / ARM64 `usbip2_ude.inf` / `.sys` / `.cat`，由 SDK 自己注册 host controller devnode（`InstallHostController`）；2.4.0 起把 `usbip2_filter.sys` 作为 `HIDMaestroUsbipFilter` 只挂到自己的 host controller root hub（仅 hub 为空时重启一次），并记录安装内容；不运行厂商安装器，也不安装厂商的扩展 INF | `UsbipDriverInstaller` 在 `Resources/usbip/` 下按构建架构嵌入同样的签名 `usbip2_ude` inf/sys/cat 与 `usbip2_filter.sys`，用 SetupDi 注册 `ROOT\USBIP_WIN2\UDE`，再通过 `UpdateDriverForPlugAndPlayDevices` 安装。不运行 usbip-win2 安装器；filter 作为 `GKMDUsbipFilter` 只挂到 GKMD 自己的 root hub，不碰其它 USB hub。安装记录写入 `HKLM\SOFTWARE\GKMD\Usbip`，`UninstallUsbipBackend` 据此只移除 GKMD 自己的控制器、驱动包与 filter |
| usbip-win2 版本 | 0.9.8.1，x64 + ARM64 载荷 | 0.9.8.1 主机控制器包，每个构建一份（x64 / ARM64）；`VhciClient` 支持 **0.9.8.1 / 0.9.8.0 / 0.9.7.x** 三套请求布局，并探测已安装驱动实际支持的布局 |
| USB/IP 接收模式 | 始终走 IRP 接收路径（`wsk_events` 保持 false），无可选模式 | 0.9.8.x 上新增 `UsbipReceiveMode.LowLatency`（默认）/ `ZeroCopy`；0.9.7.x 始终走 MDL 路径 |
| 安装策略 | 首次需要时静默安装内嵌传输；2.3.0 起 `InstallDriver()` / `IsDriverInstalled` 跟随机器后端（ARM64 上安装 USB/IP），`HMContext.InstallUsbipBackend` 也可显式安装 | 仅**探测**，缺失/过旧时抛 `UsbipInstallRequiredException` / `UsbipRebootRequiredException`，由宿主 App 显式安装 |
| 音频引擎 | 复合 persona 通过 USB/IP 承载 USB Audio，SDK 自动安装传输；2.3.0 起没有音频端点的 USB/IP 控制器 `UsbAudio` 为 null；2.4.0 起 filter 让共享模式播放保持 10 ms 周期 | `UsbAudioEngine?`，仅当 profile 声明了 USB Audio 流接口时才创建 |
| 控制器索引 / 身份释放 | lease + reservation 系统、identity key、多程序并存（无 key 的 1.12.0 程序落在 transport index 64 以上）；2.3.0 起 USB/IP 上的 serial 来自 identity key，UMDF2 上为 `HM-CTL-NNNN` | 先拆 USB/IP 设备再释放索引（避免快速切换时端口复用竞争） |
| 卸载 | `HMUninstall` / `HIDMaestroUninstall.exe` 移除控制器、驱动包、证书、注册表与文件；可移除 usbip-win2 及其 root-hub filter（2.4.0 起只移除 hub 项、服务与镜像，不重启 hub），并且只在设备已离开设备树后才删除其记录 | `UninstallUsbipBackend(force)` 先 detach GKMD 的 import，再移除 GKMD 的 filter、注册的 devnode 和它添加的驱动包，最后删除暂存与安装记录。别的程序装的控制器/驱动包不动；需要重启才能完成的移除会报 reboot。没有独立卸载 exe |
| 架构 | 单个 AnyCPU DLL 内含 x64 与 ARM64 的驱动和传输载荷 | 四个 NativeAOT 构建：Windows x64 / ARM64（各自只内嵌自己那份 usbip-win2 主机控制器包）与 Linux x64 / ARM64（无驱动载荷） |
| 诊断日志 | `DeviceOrchestrator.LogDiag` | 改为 `Debug.WriteLine` |

### 2. Profile 与设备行为

| 维度 | HIDMaestro 2.4.2 | GKMD |
| --- | --- | --- |
| Profile 来源 | `profiles/` 下 356 个 JSON 文件；2.4.2 目录暴露 344 个内建 profile（其中 103 个键盘/鼠标），从 `profiles/**/*.json` 链接；支持运行时自定义 / 提取 profile；严格校验的 source-generated JSON | 由 `StaticProfileRegistry.cs` 以代码构造的 13 个 persona；**无 JSON 目录、无 profile 提取** |
| Profile 校验 | 严格 schema；被拒文件记入 `HMContext.ProfileLoadIssues` 并给出 JSON 路径；代码构造的 profile 抛出带 `ProfileId` / `JsonPath` 的 `HMProfileException` | C# 编译期构造；无 schema / JSON 路径诊断 |
| 设备行为 | 设备即数据：report 字段、feature 应答、协议与 report 程序都是 profile 键，`deviceModelFrom` 提供默认模型；2.4.1 起 `hidPid` / `hidVersionNumber` / `hidProductString` 等键描述 HID 身份与名称，2.4.2 起 `extendedOutputReport.framings` / `packets` 描述蓝牙输出的其他帧式与载波报文；目录内程序编译为代码，目录外 profile 由解释器运行同一套程序 | 固定的 C# builder（`HidDescriptorBuilder`、`HidReportBuilder`、`VendorBlobCodec`）与手写 responder |
| 多控制器设备 | `HMPort` / `HMPortSet` 支持一个 report 内承载多个控制器的适配器、分插器和接收器 | 无 |
| 设备身份 | `identityKey` + lease 让 parent / child / 接口路径 / DirectInput GUID / SDL 路径 / ContainerId / serial 在 dispose、重启、重启系统与驱动升级后保持稳定；2.3.0 起 USB/IP 上的 serial 也来自 identity key | serial 按控制器索引变化；无捕获 serial 的 profile 生成稳定的合成 serial |
| Persona 覆盖 | 344 个 profile：Xbox 360 家族、Xbox One / Series（UMDF2 或 USB/IP）、DualShock 3 / 4、DualSense（USB 与蓝牙）、Switch Pro / Joy-Con / Switch 2 Pro、Valve Steam Controller / Steam Deck、SInput、VR 控制器、方向盘、键盘鼠标、触屏 / 精确触控板 / 笔、Wii U GameCube 适配器、PS Move 等 | 13 个 persona：Xbox 360、Xbox One、Xbox Series X\|S、DualShock 4 v2、DualSense、Switch Pro、Joy-Con L/R、键盘、鼠标、精确触控板、触屏、笔 |
| Xbox One / Series 传输 | UMDF2 上经 `xinputhid` 呈现；2.3.0 起有线 Xbox One / Series 在 USB/IP 上以 GIP 设备呈现（由 Windows 自己的 Xbox 驱动栈绑定）；2.4.1 起有线 Xbox One / Series 在 UMDF2 上的 HID 设备身份为 `045E:02FF`，与真实有线手柄一致 | 以 **GIP 厂商类设备**跑在 USB/IP 上（`045E:02EA` / `045E:0B12`），包含 `[MS-GIPUSB]` 信封 |
| Switch | Switch Pro / Joy-Con / Switch 2 Pro 的蓝牙与 USB 描述符，协议数据在 profile 中 | Switch Pro / Joy-Con 走 USB，responder 在代码侧 |
| 键盘 / 鼠标 | `SubmitKeyboard` / `SubmitMouse` / `SubmitConsumer`、LED 状态、绝对鼠标，以及 103 个真实设备 profile；2.3.0 起 USB/IP 上逐帧确认并在 `Dispose` 时发送释放帧（进程被杀死时不保证释放） | GKME 使用的两个简单内建 persona |
| VR | `HMVR` / `HMVRController` 与 OpenVR 驱动包 | 无 |
| Sony 设备应答 / 报文 | 由 profile 数据提供（firmware info、pairing info、calibration），蓝牙带 CRC-32；2.4.1 起 DualShock 3 发送完整 49 字节原生报文（含 D-pad、模拟 L2/R2、压力、电量与运动），2.4.2 起 DualSense 蓝牙输出按两种 `0x31` 帧式与 `0x32–0x39` 载波状态包解码 | 代码侧 DualShock 4 认证 / 序列号报文与 DualSense 测试指令处理器 |

### 3. GKMD 实现与增强

| 功能 | 相关文件 | 说明 |
| --- | --- | --- |
| USB/IP 上的 GIP | `Usbip/GipProtocol.cs`、`Usbip/GipResponder.cs`、`Usbip/GipLog.cs` | Xbox One（`045E:02EA`）与 Xbox Series X\|S（`045E:0B12`）作为厂商类 USB 设备响应完整 GIP 握手（HELLO / announce / identify / status）、14 字节 `gip_gamepad_pkt_input`、guide 虚拟键，以及主机命令（power / LED / rumble / identify）。Xbox One 以真实手柄的 214 字节 gamepad 元数据为基础，把 PC security opt-out 追加为第 4 个 interface（保留 `INavigationController`），形成 230 字节 blob；此前的 182 字节示例元数据会让 `xboxgip` 在创建设备时 bugcheck。上游 2.3.0 起也在 USB/IP 上呈现 GIP，但走 profile 的 `gipFunction` 模型；本行描述 GKMD 自己的实现与元数据 |
| 可选的 USB/IP 接收模式（Windows） | `Usbip/VhciClient.cs`、`Usbip/UsbipBackend.cs` | 0.9.8.x 上支持 `UsbipReceiveMode.LowLatency`（默认，`wsk_events`）/ `ZeroCopy`（MDL） |
| USB root-hub filter（Windows） | `Usbip/UsbipDriverInstaller.HubFilter.cs`、`Resources/usbip/` | 把 `usbip2_filter.sys` 作为 `GKMDUsbipFilter` 只挂到 GKMD 自己的 root hub。它替 `usbaudio.sys` 回答 `QueryBusTime`（共享模式扬声器流保持 10 ms 周期），并把 select-configuration / select-interface / pipe-reset 转给 host controller。只有 hub 为空时才重启它，并持有与 `VhciClient.Attach` 共享的跨进程门。上游 2.4.0 起也有同类 filter（`HIDMaestroUsbipFilter`）；GKMD 的服务名、安装记录与卸载路径独立 |
| 仅探测的安装策略 | `Usbip/UsbipInstallRequiredException.cs`、`Usbip/UsbipRebootRequiredException.cs` | 库不会在宿主意料之外安装驱动；宿主 UI 可将「需安装 / 需重启」转成提示 |
| 传输管理 API | `GKContext.cs`、`GKUsbipBackendStatus.cs`、`Usbip/UsbipDriverInstaller*.cs` | `GetUsbipBackendStatus()` 报告是否存在、IOCTL ABI（`0.9.8.1` / `0.9.8.0` / `0.9.7.x` / `in-kernel`）、是否 pinned、`NeedsUpgrade`、是否需重启和 filter 状态。`InstallUsbipBackend()` 安装或修复；`UpgradeUsbipBackend()` 把受支持的旧版 usbip-win2 升到 pinned 0.9.8.1；`UninstallUsbipBackend(force)` 只移除 GKMD 自己装的东西（filter、GKMD 注册的 devnode、它添加的驱动包、暂存文件和安装记录）。旧版仍可正常使用并会被自动探测；升级是可选的，只影响 pinned 驱动和 filter |
| Windows on Arm | `Usbip/UsbipDriverInstaller.cs`、`Resources/usbip/arm64/` | 独立的 ARM64 NativeAOT 构建携带 ARM64 `usbip2_ude` 包与 `usbip2_filter.sys`，并导出同一套 C ABI。载荷仍按 **OS** 架构选择：在模拟层运行的 x64 宿主进程也会装 ARM64 驱动（ARM64 Windows 只能加载 ARM64 内核驱动）；若构建带的载荷与机器不匹配，会直接报错，而不是安装一个注定失败的驱动。上游 2.3.0 起也在 ARM64 上通过 USB/IP 运行每个 profile；GKMD 的差异在于自有的载荷选择与 C ABI |
| Linux（内核 `vhci_hcd`） | `Usbip/VhciClient.Linux.cs`、`Usbip/TcpConnectionOwner.Linux.cs`、`Usbip/UsbipDriverInstaller.Linux.cs` | 同一套引擎，无需额外内核驱动：`OP_REQ_IMPORT` 握手在托管代码中完成，socket 通过 sysfs `attach` 交给主线 `vhci_hcd`。`modprobe vhci_hcd` 取代安装器，`/proc/net/tcp` 准入取代 System PID 规则，detach 会等待内核的异步断开 |
| 代码定义的 profile 注册表 | `StaticProfileRegistry.cs` | 内建 persona 就是普通 C# 代码，不依赖 JSON 或反射 |
| 代码侧 Sony 处理器 | `Usbip/SonyTestCommandHandler.cs`、`Usbip/UsbipEmulatedDevice.cs` | DualSense 测试指令（torch/telemetry、Type2 tracability、BT MAC/patch、电池电压）与 DualShock 4 `0x20` / `0x81` feature report（`0x03030301` challenge response） |
| 高分辨率滚轮 | `UsbConfigurationSpec.ResolutionMultiplier` | 应答 `GET/SET_REPORT(Feature, 0)`，枚举时默认高分辨率 |
| 纯音频 USB 设备（UAC1） | `GKAudioStreamOptions.cs`、`UsbAudioDescriptorBuilder.cs`、`GKProfileBuilder.cs`、`Usbip/UsbAudioEngine.cs`、`Usbip/UsbipEmulatedDevice.cs` | `AudioOutput()` / `AudioInput()` 生成完整的 UAC1 Audio Control 拓扑、Audio Streaming 接口、Type I PCM 格式与等时端点（无需 HID 描述符），可自定义声道数、采样率、位深、声道角色、Feature Unit 静音/音量以及总线速度/供电；非整千采样率按分数累加器逐包分配帧数，端点 `SAMPLING_FREQ` 请求返回配置速率 |
| NativeAOT / C ABI | `GKMD.csproj`、`Native/GKMDNative.cs`、`Native/gkmd.h` | `PublishAot=true`；每个产物都是导出 `gkmd_*` 的 native 共享库；仅对基于反射的 layout JSON 路径做局部抑制 |
| GKME 集成 | `GKME.csproj` | GKME 把 GKMD 源码编译进自己的 AOT 镜像；发布产物是 native C ABI 库 |

#### 纯音频 USB 设备（UAC1）

`GKProfileBuilder.AudioOutput(...)` 与 `AudioInput(...)` 把一个 profile 构造成纯音频 USB 设备：生成设备描述符、Audio Control 接口（拓扑、终端、可选 Feature Unit）以及每个方向的 Audio Streaming 接口（alt 0 零带宽 / alt 1 等时端点），不需要 HID 报告描述符，也不能与 `.Descriptor(...)` 同时使用。`GKAudioStreamOptions` 支持 `.Channels(1-255)`、`.SampleRate(...)`、`.Bits(8/16/24/32)`、`.Roles(...)`、`.ChannelConfig(...)`、`.Controls(false)`、`.Mute(...)` 和 `.Volume(minRaw, maxRaw, resolutionRaw, currentRaw)`；`.AudioBusSpeed("high" | "full")`（默认 `"high"`）与 `.AudioPower(mA, selfPowered)` 控制端点 `bInterval` 和配置属性。另有快捷重载 `.AudioOutput(channels, sampleRateHz, bitsPerSample, controls)`。单个 1 ms 等时事务超过 1023 字节的格式会在 `Build()` 时被拒绝。

```csharp
var audio = new GKProfileBuilder()
    .Id("my-usb-dac")
    .Name("My USB DAC")
    .Vid(0x1234)
    .Pid(0x5678)
    .ProductString("GK USB Audio")
    .ManufacturerString("GK Labs")
    .SerialNumberString("GK-AUDIO-0001")
    .AudioOutput(o => o.Channels(4).SampleRate(48000).Bits(16)
        .Roles("speakerLeft", "speakerRight", "hapticLeft", "hapticRight")
        .Volume(-25600, 0, 256, 0))
    .AudioInput(o => o.Channels(2).SampleRate(44100).Bits(16).Mute(false))
    .AudioBusSpeed("high")   // 或 "full"
    .AudioPower(100)         // 默认 100 mA bus-powered
    .Build();

using var ctx = new GKContext();
using var ctrl = ctx.CreateController(audio);

ctrl.UsbAudio!.Output.FramesReceived += (_, pcm) => { /* 交错 PCM */ };
ctrl.UsbAudio.Microphone.Submit(micPcm);
```

纯音频 profile 没有 HID 描述符（`IsDeployable == false`），但携带 `UsbConfiguration`，因此可以通过 `GKContext.CreateController` / `CreateControllerAt` 部署；`FromProfile(...)` 会往返保留音频格式、声道角色与 Feature Unit 状态。`GKController.UsbAudio` 在纯音频 profile 上非空：`Output` 暴露声道数、采样率、位深与 `FramesReceived`，`Microphone` 通过 `Submit(...)` 提供 PCM。采样率不是 1000 的整数倍（如 44.1 kHz）时，IN 等时包按分数累加器在 44/45 帧之间分配，并在 URB 的逐包实际长度中分别上报；没有中断 IN 端点的纯音频设备不会启动共享内存输入泵。

### 4. GKMD 未采用的上游工作（1.6.0 → 2.4.2）

以下上游工作没有进入 GKMD；其中适用于纯 USB/IP 的运行时修复已在第 7 节列出：

- **1.6.0 – 1.7.3**：虚拟 VR 控制器与 OpenVR 驱动、Valve persona（Steam Controller、Steam Deck）、Steam Controller 2 raw report、Xbox 360 家族的 WGI gamepad 呈现、legacy `GetControllerState`、原生二进制版本标记。
- **1.8.0 – 1.12.0**：身份 / 音频 / DualShock 4 修复（其中与 USB/IP 相关的**已同步**，见下文）、带 motion 的 Switch 2 Pro（1.11.0）、103 个键盘/鼠标 profile 与键盘鼠标 API（1.12.0），以及其它 catalog 与 persona 工作。
- **2.0.0**：devices-as-data 的 report 字段、feature 应答、协议与 report 程序；`ProgramForm` 编译器 / 解释器；`deviceModelFrom` 模型；带 JSON 路径的严格 profile 校验；`HMPort`；identity key 与 lease；`HMBuildInfo`；NativeAOT 支持；ARM64 驱动/传输载荷；Wii U GameCube 适配器；PS Move 与 DualShock 3 的数据化形态；337 个 profile 目录。
- **2.0.1 – 2.0.3**：不运行 usbip-win2 安装器而直接安装其 host controller 文件这一点，**已在 GKMD 需要的窄范围内同步**（签名 `usbip2_ude` 包 + SetupDi 注册，见第 3 节）；`HMUninstall` / `HIDMaestroUninstall.exe`、移除 usbip-win2 host controller 与厂商 root-hub filter，以及 Valve persona 修正未同步。
- **2.1.0**：新驱动构建（放弃 power policy，使 Xbox 360 家族在睡眠后存活）、所有驱动宿主进程使用 `UmdfHostPriority = PriorityHigh`、设备时钟使用最高优先级、先询问设备再删除且在拒绝时后台重试的移除/清理规则、更长的 `hmswd.exe` 与 `pnputil` 等待、Xbox 360 companion 按 xusb22 规则完成所有读者的等待、profile 对象改为快照返回，以及 VR submit / haptic slot 加锁。适用于纯 USB/IP 引擎的零分配 USB/IP 与 submit 路径**已同步**（第 7 节）；依赖驱动帧缓存或每连接 URB 归属的 2.1.0 时序修复未同步。
- **2.2.0 – 2.4.2**：SInput persona、`HMBackend` 与 Windows on ARM64 上全 profile 的 USB/IP 呈现、Xbox 360 / GIP 的 USB/IP 设备函数、USB 记录账本、触屏 / 精确触控板 / 笔与 1024 字节报文、Xbox 控制器命名与 `045E:02FF` HID 身份、DualShock 3 原生报文、DualSense 蓝牙输出与蓝牙设备路径。这些依赖 2.0 数据模型、UMDF2 驱动或新增 profile，未移植；其中适用于纯 USB/IP 的运行时修复**已同步**（第 7 节）。

2.0.0 的 **USB/IP 运行时**修复**已同步**（仅接受 host controller 导入、握手超时与并发上限、死服务清扫、按 location 拆除、释放与音频事件加固；见第 7 节同步清单），2.0.x 与 2.1.0 的零分配帧、输出、control 与 submit 路径也已移植。GKMD 未采用的是 2.0 数据模型、identity / lease 系统、上游完整的 `HMUninstall` 记录 / 证书 / 文件清理，以及其余 2.1.0 驱动侧与 USB/IP 时序修复；2.2.0–2.4.2 的 profile 与双驱动工作同样未移植（第 7 节）。

GKMD 仍然保留仅探测策略、从内嵌签名包直接安装 host controller 的路径（不运行厂商安装器）、代码定义的静态注册表和 1.x 派生的控制器 API。

### 5. 构建 / 工程差异

| 维度 | HIDMaestro 2.4.2 | GKMD |
| --- | --- | --- |
| 产物 | 类库 `HIDMaestro.Core.dll` | NativeAOT 共享库：`GKMD.dll`（Windows）/ `libGKMD.so`（Linux） |
| TargetFramework | `net10.0-windows10.0.26100.0` | `net10.0-windows`（Windows）与 `net10.0`（Linux），由同一个工程构建 |
| Platform | AnyCPU | x64 与 ARM64，每个 RID 一个 NativeAOT 构建 |
| 命名空间 | `HIDMaestro` / `.Internal` / `.Internal.Usbip` | `GKMD` / `.Internal` / `.Internal.Usbip` |
| 目录结构 | `sdk/HIDMaestro.Core/` + `Internal/` + `Internal/Usbip/` + `ProgramForm/` + `Internal/Uninstall/` | 扁平化到根目录 + `Usbip/` 子目录 |
| 驱动资源 | 嵌入 UMDF2 驱动 + XUSB companion + SWD helper + INF + 签名/编目工具 + OpenVR 驱动 + `usbip2_ude` 文件 + `usbip2_filter.sys`，x64 与 ARM64 各一套 | **不嵌入 UMDF2 驱动及签名/编目工具**；每个构建嵌入 `Resources/usbip/` 下对应架构的签名 `usbip2_ude` inf/sys/cat 与 `usbip2_filter.sys`，外加 `THIRD-PARTY-NOTICES.txt` |
| usbip-win2 获取 | 构建时由 `prepare_usbip.ps1` 解包固定版本的 0.9.8.1 安装器，生成各架构 host controller 文件 | 解包后的 0.9.8.1 文件直接提交在 `Resources/usbip/`；哈希记录在 `UsbipPackage.json`，运行时再次校验。无下载目标 |
| Profile 来源 | `profiles/` 下 356 个 JSON 文件；2.4.2 目录暴露 344 个内建 profile，以 source-generated JSON 编译进程序集 | 无 JSON 资源，由 `StaticProfileRegistry.cs` 代码构造 |
| 资源逻辑名 | `HIDMaestro.*` | `GKMD.Resources.*` |
| 运行时标识 | `Global\HIDMaestro*`、`HIDMAESTRO_TIMEOUT_SCALE`、`HKLM\SOFTWARE\HIDMaestro*` | `Global\GKMD*`、`GKMD_TIMEOUT_SCALE`、`HKLM\SOFTWARE\GKMD*` |
| 双阶段构建 | 需要（先为 x64/ARM64 构建 UMDF2 驱动、companion、SWD helper 与 OpenVR 驱动，再构建 SDK） | 不需要，资源为固定文件 |
| 版本 | `2.4.2` | `4.13.0.0`（跟随 GKME） |
| AOT / trimming | `IsAotCompatible=true`；source-generated JSON、`LibraryImport`，AOT 分析器把警告当构建失败；可直接 NativeAOT 发布 | `PublishAot=true`；每个发布产物都是 native，并通过 `gkmd_*` C ABI 导出；`GKLayoutLoader.cs` 中基于反射的 `System.Text.Json` 局部抑制 |
| ARM64 | 单个 DLL 内含 x64 与 ARM64 驱动/传输载荷；2.3.0 起每个 profile 都能在 ARM64 的 USB/IP 后端运行 | 四个 NativeAOT 构建；Windows ARM64 构建只内嵌 ARM64 主机控制器包，载荷按 OS 架构选择 |
| 宿主集成 | 通用 SDK | GKME 把源码编译进自己的 AOT 镜像；zip 的使用者通过 `gkmd_*` C ABI 调用 |

### 6. 未从 1.5.1 基线继承的组件（附录）

这些组件存在于 1.5.1 基线。上游 2.4.2 仍保留其中大部分（若干已扩展；`SwitchProPacker` 已被 profile state block 取代）；GKMD 均不包含。

| 文件 / 功能（上游存在） | 原有职责 |
| --- | --- |
| `HMDeviceExtractor.cs` | 从已连接物理 HID 设备提取完整 profile（枚举 + 重建描述符） |
| `HMHidDeviceInfo.cs` | `ListDevices()` 的轻量 HID 设备信息 DTO |
| `HMPidState.cs` | PID FFB 公共类型（`PidLoadStatus`、`PidStateFlags`、`HMPidBlockLoad`） |
| `Internal/DeviceManager.cs` | 基于 `CM_Register_Notification` 的事件驱动 PnP 设备管理 |
| `Internal/DeviceNodeCreator.cs` | 创建 root-enumerated 虚拟 PnP 设备节点（含 xinputhid / Xbox legacy / 普通 HID 三条枚举路径） |
| `Internal/DeviceOrchestrator.cs` | controller 从 profile 到活设备的 setup/teardown 编排、companion 创建、orphan sweep、GameInputService 预热 |
| `Internal/DeviceProperties.cs` | 通过 `CM_Set_DevNode_PropertyW` 设置 FriendlyName / DeviceDesc / BusReportedDeviceDesc |
| `Internal/DriverBuilder.cs` | 自包含 UMDF2 驱动安装器（解压、自签证书、签名、编目、pnputil 部署、same-version 快速路径） |
| `Internal/EmbeddedManifest.cs` | 嵌入驱动安装载荷的稳定 SHA-256，供 `FullDeploy` 快速短路 |
| `Internal/HidDescriptorReconstructor.cs` | 从 Windows preparsed-data 重建 HID report descriptor |
| `Internal/HidDeviceEnumerator.cs` | SetupAPI + `Hid_*` 枚举已连接 HID 设备 |
| `Internal/HidPreparsedData.cs` | Windows HID preparsed data 二进制布局镜像 |
| `Internal/PidReportIdExtractor.cs` | 遍历 report descriptor 找出 PID Pool/State/BlockLoad 的 Report ID |
| `Internal/PnputilHelper.cs` | `pnputil /enum-drivers`、`/delete-driver` 的结构化封装 |
| `Internal/SwdDeviceFactory.cs` | 通过 `hmswd.exe`（`SwDeviceCreate`）创建 SWD 设备以获得真实 ContainerId |
| `Internal/SwitchProPacker.cs` | SDK 侧 Switch Pro 0x30 body 打包 + HD 震动幅度解码（逻辑已迁入设备模拟器端） |
| 功能：PID FFB 共享段 | `SharedMemoryIO` 中整套 `GKMD_PidState<N>` section、`PublishPidPool/BlockLoad/State`、`GetCurrentPidBlockLoad`、`WritePidReportIds` |
| 功能：profile 磁盘/嵌入加载 | `GKContext.LoadProfilesFromDirectory`、`ProfileDatabase.Load/LoadEmbedded` |
| 功能：UMDF2 生命周期 | `InstallDriver` 的 ghost sweep / `FullDeploy`、`_batchDisposing`、`RemoveOrphanHidChildrenBatch`、后台预热任务 |
| `HIDMaestro.Core.csproj` | 上游 SDK 工程文件，由 `GKMD.csproj` 取代 |

### 7. 相对 1.5.1 基线的文件级改动（附录）

以下是 GKMD 对 1.5.1 文件所做的改动。上游 2.4.2 此后已重写其中许多文件，因此本表记录的是 GKMD 的派生过程，而非 2.4.2 的当前实现。

| 文件 | 主要变更 |
| --- | --- |
| `GKContext.cs` | 删除构造函数后台预热；`IsDriverInstalled` → `UsbipBackend.IsAvailable`；`InstallUsbipBackend` 改为 `Install(interactive:false)` 并失败抛异常；`InstallDriver` → `EnsureInstalled()`（不再自动安装）；`RemoveAllVirtualControllers` → `UsbipBackend.DetachAllOwned`；`LoadDefaultProfiles` 改用 `StaticProfileRegistry`；删除 `LoadProfilesFromDirectory`；`CreateController/CreateControllerAt` 一律走 USB/IP 且允许仅有 USB 配置（无 HID 描述符）；`FinalizeNames` 变为 no-op |
| `GKController.cs` | `_reportBuilder` 可空、新增 `_rawReportBuffer`；`SubmitState` 对无 HID 的厂商 profile 直接返回，Switch persona 例外，会打包 48 字节 Nintendo body（`_switchBodyBuffer`）；删除全部 PID 发布 API；Switch 报文整形位于设备模拟器；`UsbAudio` 仅在有音频流接口时创建 |
| `ControllerProfile.cs` | 新增 `SerialNumberString`；删除 `Backend` / `RequiresUsbipBackend`；`UsbConfiguration` 变为每个 profile 都携带的描述符集；`GetOrBuildReportBuilder()` 可返回 null；**删除整个 `ProfileDatabase` 类**；`FieldSpec` 新增 `Divisor` / `FullValue`，用于同步自 1.10.0 的 DualShock 4 修复 |
| `SharedMemoryIO.cs` | **删除 PID 状态整套**：PID_STATE 尺寸/偏移常量、`EnsurePidStateMapping`、`WritePidPool/BlockLoad/State`、`ReadPidBlockLoad`、`WritePidReportIds` 及相关句柄与释放逻辑 |
| `UsbConfigurationSpec.cs` | 新增 `InputReportSize`、`VendorRequests`（含 `VendorControlRequest` 类型）、`Gip`、`ResolutionMultiplier`；注释改为 USB/IP persona 描述符集 |
| `UsbDescriptorSet.cs` | `ReportDescriptor` 可空、新增 `HasHidInterface` / `InputEndpoint`；解析厂商 0x21 class descriptor；HID 接口改为可选；新增 `GetClassDescriptor`；iSerial 返回真实序列号；按控制器索引变化已捕获的 serial，并为无 serial 的 profile 提供稳定的合成 serial（上游 1.8.0 身份修复） |
| `UsbipBackend.cs` | `Attach` 传 `UsbipReceiveMode.LowLatency`；死服务清扫只拆除没有监听者的 import、只取消死 location 的 attempts；attach 失败会清理抢先进入的 import；`UsbipBackendHandle.Dispose` 按 location 拆除、等待其离开列表（含一次重试）并取消其 attempts |
| `UsbipDriverInstaller.cs` | 固定 **0.9.8.1** 并校验暂存包的逐文件 SHA-256；`EnsureInstalled` 改为纯探测，抛「需安装 / 需修复 / 需重启」异常；`Install` 注册 host controller devnode 并通过 PnP 安装内嵌包（不运行厂商安装器）；保留 `NeedsRebootThisBoot`、`WaitForCurrentAbi`、`IsCurrentAbi`；调用 `VhciClient.IsCurrentAbi()`，使 0.9.8.1 / 0.9.8.0 / 0.9.7.x 都能被识别；`StampOwnerHardwareId` 枚举 `ROOT\USB\0000..000F` 并逐个打标 |
| `Usbip/UsbipDriverInstaller.HostController.cs` | 新增：把签名 `usbip2_ude` inf/sys/cat 暂存到仅管理员可写的 `%ProgramData%\GKMD\usbip\<version>-<arch>`，逐个校验哈希；枚举现有 `ROOT\USB` 控制器；用 SetupDi 注册 `ROOT\USBIP_WIN2\UDE`；用 `UpdateDriverForPlugAndPlayDevices(INSTALLFLAG_FORCE)` 安装；并补完被中断的安装。`Global\GKMD-USBIP-INSTALL` 互斥锁在全机范围串行化该过程 |
| `Usbip/UsbipDriverInstaller.HubFilter.cs` | 新增：把 `usbip2_filter.sys` 写到 `%SystemRoot%\System32\drivers\GKMDUsbipFilter_<hash8>.sys`，创建按需启动的内核服务 `GKMDUsbipFilter`，只写进 GKMD 自己 root hub 的 `UpperFilters`，并仅在 hub 为空时重启它；`Global\GKMD-USBIP-HUBRESTART` 门与 `VhciClient.Attach` 共享；加载失败的 filter 会从列表中移除并记录，当前 pin 不再重试 |
| `VhciClient.cs` | 支持**三套 vHCI 布局**并探测已安装驱动的那一套：0.9.8.1（`plugin_hardware` 1124、stop 1108、行 1132，`port` 后新增 `location_hash`）、0.9.8.0（1120 / 1104 / 1128）、0.9.7.x（1100 / 1104 / 1108，无 `wsk_events`）；`Attach` 新增 `UsbipReceiveMode` 参数；`Detach` 将 ≤0 归一化为 `PORT_ALL(-1)`；新增 `WaitForPortDetached`、`DetachLocation`、`FindLocation`、`SamePort`、`WaitForLocationDetached`、批量 `StopAttachAttempts`、`IsCurrentAbi`、`InstalledLayout`、`UsbipReceiveMode` |
| `UsbipServer.cs` | `Unregister` 增加身份校验（防止旧设备误删新设备）；新增仅接受 host controller 的导入、握手超时与并发上限、GKMD 独立端口段与 OS 分配回退、未知 bus id 的 re-attach 取消、应答失败时的 claim 清理，以及设备 Dispose 后结束 import；等时 IN 的 `RET_SUBMIT` 接收并上报逐包实际长度与总 `actual_length` |
| `Usbip/TcpConnectionOwner.cs` | 新增：通过 `GetExtendedTcpTable` 把已接受的 loopback 连接映射到所属 PID，只有内核 WSK 连接（System，PID 4）可以导入 |
| `UsbipEmulatedDevice.cs` | 新增 GIP / Switch 两条 input pump 分支、厂商类不透明上报、`vendorRequests`、Resolution Multiplier、DS4 0x20/0x81、DualSense 测试指令；仅应答 `InputEndpoint`；`Audio` 可空；重连/重置清理；GIP 错误日志；同步上游 1.10.0 的 DualShock 4 `0x01` 偏移与 `0x05` 校准；把接口 / alt setting 传给音频引擎；新增 `IsDisposed` / claim 检查、会唤醒输入泵的幂等 `Dispose`，以及描述符未声明 input report ID 时的 STALL；端点 `SAMPLING_FREQ` 应答读取配置采样率而非硬编码 48 kHz；没有中断 IN 端点的纯音频设备不启动共享内存输入泵 |
| `Usbip/GipResponder.cs` | Xbox One 以真实手柄的 214 字节 gamepad 元数据为基础，把 PC security opt-out 追加为第 4 个 interface（保留 `INavigationController`），重算 device / total / client-command 偏移后形成 230 字节 blob；Xbox One 的 `InputReportSize` 从 18 修正为 14。此前的 182 字节示例元数据会让 `xboxgip` 在创建设备时 bugcheck |
| `Usbip/UsbAudioEngine.cs` | 版本语义跟随 0.9.8.x；`DeviceOrchestrator.LogDiag` → `Debug.WriteLine`；旧 filter 不转发 `SET_INTERFACE` 时，根据等时传输推断流的开启/关闭（上游 1.10.0 修复）；针对 0.9.8.1 filter 使用 bmRequestType 0x80；control 与 stream 变化在专用 event thread 上按主机顺序触发，handler 异常会被丢弃；采集侧按精确采样率与分数累加器分配每 1 ms 包的帧数与逐包实际长度（支持 44.1 kHz 等非整千采样率）；按端点地址向 `SAMPLING_FREQ` 请求提供配置采样率 |
| `GKAudioStreamOptions.cs` | 新增：单个音频方向的公开配置项（声道数 1–255、采样率、8/16/24/32 位位深、`wChannelConfig`、声道角色、UAC1 Feature Unit 开关/静音/音量原始值） |
| `UsbAudioDescriptorBuilder.cs` | 新增：从 `AudioOutput` / `AudioInput` 选项生成纯音频 UAC1 设备描述符、Audio Control 拓扑与 Feature Unit、Audio Streaming 接口 / Type I 格式 / 等时端点，以及结构化 `UsbConfigurationSpec`；单个 1 ms 事务超过 1023 字节时抛出异常 |
| `GKProfile.cs` | 删除 `Backend` / `RequiresUsbipBackend`；`Connection` 改用 `IsNullOrEmpty` 判空；文档由「profile JSON」改为「catalog / 内建」 |
| `GKLayoutLoader.cs` | 增加 `IL3050` / `IL2026` 抑制与 `System.Diagnostics.CodeAnalysis`，适配 AOT / 裁剪 |
| `OemNameOverrideStore.cs` | 增加 `CA1416`（仅 Windows）平台兼容抑制 |
| `GKUsbAudio.cs` | 注释更新；`device.Audio` 改为可空后加 `!`；公开音频事件按 handler 逐个触发，异常被丢弃而不是结束音频线程或连接 |
| `VendorBlobCodec.cs`、`VendorBlobProgram.cs` | 同步上游 1.10.0 的 DualShock 4 修复：`uint16-le` 传感器时间戳、触摸包计数器、电量 `fullValue`、cable 位，以及按 8 位触发值判定 `LT_DIGITAL` / `RT_DIGITAL` |
| `HidReportBuilder.cs`、`HidDescriptorBuilder.cs`、`GKOutputDecodedEventArgs.cs`、`GKOutputEncoder.cs` | 仅措辞/微小空判断语法，无功能变化 |
| `GKProfileBuilder.cs` | 新增 `SerialNumberString(...)`、`AudioOutput(...)` / `AudioInput(...)`（回调与快捷重载）、`AudioBusSpeed(...)` 和 `AudioPower(...)`，用于构造纯音频 UAC1 profile；禁止与 HID 报告描述符同时使用；`FromProfile(...)` 往返保留音频流格式、声道角色、Feature Unit 状态、总线速度与供电 |
| `GKGamepadState.cs`、`GKLayout.cs`、`GKOemNameOverride.cs`、`GKOutputPacket.cs`、`TimeoutScale.cs`、`UsbipProtocol.cs` | 除命名空间外**无差异** |

#### 已同步的上游修复（1.5.1 → 1.12.0）

只采纳适用于纯 USB/IP 架构的修复：

- **音频流推断**（`9306fc3`）：usbip-win2 0.9.8.1 搭配旧 filter 驱动时收不到 `SET_INTERFACE`；引擎改为在首次等时传输时开启流，并在传输停止约 200 ms 后关闭；已经收到过 `SET_INTERFACE` 的接口仍只由它决定状态。
- **每控制器稳定 serial**（`46054b8`、`a396741`）：USB serial 按控制器索引变化；无捕获 serial 的 profile 生成稳定的合成 serial。Windows 以它作为 USB 实例 ID，而不再依赖 vhci 端口。
- **DualShock 4 报文**（`fd86c1a`）：`0x01` 各字段落在 SDL/Linux 读取的偏移；传感器时间戳按 16/3 µs 递增；电量/充满/cable 与触摸字段符合真实手柄；`LT_DIGITAL` / `RT_DIGITAL` 按 8 位触发值判定；校准改为单位校准（8192/g、16/°/s），并提供 DS4 的 `0x05` 顺序。

#### 已同步的上游 USB/IP 修复（1.12.0 → 2.1.0）

以下 2.0.x 与 2.1.0 改动完全位于 USB/IP 传输与设备层，不依赖 2.0 数据模型，因此已移植：

- **仅接受 host controller 导入**（`TcpConnectionOwner`）：只有连接客户端属于 System 进程（PID 4，内核 WSK 连接的表现）时才接受 `OP_REQ_IMPORT`。本机其它程序不能再从另一个进程导入 persona。
- **握手限制**：连接必须在 5 秒内完成导入握手；同时最多 16 个握手，超出且不是 host controller 打开的连接会在不创建线程的情况下关闭。
- **死服务清扫**：只拆除端口上没有监听者（或本进程自己的端口上未导出的 bus id）的 import，并且只取消这些死 location 的 re-attach attempts。其它正在运行程序的 server 和 import 不会被触碰。
- **按 location 拆除**：`DetachLocation` / `FindLocation` / `WaitForLocationDetached` 按 `(host, server 端口, bus id)` 拆除与等待，而不是按可能已被其它设备复用的 vhci 端口。
- **注册闸门**：清扫期间新的注册会等待，避免新设备 attach 到清扫即将拆除的位置。
- **attach / import 清理**：attach 失败会拆除抢先进入的 import 并取消其 attempt；server 在发送 import 应答前就持有 device claim，因此应答发送失败也不会让 bus id 永久停在 `ST_DEV_BUSY`。
- **释放**：被 Dispose 的设备会结束其打开的 import；handle 按 location 拆除并取消该 location 的 attempts；`Dispose` 会唤醒输入泵，而不再等满 500 ms 的帧等待；第二次 `Dispose` 直接返回。
- **音频事件隔离**：control 与 stream 变化在专用 audio event thread 上按主机顺序触发，慢 handler 不会阻塞连接 reader 或音频泵；handler 抛出的异常会被丢弃，而不是结束连接或进程。
- **GET_REPORT(Input)**：HID 描述符未声明的 report ID 返回 STALL，而不是最后一份报文。
- **USB/IP 传输零分配**：命令 reader 自带接收缓冲，并复用 OUT 数据、等时描述符与包数组；输入泵在自己的缓冲里构建每一帧，队列中的帧在被读取应答或淘汰后归还缓冲池；Switch 与 GIP 帧就地构建；control 应答（描述符、状态、配置、接口、UAC 值、`GET_REPORT` 与 Sony feature stub）从设备自有缓冲或栈上发出，vendor 表的十六进制应答在构造时解码一次；audio URB 池化，包与 PCM 数组复用。
- **submit 路径零分配**：`WriteInputFrame` 通过 section 指针写入、接受 span，seqlock 只用一个 write barrier 加一次 release store，`SetEvent` 门铃移出内联；`SubmitRawReport` 对没有固定字节的帧直接从调用方 span 写入；`SubmitState` 只在扩展 codec 与 XUSB GIP 块真正使用时才解析六个 simple slot，描述符路径由 `BuildReportInto` 自己读取轴值；`HidReportBuilder.WriteBits` 用一次掩码读改写写入任意 1–32 位字段，而不是逐位循环。
- **输出按序投递（2.1.0）**：输出 ring 的 slot 在重填前先清零序号并加 barrier，落后 64 个包的读者不会把两个包混在一起通过两次校验。

#### 已同步的上游 USB/IP 修复（2.2.0 → 2.4.2）

以下 2.2.0–2.4.1 改动只涉及 USB/IP 传输、清扫与设备应答，不依赖 2.0 数据模型、UMDF2 驱动或新增 profile，因此已移植；2.4.2 没有落入这一层、可移植的修复（见下文）。

- **连接表重试**（`TcpConnectionOwner`）：一次查找找不到 owner 时最多重读三次；每次重读的备用空间从 64 行递增到 8192 行。另记录「空间不足」与「没有对应连接」两种失败计数，便于诊断。
- **退出程序的残留 attach**（`EndConnectionsToExitedServers`）：attach 前结束 host controller 与已退出 GKMD 进程之间仍建立的连接。被杀死在 import 握手内的进程会永久占住 host controller 的 attach 路径；结束该连接后，握手失败、请求返回，后续 attach 不再挂起。只结束 System 进程一侧、对端属于 GKMD 端口、且对端进程已有退出码的连接。
- **按连接探测存活**：清扫不再读取 TCP listener 表（在某些机器上会漏掉其它进程的 loopback listener），改为同时向所有相关端口发起带 `SIO_TCP_INITIAL_RTO`（关闭 SYN 重传）的 connect；成功即视为存活。死端口在 1 秒预算内并行失败，首个 create 不再等待数秒。
- **USB 2.0 端口计数**：从 host controller 的根集线器读取真正加载的 USB 2.0 端口数（不支持 USB 3、支持 USB 2.0 的端口），根集线器不回答时回退到驱动对 `NumberOfUsb20Ports` / `NumberOfUsb30Ports` 的规则；只把低于 SuperSpeed 的 import 计入。端口已满时 create 在 attach 前按名称拒绝，attach 失败时再检查一次。
- **中断 IN 读取长度**：每个挂起的 interrupt IN URB 记住自己的 `TransferBufferLength`，输入泵、协议应答与排队帧的应答都不发送超过该长度的字节。
- **扩展报文长度校验**：带 HID 接口的设备只发送与所声明输入报文长度一致的扩展帧；其它长度的帧不发送，最后一份报文继续服务读取与 `GET_REPORT(Input)`。
- **无 Report ID 的输出报文**：描述符没有 `0x85` 项的设备在 interrupt OUT 与 `SET_REPORT` 上发布 report ID 0 和完整数据，不再把第一个数据字节误当成 report ID；键盘、鼠标与原始 Xbox 360 输出因此与 UMDF2 驱动的 ring 内容一致。
- **精确触控板 / 触屏 / 笔**：新增 `precision-touchpad`、`touchscreen`、`pen` 三个内建 persona；`HidDescriptorBuilder` 可生成三种 digitizer 描述符及 Windows 启动时读取/写入的 feature 应答（含 257 字节触控板认证报告）。`GKController.SubmitTouch` / `SubmitPen` 按描述符打包 contacts 与笔状态，`TouchDeviceMode` 暴露 Windows 写入的 Device Mode。
- **1024 字节输入通道**：GKMD 没有 UMDF2 驱动，不需要上游单独的 wide-frames section；输入 section 的扩展通道从 80 字节扩到 1024 字节，完整承载 10 指触屏的 104 字节报文与 257 字节 feature 应答。多帧 touch 提交通过进程内 input-read 事件逐帧交付，避免后一帧覆盖前一帧。
- **GKMD 自有 root hub 上的过滤器**：`usbip2_filter.sys` 嵌入程序集，并以 `GKMDUsbipFilter` 服务只写入 GKMD 自己 host controller 的 root hub `UpperFilters`。它替 `usbaudio.sys` 回答 `QueryBusTime`，共享模式播放不再把扬声器流按 20 ms 成对提交；同时把 select-configuration / select-interface / pipe-reset 转给 host controller。只有 hub 上没有设备时才为加载 filter 重启它，并持有与 `VhciClient.Attach` 相同的跨进程门。厂商的扩展 INF（会给所有 USB 3 root hub 加 filter）从不安装。

另有一项 GKMD 自身的调整：server 监听自己的 `37286..37301`，避开 HIDMaestro 的 `18509..18524` / `28509..28524` 与 FlexInput 的 `18008`，两者可并存而不会互相接管对方的 import。该段用完后回退到 OS 分配的 loopback 端口。

以下改动不适用或不属于 GKMD 的纯 USB/IP 运行时，因此未同步：owner record 与 transport index lease（身份/多程序系统）、完整的 `HMUninstall` / 移除系统及其记录账本（GKMD 有窄范围安装记录和 `UninstallUsbipBackend`，但没有证书/文件/身份清理）、2.0 数据模型，以及 2.1.0 的驱动侧工作（power policy、宿主与时钟优先级、移除重试、helper / `pnputil` 等待、xusb22 读者规则）。依赖驱动帧缓存或每连接 URB 归属的 2.1.0 USB/IP 时序修复同样未移植：手柄输入泵仍保留短队列并取最旧的一帧，而不是替换未被读取的那一帧；旧连接在释放设备之后才清空已挂起的读，新 import 可能在该窗口内 claim；unlink 仍只是移除已挂起的读并返回 `-ECONNRESET`，而不是丢弃已被取走的读的应答并在其后返回 0；audio URB 不携带其连接；attach 布局探测与 TCP 表大小未缓存。上游的 ARM64 **驱动**载荷同样未同步，但 GKMD 在同一个程序集的独立 ARM64 构建中内嵌上游 ARM64 **主机控制器包**，因此已支持 Windows on Arm。

2.2.0–2.4.1 中下列 USB/IP 层工作同样未进入 GKMD，因为它们依赖 2.0 数据模型、UMDF2 驱动或 GKMD 未内建的 profile：

- **XUSB / GIP 设备函数**：上游把 `xusbCompanion` 与 `xinputhid` profile 作为模型数据（`usbFunction` / `gipFunction`）在 USB/IP 上呈现；GKMD 的 Xbox 360 / One / Series persona 已有自己的描述符与 GIP responder，且没有对应的 JSON 模型。
- **USB 记录账本与 node stamp**：`UsbRecords`、`UsbNodeStamp`、`UsbPresentation`、`UsbipRemoval` 服务于 2.0 的 owner record、`xinputhid` 命名与卸载；GKMD 有窄范围安装记录和 `UninstallUsbipBackend`，但没有设备账本或身份/移除记录。
- **PID 块**：`UsbipEmulatedDevice.Pid` 为带 PID usage page 的 profile 提供 FFB feature 块；GKMD 的静态 profile 没有 PID 设备。
- **创建设备后的 HID collection 等待与首次安装等待**：它们依赖 `DeviceOrchestrator` 的 PnP 观察；GKMD 在 attach 返回后即交回控制器。

#### 2.4.2 的改动与适用性（未同步）

2.4.2 只调整双驱动体系下的蓝牙设备呈现与 profile 数据，不涉及 GKMD 的纯 USB/IP 运行时：

- **DualSense 蓝牙输出**：`dualsense-bt`、`dualsense-bt-full`、`dualsense-edge-bt` 现在按两种 `0x31` 帧式解码——`31 <tag> 10`（状态从第 3 字节起）与 `31 02`（状态从第 2 字节起）——并解码 `0x32–0x39` 载波报文包链中的状态包（包 0x10、tag 0x90）。同时新增 `extendedOutputReport.framings` / `extendedOutputReport.packets` 两个 profile 字段，以及 `HMOutputDecodedEventArgs.CrcChecked`：报文带有 CRC 且 SDK 实际比较过时为 true；`CrcValid` 仍只在比较过且不一致时为 false。GKMD 的内建 DualSense 是 USB 复合 persona，没有蓝牙 DualSense profile，也没有这些 profile 字段；其 USB 输出报文（0x02）不声明 CRC，因此不适用。
- **蓝牙设备路径**：在 UMDF2 驱动下，蓝牙控制器的 devnode 与 HID 设备改用真实蓝牙设备所属的段（经典蓝牙 `{00001124-...}_VID&..._PID&...`、低功耗 `{00001812-...}&Dev&VID_...&PID_...&REV_...`；XInput 设备另带 `&IG_00`），让按路径判断总线的程序（如 DS4Windows 的 Switch Pro / Joy-Con 驱动）看到蓝牙而不是 USB。GKMD 没有 UMDF2 驱动与蓝牙 persona，不适用；USB/IP 下 HID 路径本来就是 USB 设备的 `HID\VID_...`。
- **驱动版本**：UMDF2 驱动代码自 2.4.0 起未变，2.4.2 只把驱动、SDK 与工具版本号改为 2.4.2；与 GKMD 无关。

#### 1.12.0 之后未同步的上游工作（1.12.0 → 2.1.0）

- **2.0.0** 把设备层换成 JSON 数据 + 编译程序，新增带 JSON 路径的严格 profile 校验、`HMPort`、identity key / lease、NativeAOT、ARM64 载荷（GKMD 现已自行内嵌上游主机控制器包，并按架构分别构建）、Wii U GameCube 适配器与 337 个 profile。这些是架构性改动，无法直接移植进 GKMD 的静态 C# 注册表；其中 USB/IP 运行时的修复已列在上方并已同步。
- **2.0.1 – 2.0.3** 直接安装 usbip-win2 host controller 文件（GKMD 已同步这一窄范围能力，并提供窄范围的 `UninstallUsbipBackend`），新增 `HMUninstall` 与 usbip-win2 host controller / root-hub filter 移除，并修正 Valve persona。GKMD 保留仅探测的安装策略，也没有 Valve persona 需要修正；`HMUninstall` 的完整记录/证书/文件清理未同步。
- **2.1.0** 重做驱动与 Xbox 360 companion 的帧投递，让 Xbox 360 驱动放弃 power policy 以在睡眠后存活，提高驱动宿主与时钟的优先级，加固移除 / 清理，并削减 SDK 与 USB/IP 传输中每帧的工作量。GKMD 没有 UMDF2 驱动、companion 与设备记录，因此这些部分无法移植；适用的 USB/IP 与 submit 路径已同步，未同步的部分列在上方。
- 1.6.0 – 1.12.0 之间的 VR、Valve persona、Switch 2 Pro、键盘/鼠标 profile、PS Move、DualShock 3 压力等属于新 persona 或新 API，而非可移植修复；见第 4 节。

## 目录结构

```
GKMD/
├── GKMD.csproj                 # NativeAOT 共享库工程（net10.0-windows; net10.0）
├── AssemblyInfo.cs             # AssemblyVersion / InternalsVisibleTo
├── Native/                     # C ABI 接口层（唯一对外 native API）
│   ├── GKMDNative.cs           # [UnmanagedCallersOnly] gkmd_* 导出
│   └── gkmd.h                  # 随每个产物分发的 C 头文件
├── GKContext.cs                # 顶层入口：profile 目录 + 控制器生命周期
├── GKController.cs             # 单个虚拟控制器
├── GKUsbipBackendStatus.cs     # 传输状态快照 + filter 状态
├── GKProfile.cs / GKProfileBuilder.cs / ControllerProfile.cs
├── GKAudioStreamOptions.cs / UsbAudioDescriptorBuilder.cs # 纯音频 UAC1 配置与描述符生成
├── HidDescriptorBuilder.cs / HidReportBuilder.cs
├── SharedMemoryIO.cs           # 进程内内存块 + 托管 event（无命名内核对象）
├── StaticProfileRegistry.cs    # 内建 profile（代码构造）
├── TimeoutScale.cs / GKLayout.cs / GKLayoutLoader.cs / ...
├── Usbip/                      # USB/IP 后端
│   ├── UsbipBackend.cs / UsbipServer.cs / VhciClient.cs / TcpConnectionOwner.cs
│   ├── VhciClient.Linux.cs     # Linux 下通过 sysfs 完成 vhci-hcd attach/detach/status
│   ├── TcpConnectionOwner.Linux.cs # 基于 /proc/net/tcp 的 uid 准入
│   ├── UsbipEmulatedDevice.cs  # 设备端行为（HID / GIP / Switch / vendor）
│   ├── UsbDescriptorSet.cs / UsbConfigurationSpec.cs
│   ├── UsbipDriverInstaller.cs # 探测 + 安装 + 升级 usbip-win2 传输（Windows）
│   ├── UsbipDriverInstaller.HostController.cs # 暂存、注册并 PnP 安装 usbip2_ude（Windows）
│   ├── UsbipDriverInstaller.HubFilter.cs # GKMDUsbipFilter 只挂 GKMD 自己的 root hub（Windows）
│   ├── UsbipDriverInstaller.Uninstall.cs # 移除 GKMD 的 filter、devnode、驱动包与记录（Windows）
│   ├── UsbipInstallRecord.cs   # HKLM\SOFTWARE\GKMD\Usbip 安装记录（Windows）
│   ├── UsbipDriverInstaller.Linux.cs # modprobe vhci_hcd（Linux）
│   ├── UsbipInstallRequiredException.cs / UsbipRebootRequiredException.cs
│   ├── GipProtocol.cs / GipResponder.cs / GipLog.cs
│   └── SonyTestCommandHandler.cs
└── Resources/
    ├── usbip/                    # usbip-win2 0.9.8.1 签名传输包
    │   ├── UsbipPackage.json     # 来源与逐文件 SHA-256
    │   ├── x64/                  # usbip2_ude.inf / .sys / .cat 与 usbip2_filter.sys，由 x64 构建嵌入
    │   └── arm64/                # Windows on Arm 的同名文件
    └── THIRD-PARTY-NOTICES.txt
```

## 构建

工程仍面向 `net10.0-windows`（usbip-win2）与 `net10.0`（Linux），但**分发形态
是 NativeAOT**：每个发布产物都是导出 `gkmd_*` C ABI 的 native 共享库
（`Native/GKMDNative.cs`、`Native/gkmd.h`）。`GKMD.dll` 与 `libGKMD.so` 是
native 二进制，不是 managed assembly，不能用 `ProjectReference` 引用。

```powershell
# 只编译 IL（分析器 / 调试用），不是分发形态
dotnet build -c Release

# 生成 native 共享库
dotnet publish -c Release -f net10.0-windows -r win-x64
dotnet publish -c Release -f net10.0-windows -r win-arm64
dotnet publish -c Release -f net10.0 -r linux-x64
dotnet publish -c Release -f net10.0 -r linux-arm64

# 生成发布 zip（先 Publish，再打包 native 二进制 + gkmd.h + 许可）
dotnet build -c Release -f net10.0-windows -t:PackageRelease -r win-x64
dotnet build -c Release -f net10.0-windows -t:PackageRelease -r win-arm64
dotnet build -c Release -f net10.0 -t:PackageRelease -r linux-x64
dotnet build -c Release -f net10.0 -t:PackageRelease -r linux-arm64
```

交叉编译限制：

- NativeAOT 不支持跨操作系统编译。两个 Linux RID 必须在 Linux 上构建
  （例如 WSL 内）；Windows RID 必须在 Windows 上构建。
- Windows ARM64 需要 Visual Studio 的 **MSVC ARM64/ARM64EC 生成工具**组件。
  VS 2026 的组件 ID 会跟随工具集版本（例如
  `Microsoft.VisualStudio.Component.VC.14.44.17.14.ARM64`，而不是旧版的
  `...VC.Tools.ARM64`）。如果 ARM64 链接器只装在较旧工具集里，显式指向它：

  ```powershell
  $msvc = "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Tools\MSVC\14.44.35207"
  $sdk  = "C:\Program Files (x86)\Windows Kits\10"
  $env:PATH = "$msvc\bin\Hostx64\arm64;$env:PATH"
  $env:LIB  = "$msvc\lib\arm64;$sdk\Lib\10.0.26100.0\um\arm64;$sdk\Lib\10.0.26100.0\ucrt\arm64;$env:LIB"
  dotnet build -c Release -f net10.0-windows -t:PackageRelease -r win-arm64 -p:IlcUseEnvironmentalTools=true
  ```
- 在 x64 Linux 上构建 Linux ARM64 需要 `aarch64-linux-gnu-objcopy`
  （binutils 交叉包），并传 `-p:ObjCopyName=aarch64-linux-gnu-objcopy`。

Windows x64 构建内嵌 x64 的 usbip2_ude 包，ARM64 构建内嵌 ARM64 包；
RID 会选择 `UsbipPayloadArch`，若宿主在自己的工程文件里设置 RID，可用
`-p:UsbipPayloadArch=arm64` 显式转发。取值只允许 `x64` / `arm64`，否则构建报错。

Linux 上 native 库以 root 身份 attach，并在进程内完成 import。发行版自带的 `usbip`
工具也可以手动连接到同一个 server：

```bash
sudo modprobe vhci_hcd            # 或调用 GKContext.InstallUsbipBackend()
sudo usbip --tcp-port 37286 attach -r 127.0.0.1 -b 1-1
```

（`37286` 是 server 端口段的第一个端口；正在运行的 server 可能占用了
`37286..37301` 中靠后的一个。）

GKME 集成：因为发布的是 native 库，GKME 把 GKMD 源码编译进自己的 AOT 镜像，
不再使用 `ProjectReference`：

```xml
<Compile Include="..\GKMD\**\*.cs"
         Exclude="..\GKMD\bin\**;..\GKMD\obj\**;..\GKMD\tools\**;..\GKMD\Native\**;..\GKMD\AssemblyInfo.cs" />
<EmbeddedResource Include="..\GKMD\Resources\usbip\$(UsbipPayloadArch)\usbip2_ude.inf;..\GKMD\Resources\usbip\$(UsbipPayloadArch)\usbip2_ude.sys;..\GKMD\Resources\usbip\$(UsbipPayloadArch)\usbip2_ude.cat">
  <LogicalName>GKMD.Usbip.$(UsbipPayloadArch).%(Filename)%(Extension)</LogicalName>
</EmbeddedResource>
```

## Native AOT 与 C ABI

`GKMD.csproj` 设置 `<PublishAot>true</PublishAot>`。工程是 `OutputType=Library`，
SDK 因此生成共享库（`NativeLib=Shared`），并导出所有 `[UnmanagedCallersOnly]`
入口。托管 API（类、事件、字典、`string`）有意不导出；调用方使用
`Native/gkmd.h` 中的不透明句柄与 blittable 结构：

| 分组 | 函数 |
| --- | --- |
| 版本 / 错误 | `gkmd_version`、`gkmd_last_error` |
| 传输 | `gkmd_context_is_backend_available`、`..._install_backend`、`..._upgrade_backend`、`..._uninstall_backend(force)`、`..._backend_status`、`..._backend_abi`、`..._backend_package_version` |
| Context | `gkmd_context_create/destroy`、`..._load_default_profiles`、`..._profile_count`、`..._profile_id/name/vid/pid/is_deployable` |
| Controller | `gkmd_context_create_controller`、`gkmd_controller_destroy`、`..._submit_gamepad`、`..._submit_raw`、`..._set_output_callback`、`..._clear_output_callback` |

返回 `int` 的函数用 `0` 表示成功、`-1` 表示失败；随后
`gkmd_last_error()` 返回当前线程的 UTF-8 错误信息。profile 字符串写入调用方
缓冲区（传 `NULL` / `0` 查询所需长度）。输出回调在控制器的读取线程上运行，
必须保持简短。

内嵌的 usbip-win2 包在 NativeAOT 发布后依然存在：x64 的 `GKMD.dll` 仍可通过
`Assembly.GetManifestResourceStream` 读回 `usbip2_ude.inf/.sys/.cat`，ARM64 构建
携带 ARM64 文件。唯一基于反射的 JSON 路径（`GKLayoutLoader.cs`，`System.Text.Json` 的
layout 读写）在代码里用 `#pragma warning disable IL2026, IL3050` 就地标注；
运行时会序列化 layout 的宿主必须保留 `GKLayout*` 类型（如
`JsonSerializerContext` 或 trimmer 根描述符）。内建 profile 目录不依赖反射。

## 发布（Releases）

自 v4.9.0 起，每个 [GitHub Release](../../releases) 按平台各附带一个 zip ——
`GKMD-v<版本>-windows-x64.zip`、`GKMD-v<版本>-windows-arm64.zip`、
`GKMD-v<版本>-linux-x64.zip` 与 `GKMD-v<版本>-linux-arm64.zip`。每个 zip 包含
该平台的 **NativeAOT 共享库**、C 头文件 `gkmd.h`、`LICENSE` 与
`THIRD-PARTY-NOTICES.txt`：

| 平台 | 二进制 |
| --- | --- |
| Windows x64 / ARM64 | `GKMD.dll`（native PE，内嵌该架构的 usbip-win2 主机控制器包与 root-hub filter） |
| Linux x64 / ARM64 | `libGKMD.so`（native ELF，无驱动载荷；使用主线 `vhci_hcd`） |

这些是 native 库，不是 managed assembly：通过 `gkmd_*` C ABI（`gkmd.h`）使用，
或把源码编译进 .NET 宿主（GKME 采用后者）。v4.8.0 及更早的版本在单个 RID
无关的 zip 中附带 managed `GKMD.dll`。变更日志见
[RELEASE_NOTES.md](RELEASE_NOTES.md)。

## 许可

MIT License，见 [LICENSE](LICENSE)。

Copyright (c) 2026 GKMD Contributors
Copyright (c) 2026 HIDMaestro Contributors

GKMD 是 [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) v1.5.1 的修改派生作品，
上游以 MIT License 发布。原始版权归 HIDMaestro Contributors，GKMD 保留该声明并标注其派生关系。
捆绑的 usbip-win2（BSD-2-Clause）许可见
[Resources/THIRD-PARTY-NOTICES.txt](Resources/THIRD-PARTY-NOTICES.txt)。
