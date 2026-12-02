# 教室一体机管家 · Windows 端

面向教室一体机的桌面管控客户端。界面仿微信：左侧窄导航 + 会话列表 + 主内容区，浅灰底、白色卡片、`#07C160` 主色。

目前只实现了 Windows 端；服务器端与教师小程序端待开发，通信协议见 [`docs/API.md`](docs/API.md)。

---

## 1. 目录结构

```
windows/
├─ SmlApp.sln
├─ NuGet.Config                  # 包缓存指向 D 盘
├─ Directory.Build.props         # 构建输出固定在 D 盘
├─ docs/
│  └─ API.md                     # 三方对接协议（重点）
├─ core/                         # mihomo 内核（安装包会内置 mihomo.exe）
├─ tools/
│  └─ build-installer.ps1        # 一键打包安装器
├─ data/                         # 开发机运行时数据（自动创建，勿提交）
├─ dist/                         # 安装包输出（SmlApp-Setup.exe）
└─ src/
   ├─ SmlApp/                    # 主程序
   │  ├─ App.xaml(.cs)           # 启动、托盘、全局异常、--uninstall 模式
   │  ├─ AppRuntime.cs           # 服务装配
   │  ├─ MainWindow.xaml(.cs)    # 主界面与交互
   │  ├─ app.manifest            # 要求管理员权限、Per-Monitor DPI
   │  ├─ Models/                 # 协议、策略、配置、荷载
   │  ├─ Services/
   │  │  ├─ AppGuardService.cs      # 进程管控
   │  │  ├─ WebProxyService.cs      # 本地 HTTP 代理 + 域名判定
   │  │  ├─ ProxyRequest.cs         # 代理请求解析
   │  │  ├─ SystemProxyManager.cs   # 系统代理接管与还原
   │  │  ├─ DomainMatcher.cs        # 域名通配匹配
   │  │  ├─ WebSocketClientService.cs # 长连接、心跳、重连
   │  │  ├─ CommandHandler.cs       # 指令执行与回执
   │  │  ├─ OtpGuard.cs             # 一次性密码：哈希存储、离线校验、待上报队列
   │  │  ├─ UninstallService.cs     # 卸载授权、注册表约定、延迟清理
   │  │  ├─ ScreenCapture.cs        # 截屏
   │  │  ├─ AudioControl.cs         # 音量
   │  │  ├─ SpeechService.cs        # SAPI 语音 + 提示音
   │  │  ├─ PowerControl.cs         # 锁屏 / 关机 / 重启
   │  │  ├─ StartupService.cs       # 开机自启（HKLM Run）
   │  │  ├─ AclGuard.cs              # NTFS ACL 防篡改（安装目录/数据目录）
   │  │  ├─ GuardTaskService.cs      # 进程守护（计划任务自愈）
   │  │  ├─ Network/                # TUN 代理 + AI 判定
   │  │  │  ├─ ClashKernelService.cs   # mihomo 进程生命周期 + REST
   │  │  │  ├─ ClashConfigBuilder.cs   # config.yaml 生成
   │  │  │  ├─ AiClassifier.cs         # NVIDIA NIM 域名分类
   │  │  │  └─ NetworkSupervisor.cs    # 编排：规则、轮询、热更新
   │  │  └─ VirtualAdapter/         # Wintun DNS 过滤（轻量模式）
   │  ├─ Views/                  # 授权对话框、卸载窗口
   │  └─ ViewModels/
   └─ SmlInstaller/              # 安装程序（可选目录、嵌入 payload、写注册表）
```

构建产物在 `windows/build/bin/`，中间文件在项目内 `obj/`，**都不在 C 盘**。

---

## 2. 已实现功能

### 2.1 界面

- 微信风格三栏布局：导航 / 会话列表 / 聊天区
- 消息页：与班主任的会话、系统通知、气泡消息、未读角标、搜索
- 管控页：程序管控、网页管控、虚拟网卡开关
- 记录页：拦截记录表格、清空
- 设置页：设备名、班级、服务器地址、令牌、代理端口、退出保护开关、诊断信息（状态栏只显示「已连接/未连接」，不显示服务器域名）
- 系统托盘：最小化、双击唤出、退出清理
- 单实例：重复双击快捷方式只唤起已有窗口，不会再开一个进程抢占 8878/7890/9090 端口、同写 data 目录

### 2.2 程序启动管控

- 按进程名轮询（默认 2 秒），支持 `*` 通配
- 黑名单：命中即 `Kill(entireProcessTree: true)`
- 白名单：仅放行名单内程序
- 硬保护：`explorer`、`svchost`、`lsass`、`winlogon` 等关键进程永不终止
- 只处理当前登录会话，不碰 Session 0 的系统服务
- 每次拦截写记录 + 上报 `event`

> **不是内核级启动前阻止**。要真正阻止启动，请配合组策略启用 AppLocker / WDAC。
> 轮询间隔内的短暂启动窗口是已知限制。

### 2.3 网页管控（HTTP 代理）

- 本地代理监听 `127.0.0.1:8878`（端口可改），只监听回环地址
- 明文 HTTP：解析 `Host`，改写为 origin-form 转发
- HTTPS：解析 `CONNECT` 目标域名后建隧道，**不解密 TLS**
- 命中拦截：HTTP 返回内置拦截页；HTTPS 返回 403 断开
- 域名规则：精确匹配、`*.example.com`、`?` 通配
- 内网地址（`localhost`、`10.*`、`192.168.*`、`172.16–31.*`）始终放行
- 可选接管系统代理：写入 `HKCU\...\Internet Settings`，**接管前备份、退出/崩溃后还原**

### 2.4 TUN 虚拟网卡代理（Clash 内核）

程序不自己实现 TCP/IP 栈，而是集成 **mihomo（Clash.Meta）** 作为代理内核——TUN 模式下接管整机 TCP/UDP/DNS 流量需要用户态网络栈，这部分只有内核能做。

- 生成 `data/clash/config.yaml`（TUN + fake-ip DNS + 规则）
- 拉起 `core/mihomo.exe`，通过 `127.0.0.1:9090` 的 RESTful 接口热更新规则
- Wintun 网卡名称由 mihomo 自动分配，避免与已有虚拟网卡重名
- 规则来源与 HTTP 代理共用同一套 `NetworkPolicy`（域名 + IP/CIDR）
- **本机自保护**：启动前为服务器与 AI 端点添加 `/32` 旁路路由（指向物理网关），这些连接不经过虚拟网卡
- 白名单模式：`MATCH,REJECT`；黑名单模式：`MATCH,DIRECT`
- 内网网段（`10/8`、`172.16/12`、`192.168/16`、`127/8`）固定直连，不会切断校园网资源
- 内核异常退出会置为 `Failed` 并在界面提示，不会静默假装运行

内核需要手动放置，见 `core/README.txt`。

### 2.5 AI 域名判定（本地调用）

- 调用 **NVIDIA Build（NIM）** 的 OpenAI 兼容接口：`POST {baseUrl}/chat/completions`
- 由 Windows 端本机发起，API Key 只存在本机 `data/config.json`
- **判定输入包含网页正文**：先抓取公开页面，取标题 + 去标签后的可见文本（≤8000 字符），连同域名一起交给模型
- 抓取有严格边界：只走 80/443、不带 Cookie/登录态、不执行 JS、拒绝内网与私网地址、正文 ≤1 MiB、10 秒超时、最多 3 次重定向
- 页面正文被标记为**不可信数据**，提示词明确禁止执行页面内指令
- 可关闭「读取网页正文」，退化为只按域名判定
- 同一域名两次模型请求至少间隔 5 秒，串行逐条判定；代理侧队列最多 20 个，满时新域名放行但不排队
- 结果缓存 7 天（`data/ai-cache.json`），按「域名 + 页面内容哈希」区分
- 分类：`game / adult / gambling / streaming / social / shopping / learning / tool / news / other`
- **`enforce` 默认关闭**：只记录"建议拦截"，不直接掐网；打开后才按 AI 结果拦截
- **教师白名单优先于 AI**：命中白名单的域名不会被 AI 拦截
- 调用失败、超时、限流时按显式规则继续，不影响上网
- Base URL、API Key、模型都可在设置页替换成任意 OpenAI 兼容服务

### 2.6 虚拟网卡 DNS 过滤（轻量模式）

不依赖内核的降级方案，只做 DNS 层：

- 创建 Wintun 适配器，配置本机 IPv4，在 `UDP/53` 上监听
- 命中策略的域名返回 `0.0.0.0`，其余转发上游 DNS
- 可选把物理网卡 DNS 指向虚拟网卡，**接管前备份、停止时还原**
- **不添加默认路由，不转发 TCP，不做全流量透明代理**

> 三种模式的关系：TUN 最彻底（需内核）；HTTP 代理适合只管控浏览器；DNS 过滤最轻（只拦域名解析）。三者共用同一套域名规则。

### 2.7 远程能力

| 能力 | 消息类型 |
| --- | --- |
| 喊人（弹窗 + 提示音 + 语音） | `call.student` |
| 通知弹窗 | `message.show` |
| 锁屏 | `pc.lock` |
| 关机 / 重启 | `pc.shutdown` / `pc.restart` |
| 音量 | `pc.volume` |
| 截屏回传 | `pc.screen` → `screen.result` |
| 策略下发 | `policy.update`（含 network 域名/IP 规则） |
| AI 判定上报 | `ai.verdict` |
| 强制下线 | `client.kick` |
| 一次性密码同步 | `otp.pull` / `otp.sync` / `otp.report`（见下） |

### 2.8 一次性密码（教师授权门）

保存/恢复管控策略、启停 TUN 代理、退出程序、卸载前，必须输入教师在教师端生成的一次性密码：

- 明文只存在于教师端；设备只保存 **SHA-256 哈希**（`data/otp-codes.json`），翻看文件也无法还原
- 联网时自动从服务器同步可用码；**断网时也能离线校验**
- 每码按 `maxUses` 限制次数，用完即烧毁；连错 5 次锁定 60 秒
- 使用与失败记录先写盘再上报：在线即时上报；离线入队，**恢复联网后自动补报**，服务器核销该码并审计
- 归一化与哈希算法、教师端 REST 接口见 `docs/API.md` §13

### 2.9 退出保护（默认开启）

关掉主窗口（`minimizeToTray` 关闭时）或在托盘菜单点「退出」，都需要教师授权，防止学生用退出程序绕开管控：

- 设置页开关 `requireOtpOnExit`，**默认开启**；仅在 **已绑定** 的设备上生效——只填了地址/令牌但从未成功连接（或换了地址/令牌）时退出不拦截，避免首次配置出错被锁死
- 绑定标记 `bound` 落盘：首次 WebSocket 鉴权成功即置位；v1 旧配置升级时按「已配置即已绑定」迁移，保护不会凭空失效
- 方式一：一次性密码（`app.exit` 动作，离线可用，用完烧毁并进入上报队列）
- 方式二：在线申请，通过主连接发 `exit.request`，教师批准后下发 `exit.grant`（`requestId` 逐字匹配 + `expiresAt` 校验，最长等 90 秒）
- 防绕过：**设备在线时**，关闭该开关、或修改服务器地址/令牌（清空令牌会让保护失效）保存时都要一次性密码（`policy.save`）；未连接（首次装机、离线、换服务器前）时配置一律免授权，避免装好就被锁死
- 边界：任务管理器强杀管理员进程、Windows 关机/重启不属于拦截范围
- 协议细节见 `docs/API.md` §15

### 2.11 NTFS ACL 防篡改

安装版启动时自动收紧安装目录与数据目录的 NTFS 权限，挡"小白 + 简单脚本"级别的篡改：

- 目录权限：`Administrators` / `SYSTEM` 完全控制，`Users` / `Authenticated Users` 只读+执行
- 断开权限继承并递归应用到已有文件，之后新建文件自动继承
- 效果：标准用户改不了 `data/config.json`（关策略、关退出保护）、删不掉 `data/otp-codes.json`、替换不了 `core/mihomo.exe`，也跑不了 `icacls` / `takeown`（需要管理员）
- 每次启动做一次毫秒级检查，发现权限被放宽就自动整树修复
- **只在真正的安装目录生效**：要求当前程序目录与 `InstallDir` 注册值一致。开发机装了正式版后，`build/bin` 下的调试产物不会再被误加固（否则会把开发者的输出目录锁成只读，导致编译 `Access denied`、程序也写不了日志）
- 加固前会先自检"当前账户是否还能写该目录"，不能写就跳过，避免把程序锁死
- 仅安装版生效（`HKLM\SOFTWARE\SML\SmlApp` 存在）；开发版/绿色版自动跳过，避免锁死开发目录
- "是否需要加固"的判定只用写类原子权限位，**不含复合值 `Modify`**。`Modify` 内含 `Synchronize`，而 `ReadAndExecute` 同样含 `Synchronize`；旧实现把它当掩码，导致只读权限也永远命中，每次启动都重复整树重设 ACL（实测 2~3 秒），是启动"发卡"的成因之一
- 加固失败只记日志，不影响程序启动（程序本身以管理员运行，写 data 与日志不受影响）

> **边界（不夸大）**：管理员（或拿到管理员账户的人）可以 `takeown` + `icacls` 重置权限，也可以直接停进程、改注册表，本方案防不住；安全模式、离线挂载磁盘同理。它的定位是提高普通学生篡改的成本，不是不可绕过的安全边界。

### 2.12 进程守护（被杀自愈）

用户态没有"杀不掉"的方案（那需要签名内核驱动），这里解决的是"被杀之后自动回来"：

- 安装版在 `\Microsoft\Windows\SmlAppGuard` 建计划任务，登录后每分钟触发一次
- 触发参数为 `SmlApp.exe --startup --guard-task`：进程还在时被单实例互斥量挡掉，静默退出，不会重复开窗口
- 进程被杀后 **≤60 秒**自动拉起，管控、代理、连接随之恢复
- 教师授权退出时先写 `data/exit.flag` 再禁用任务，避免"刚退出又被拉起来"；下次手动启动/开机自启会清除标记并重新启用
- 换管理员账户登录、任务被删除或禁用时，程序下次启动会自动重建/启用
- 卸载脚本删除该任务；任务位于 `\Microsoft\Windows` 下，标准用户无权修改/删除

> **边界**：这是"自愈"不是"防杀"。管理员可删除任务、停止 Task Scheduler 服务或直接结束进程；恢复延迟最长约 1 分钟（计划任务的最小重复间隔）。

### 2.13 通信

- WebSocket 长连接，`Bearer` 令牌鉴权
- 心跳 20 秒，指数退避重连（2→60 秒封顶）
- 单条消息上限 4 MiB
- 发送有 15 秒上限（含等发送锁）；超时即判定连接失效并主动重连，避免死连接挂住全部消息
- 生产环境强制建议 `wss://`

### 2.14 卡死/无响应加固

一体机长期无人值守，任何一处阻塞都会表现为"程序卡死"。以下路径已专门加固：

| 问题 | 旧行为 | 现在 |
| --- | --- | --- |
| **OTP 事件在锁内触发** | `ApplySync` / `VerifyAndConsume` 持锁时同步触发 `Changed`，UI 线程回读 `StatusText` 又要取同一把锁 → 互相等待死锁（输密码后整窗卡死） | 事件与写盘全部移到锁外；锁内只做内存序列化 |
| **UI 线程同步 `Dispatcher.Invoke`** | WS 收包、内核状态、记录新增等后台线程同步等 UI，UI 又等后台持有的锁 → 死锁 | 统一改为 `PostToUi` / `BeginInvoke` 异步投递，后台线程立即返回 |
| **启动阶段串行阻塞** | `AclGuard` 整树 ACL + `schtasks` 在窗口显示前于 UI 线程 await，某项卡住则窗口永不出现 | 拆成两段：`LoadLocalState`（读 3 个小 JSON，毫秒级）→ 显示窗口 → `StartBackgroundAsync` 在线程池执行重活 |
| **构造函数里跑 netsh/route** | `SystemDnsLease` / `BypassRouteManager` 构造时同步做的崩溃恢复，每次最多 8 秒，且发生在建窗口之前 | 构造只做标记，改由 `RecoverIfPending()` 在后台阶段执行 |
| **ACL 每次启动整树重设** | `Modify` 作写权限掩码，而 `Modify & ReadAndExecute = 0x200A9 ≠ 0`，只读权限永远命中 → 每次启动重复整树加固（2~3 秒） | 改用写类原子位（去掉复合值）；根目录已加固即跳过整树遍历 |
| **截屏阻塞指令队列** | `CopyFromScreen` + JPEG 在前台线程同步执行，远程桌面断连/驱动挂起时长期不返回 | 独立 STA 线程执行，15 秒上限 |
| **子进程管道死锁** | `schtasks` / `netsh` / `route` 先 `ReadToEnd()` 再 `WaitForExit`，或只重定向不读 → 管道写满即永久阻塞 | 并发读管道 + 限时等待 + 超时 Kill；`netsh` 超时不再误读 `ExitCode` |
| **记录列表并发** | `List<BlockRecord>` 被多条后台线程并发 `Insert`，会抛异常并让扫描循环退出 | 加锁 + `Records` 返回快照副本 |
| **WS 发送无上限** | 死连接上 `SendAsync` 无限挂起且一直持锁 → 心跳停发、队列无限堆积 | 取锁与写入各 15 秒上限，超时 `Abort()` 触发重连 |
| **退出清理不可中断** | `StopAsync` 逐步 await，任一步卡住则"退出"永久转圈 | 每步单独限时（5~8 秒），超时跳过继续 |

---

## 3. 构建

### 3.1 环境

- .NET SDK 8.0 或更高（本机已验证 10.0.400-preview 可编译 `net8.0-windows`）
- Windows 10 1809+ / Windows 11

### 3.2 编译

```bash
cd D:/smlapp/windows
dotnet build src/SmlApp/SmlApp.csproj -c Release
```

输出：`windows/build/bin/SmlApp/Release/net8.0-windows/SmlApp.exe`

### 3.3 打包安装包（部署到一体机）

```powershell
cd D:/smlapp/windows
powershell -NoProfile -ExecutionPolicy Bypass -File tools/build-installer.ps1
```

脚本依次执行：发布完整程序文件夹（非单文件）→ 复制 `core/`（含 `mihomo.exe`）→ 压缩 payload → 构建安装器，输出：

```
windows/dist/SmlApp-Setup.exe
```

安装器特性：

- **可选安装目录**，默认 `D:\SmlApp`（D 盘不可写时退回 `Program Files`）
- 复制完整文件夹，不是单文件，便于替换内核和排查
- 写入 HKLM 安装标记与卸载入口（“设置 → 应用”中可见）
- 可选开机自启（HKLM Run，所有用户，`--startup` 参数直接进托盘）
- 桌面/开始菜单快捷方式（公共桌面、公共开始菜单）
- 卸载必须教师授权：一次性密码或小程序/安卓端在线批准，见 `docs/API.md` §14

> 直接再次运行安装器即为覆盖升级，`data` 子目录中的配置会保留。
> 单文件发布不再作为交付方式；`-SkipPublish` 可只重建安装器。

---

## 4. 运行要求

| 项 | 说明 |
| --- | --- |
| 管理员权限 | `app.manifest` 声明 `requireAdministrator`，启动会弹 UAC。进程管控、系统代理改写、TUN 建卡都必需 |
| 端口 | `8878` HTTP 代理；`7890` TUN 的 mixed-port；`9090` 内核控制接口（都只绑定 127.0.0.1） |
| 数据目录 | 安装版：`<安装目录>\data`；开发机沿用 `D:\smlapp\windows\data`；可用 `SMLAPP_DATA` 覆盖 |
| Wintun | DNS 轻量模式需要 `wintun.dll`（exe 同目录）；TUN 模式由 mihomo 自带 |
| mihomo 内核 | 安装包已内置 `core/mihomo.exe`；手工部署时见 `core/README.txt` |
| 服务器 | 默认 `wss://www.jusgame.top/smlapp/ws`（内置，不可修改） |

数据目录内容：

```
data/
├─ config.json                  # 设备配置、策略、AI 密钥（本地）
├─ records.json                 # 拦截记录（上限 1000）
├─ otp-codes.json               # 一次性密码哈希（明文永不下发到设备）
├─ otp-usage.json               # 一次性密码使用记录（待上报服务器核销）
├─ ai-cache.json                # AI 判定缓存（7 天）
├─ logs/app-YYYYMMDD.log        # 按天滚动，保留 7 天
├─ clash/config.yaml            # 由程序生成，勿手改
├─ clash/mihomo.log             # 内核输出日志
├─ system-proxy-backup.json     # 系统代理接管快照（存在即代表未还原）
└─ dns-lease-backup.json        # DNS 接管快照（存在即代表未还原）
```

程序启动时会检查后两个快照文件；若存在说明上次异常退出，会先还原再继续，避免设备“断网”。

> `config.json` 里含设备令牌与 AI API Key，属敏感文件，不要外传或提交仓库。

---

## 5. 安全与合规边界

本程序具备远程管控能力，部署前请确认：

1. **取得学校授权**，并向师生公示管控范围（程序名单、网页名单、截屏能力）。
2. **服务器端必须做设备-令牌绑定、教师身份校验、教室范围校验、高危操作审计**（详见 `docs/API.md` 第 9 节）。
3. 程序**不采集键盘输入、不读取个人文件、不监听麦克风与摄像头**；截屏仅在收到服务器授权指令时执行。
4. 本程序不监听公网端口，只作为客户端主动外连。
5. **ACL 防篡改只针对标准用户**：安装目录/数据目录收紧为管理员可写、普通用户只读；管理员可接管所有权绕过，这是 Windows 权限模型决定的，不是本程序的漏洞。需要更强防篡改请配合 AppLocker / WDAC / 设备管控策略。
6. **进程守护是"自愈"不是"防杀"**：标准用户无法结束以管理员运行的进程；管理员可以强杀，守护任务会在 ≤60 秒内拉起。用户态无法阻止管理员终止进程。

---

## 6. 本机验证范围（重要）

开发期间明确规定：

- ✅ 只做 `dotnet build` 静态编译验证
- ❌ 不启动程序
- ❌ 不创建 Wintun 网卡
- ❌ 不拉起 mihomo 内核
- ❌ 不安装任何驱动
- ❌ 不修改系统代理、DNS、路由
- ❌ 不做端到端网络联调
- ❌ 不调用 NVIDIA 接口做真实的 AI 判定请求（避免产生调用记录与费用）

原因：TUN 内核会接管整机默认路由、DNS 轻量模式会改写物理网卡 DNS。任一环节异常都会表现为“断网”。

所有网络变更代码都设计为**显式触发 + 启动前备份 + 停止/异常还原**，但仍应在**隔离测试机**上先验证。

> AI 部分只做编译检查；真实调用需要你自行在测试环境点「测试判定」验证，
> 会消耗 NVIDIA Build 的额度。

---

## 7. 已知限制 / 后续待办

| 项 | 状态 |
| --- | --- |
| 进程管控为轮询终止，非启动前阻止 | 设计限制，建议配合 AppLocker |
| HTTPS 只按域名拦截，不解密内容 | 有意为之，避免装根证书 |
| TUN 模式依赖 mihomo 内核 | 程序不内置内核，需手动放置 |
| AI 判定只看公开页面 | 不登录、不执行 JS，登录后内容不可见 |
| AI 首次判定有延迟 | 需抓取页面 + 模型响应，结果缓存 7 天 |
| 旁路路由按 IP 生效 | 服务器/IP 变化需重启 TUN 重新解析 |
| 换网后旁路路由失效 | 网关变化需重启 TUN |
| 托盘图标为系统默认图标 | 待补品牌 ico |
| 退出保护防不住强杀 | 客户端以管理员运行，学生为标准用户时无法结束进程；学生本身有管理员权限则无法拦截 |
| ACL 防篡改可被管理员绕过 | 设计边界：`takeown` + `icacls` 可重置权限；定位是抬高普通学生的篡改成本 |
| 进程防杀是自愈而非阻止 | 用户态无法阻止管理员终止进程；被杀后 ≤60 秒由计划任务拉起 |
| 守护任务可被管理员删除 | 程序下次启动会自动重建；标准用户无权操作 |
| `activeWindow` 恒为 null | 有意不采集窗口内容 |
| 多显示器只截主屏 | 可按需扩展 |
| 服务器端 / 小程序端 / 安卓端 | 未开始，协议已定稿 |

---

## 8. 快速上手

### 8.1 安装

1. 双击 `dist/SmlApp-Setup.exe`（需要管理员权限）。
2. 选择安装目录（默认 `D:\SmlApp`），按需取消「开机自启」「桌面快捷方式」。
3. 安装完成后程序自动启动。默认显示主窗口；把 `data/config.json` 的 `minimizeToTray` 设为 `true` 后，`--startup` 启动会直接进托盘，双击托盘图标打开界面。
4. 设置页填入设备码（服务器地址已内置为 `wss://www.jusgame.top/smlapp/ws`）→ 保存 → 连接。
5. 管控页配置程序名单、域名/IP 名单 → 保存并应用（会要求一次性密码）。
6. 需要管控整机：勾选「启用 TUN 代理」并保存 → 点「启动 TUN」。安装包已内置 `core/mihomo.exe`。
7. AI 判定：勾选启用 → 确认 Base URL / Key / 模型（默认已填 NVIDIA）→ 点「测试判定」→ 按需打开「真正拦截」。

### 8.2 卸载

1. 「设置 → 应用 → 已安装的应用」中找到「教室一体机管家」→ 卸载；或运行 `<安装目录>\SmlApp.exe --uninstall`。
2. 输入教师一次性密码，或点「发送卸载申请」请教师在小程序/安卓端批准。
3. 授权通过后自动删除程序、内核、配置、快捷方式与自启项（延迟脚本在进程退出后执行）。

### 8.3 开机自启

- 安装器默认勾选「开机自动启动」，写入 `HKLM\...\Run\SmlApp = "<exe>" --startup`（所有用户生效）。
- 设置页的「开机自启」开关读写同一个键，可随时关闭。
- 卸载脚本会同时清理 HKLM 与 HKCU 的旧自启项。

### 8.4 退出程序

- 默认需要教师授权：窗口点 X 或托盘「退出」都会弹出授权框，可输入**一次性密码**（离线可用），或点「发送退出申请」由教师在教师端在线批准（最多等 90 秒）。
- 未配置服务器，或**尚未绑定**（填了地址/令牌但从未连接成功、刚改过地址/令牌）时保护不生效，退出只走普通确认框；首次连接成功后自动生效。
- 若开启了「最小化到托盘」，点 X 只是隐藏窗口，不弹授权；真正退出请走托盘菜单「退出」。
- 设备**在线**时，关闭「退出程序需要教师授权」开关、或修改服务器地址/令牌，保存时同样要一次性密码，防止学生在设置页自行绕过；**未连接时配置免授权**（首次装机、离线都不拦）。
