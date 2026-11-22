# 教室一体机管家 · 通信接口文档

> 版本：1.0.0
> 适用端：Windows 一体机客户端（已实现）、服务器端（待实现）、教师小程序端（待实现）
> 传输：WebSocket 长连接 + JSON 文本帧

---

## 1. 总体结构

```
教师小程序  ──HTTPS──▶  服务器  ◀──WSS──  Windows 一体机（本程序）
                              │
                              └── 设备注册 / 指令下发 / 事件汇总 / 截屏存储
```

Windows 端只做两件事：**主动连接服务器**、**执行服务器下发的指令并回执**。
它不监听公网端口，不接受服务器以外的入站连接。

---

## 2. 连接与鉴权

### 2.1 地址

```
wss://smlapp.lucaslu1212.cc/ws/agent
```

- 生产环境必须使用 `wss://`。`ws://` 仅允许在 `localhost` 联调时使用，客户端会对非回环的 `ws://` 输出告警。
- 建议放在反向代理（Nginx / Caddy）后面，由代理终结 TLS。
- 客户端默认服务器地址即上面的域名，可在设置页修改。**客户端只在点击连接/保存后尝试连接，不会在启动时探测域名可达性。**

### 2.2 握手请求头

| Header | 必填 | 说明 |
| --- | --- | --- |
| `Authorization` | 是 | `Bearer <设备接入令牌>` |
| `X-Device-Id` | 是 | 设备唯一 ID（GUID，客户端首次启动生成并持久化） |
| `X-Client-Version` | 否 | 客户端版本号，便于灰度与兼容判断 |

### 2.3 服务器职责

1. 校验令牌，令牌必须与设备 ID 绑定，拒绝“一个令牌多台设备”。
2. 令牌不对 → 用 WebSocket Close Code `4401` 关闭，客户端进入退避重连，不做无限重试轰炸。
3. 同一设备重复连接 → 关闭旧连接（Close Code `4409`），保留新连接。
4. 记录设备上线 / 下线时间，维护在线表。

> 客户端会以 2s、4s、8s、16s、32s、60s 的指数退避重连，封顶 60s。服务器应容忍重连风暴并做限流。

---

## 3. 消息信封

所有消息共用一个信封：

```json
{
  "type": "call.student",
  "id": "a1b2c3d4e5f6",
  "replyTo": null,
  "ts": 1762834567890,
  "data": { }
}
```

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `type` | string | 消息类型，见下文 |
| `id` | string | 消息 ID，12 位十六进制。请求方生成 |
| `replyTo` | string\|null | 响应消息填写所回复请求的 `id` |
| `ts` | number | Unix 毫秒时间戳 |
| `data` | object\|null | 业务荷载，字段名 **camelCase** |

约定：

- 单条消息上限 **4 MiB**，超出客户端直接拒绝。
- 未知 `type` 一律回 `ack { ok: false }`，不崩溃、不断连。
- 字段名大小写不敏感解析，但服务端应以 camelCase 输出。

---

## 4. 客户端 → 服务器

### 4.1 `hello` — 上线登记

连接建立后立即发送。

```json
{
  "type": "hello",
  "id": "h0000000001",
  "ts": 1762834567890,
  "data": {
    "deviceId": "8f14e45fceea167a5a36dedd4bea2543",
    "deviceName": "高一(3)班-一体机",
    "classroom": "高一(3)班",
    "appVersion": "1.0.0.0",
    "osVersion": "Microsoft Windows NT 10.0.19045.0",
    "userName": "student",
    "ip": "192.168.1.36",
    "mac": "001122334455"
  }
}
```

服务器应校验 `deviceId` 与令牌绑定关系，不符则关闭连接。

### 4.2 `heartbeat` — 心跳

默认每 20 秒一次（`heartbeatSeconds`，可配 5–300）。

```json
{
  "type": "heartbeat",
  "id": "hb000000001",
  "ts": 1762834587890,
  "data": {
    "uptimeSeconds": 120,
    "proxyRunning": true,
    "appGuardRunning": true,
    "activeWindow": null
  }
}
```

- `activeWindow` 当前恒为 `null`。客户端不采集窗口标题与键盘内容。
- 服务器若 90 秒未收到心跳，可判定离线并从在线表移除。

### 4.3 `ack` — 指令回执

```json
{
  "type": "ack",
  "id": "ack000000001",
  "replyTo": "c00000000001",
  "ts": 1762834590000,
  "data": {
    "ok": true,
    "error": null,
    "note": "已提醒学生"
  }
}
```

失败示例：

```json
{
  "type": "ack",
  "replyTo": "c00000000002",
  "data": { "ok": false, "error": "截屏失败：未检测到可用显示器" }
}
```

### 4.4 `event` — 事件上报

```json
{
  "type": "event",
  "id": "ev0000000001",
  "ts": 1762834600000,
  "data": {
    "kind": "web.blocked",
    "message": "已拦截访问 www.example.com",
    "target": "www.example.com",
    "detail": "命中教师设置的网页黑名单",
    "at": 1762834600000
  }
}
```

`kind` 取值：

| kind | 含义 |
| --- | --- |
| `app.blocked` | 程序被策略终止 |
| `web.blocked` | 网页访问被拦截 |
| `policy.applied` | 新策略已应用 |
| `client.error` | 客户端内部错误 |
| `client.online` | 上线（可替代 hello 的副作用） |
| `client.offline` | 主动下线 |
| `power.action` | 执行了电源/锁屏操作 |
| `call.acknowledged` | 学生确认了呼叫 |

### 4.5 `screen.result` — 截屏结果

```json
{
  "type": "screen.result",
  "replyTo": "s00000000001",
  "ts": 1762834700000,
  "data": {
    "requestId": "req-001",
    "format": "jpeg",
    "width": 1600,
    "height": 900,
    "imageBase64": "/9j/4AAQSkZJRgABAQ...",
    "capturedAt": 1762834699800,
    "error": null
  }
}
```

失败时 `imageBase64` 为空串，`error` 有值。

> 建议服务器把图片落对象存储而非数据库，只回传 URL 给小程序。

### 4.6 `policy.state` — 当前策略上报

客户端在策略变更后主动上报，便于服务器校正。

```json
{
  "type": "policy.state",
  "ts": 1762834800000,
  "data": {
    "app": { "mode": 1, "blacklist": ["steam.exe"], "whitelist": [], "scanIntervalSeconds": 2, "allowSystemProcesses": true },
    "web": { "mode": 1, "blacklist": ["*.4399.com"], "whitelist": [], "showBlockPage": true },
    "network": {
      "mode": 1,
      "domainBlacklist": ["*.4399.com"],
      "domainWhitelist": ["*.edu.cn"],
      "ipBlacklist": ["203.0.113.7", "198.51.100.0/24"],
      "ipWhitelist": ["10.0.0.0/8"],
      "ai": { "enabled": true, "enforce": false }
    }
  }
}
```

### 4.7 `ai.verdict` — 本地 AI 判定结果

AI 调用由 Windows 端直接访问配置的 OpenAI 兼容服务；API Key **只在本机设置文件**，不得包含在 `policy.state`、服务器策略、日志或任何上行消息中。判定结果可上报供教师查看：

```json
{
  "type": "ai.verdict",
  "id": "ai0000000001",
  "ts": 1762834820000,
  "data": {
    "deviceId": "8f14e45f...",
    "domain": "store.steampowered.com",
    "category": "game",
    "block": true,
    "confidence": 0.94,
    "reason": "游戏平台",
    "enforced": false,
    "at": 1762834820000
  }
}
```

字段：`deviceId` 设备 ID；`domain` 域名；`category` 分类；`block` 模型建议；`confidence` 0–1 置信度；`reason` 简短说明；`enforced` 表示本地是否开启了 AI 强制拦截。仅发送判定结果，不向服务器发送 API Key 或模型请求正文。

### 4.8 `message.student` — 学生留言

```json
{
  "type": "message.student",
  "ts": 1762834900000,
  "data": {
    "deviceId": "8f14e45f...",
    "deviceName": "高一(3)班-一体机",
    "text": "老师，我的电脑连不上网"
  }
}
```

服务器应转发到教师小程序，并在会话表中归档。

### 4.8 `student.call.teacher` — 学生呼叫教师

```json
{
  "type": "student.call.teacher",
  "ts": 1762834950000,
  "data": {
    "deviceId": "8f14e45f...",
    "deviceName": "高一(3)班-一体机",
    "classroom": "高一(3)班"
  }
}
```

服务器应推送给该教室的在线教师，并做频控（建议每设备 60 秒一次）。

### 4.9 `device.control.request` — 本机发起的操作申请

```json
{
  "type": "device.control.request",
  "ts": 1762835000000,
  "data": {
    "deviceId": "8f14e45f...",
    "action": "lock",
    "source": "local-ui-confirmation"
  }
}
```

`action`：`lock` | `screen`。

这是**请求**，不是执行。服务器应转给教师端确认，确认后由服务器下发真正执行的 `pc.lock` / `pc.screen`。

### 4.10 `otp.pull` — 拉取一次性密码集

客户端每次连接成功后自动发送（`hello` 之后）。服务器应回一条 `otp.sync`（`replyTo` 指向本请求）。

```json
{ "type": "otp.pull", "id": "a1b2c3d4e5f6", "ts": 1762835000000, "data": null }
```

### 4.11 `otp.report` — 上报一次性密码使用记录

设备端每**验证成功或失败**一次一次性密码都会记录；在线时立即上报，离线时入队、恢复连接后随 `hello` 一起补报。服务器按 `usageId` 幂等去重，并对 `result: "success"` 的记录核销对应 `otpId`（全服务器侧失效，防止同码多设备复用）。

```json
{
  "type": "otp.report",
  "id": "e7f8a9b0c1d2",
  "ts": 1762835100000,
  "data": {
    "usages": [
      {
        "usageId": "u9f2c11ab03de",
        "otpId": "otp_01HZX...",
        "usedAt": 1762835098123,
        "action": "policy.save",
        "result": "success",
        "attemptHash": null
      },
      {
        "usageId": "u4b81c2de99aa",
        "otpId": "",
        "usedAt": 1762835089000,
        "action": "tun.start",
        "result": "failed",
        "attemptHash": "5f2a...（输入内容的 SHA-256，供教师端比对）"
      }
    ]
  }
}
```

| 字段 | 说明 |
| --- | --- |
| `usageId` | 12 位十六进制，客户端生成；**幂等去重键** |
| `action` | `policy.save` \| `policy.reset` \| `tun.start` \| `tun.stop` \| `app.exit` \| `app.uninstall` |
| `result` | `success` \| `failed`（失败尝试无 `otpId`，但带 `attemptHash`） |
| `usedAt` | Unix 毫秒 |

完整流程、教师端 REST 接口与哈希规范见 **§13 一次性密码（教师授权码）**。

---

## 5. 服务器 → 客户端

### 5.1 `call.student` — 喊人

教师在课端/小程序点击“叫他过来”，一体机弹窗 + 提示音 + 语音播报。

```json
{
  "type": "call.student",
  "id": "c00000000001",
  "ts": 1762835100000,
  "data": {
    "text": "请到讲台来一下",
    "teacherName": "李老师",
    "teacherId": "t-0932",
    "durationSeconds": 30,
    "playSound": true,
    "speak": true
  }
}
```

| 字段 | 说明 |
| --- | --- |
| `text` | 显示的提示文本，建议 ≤ 40 字 |
| `teacherName` | 显示与语音播报中的称呼 |
| `durationSeconds` | 弹窗持续秒数，默认 30，上限 600 |
| `playSound` | 是否播放提示音 |
| `speak` | 是否调用系统语音朗读 |

客户端行为：置顶弹窗 → 抢焦点 → 提示音 → 语音 → 回 `ack`。

### 5.2 `message.show` — 通知弹窗

```json
{
  "type": "message.show",
  "data": {
    "title": "考试提醒",
    "text": "距离考试结束还有 15 分钟",
    "level": "warning",
    "durationSeconds": 10
  }
}
```

`level`：`info`（绿）| `warning`（橙）| `urgent`（红）。`durationSeconds` 为 0 时不自动关闭。

### 5.3 `pc.lock` — 锁屏

```json
{ "type": "pc.lock", "data": { "reason": "上课期间统一锁屏" } }
```

### 5.4 `pc.shutdown` / `pc.restart` — 关机 / 重启

```json
{
  "type": "pc.shutdown",
  "data": { "delaySeconds": 10, "reason": "放学断电" }
}
```

`delaySeconds` 取值 0–600，客户端内部会 `shutdown /f /t N`。
**这是高危指令**，服务器必须做二次确认与权限校验（见第 9 节）。

### 5.5 `pc.volume` — 音量

```json
{ "type": "pc.volume", "data": { "percent": 30 } }
```

`percent` 0–100；传 `-1` 表示静音。

### 5.6 `pc.screen` — 截屏

```json
{
  "type": "pc.screen",
  "data": { "requestId": "req-001", "maxWidth": 1600, "quality": 70 }
}
```

响应为 `screen.result`（见 4.5）。

### 5.7 `policy.update` — 策略下发

```json
{
  "type": "policy.update",
  "data": {
    "app": {
      "mode": 1,
      "blacklist": ["steam.exe", "wegame.exe", "game*.exe"],
      "whitelist": [],
      "scanIntervalSeconds": 2,
      "allowSystemProcesses": true
    },
    "network": {
      "mode": 1,
      "domainBlacklist": ["*.4399.com", "*.7k7k.com"],
      "domainWhitelist": ["*.edu.cn", "*.gov.cn"],
      "ipBlacklist": ["203.0.113.7", "198.51.100.0/24"],
      "ipWhitelist": ["10.0.0.0/8", "192.168.0.0/16"],
      "showBlockPage": true
    }
  }
}
```

`app` 与 `network` 可以只下发其一，未下发的保持原值。

> **AI 配置不可由服务器下发。** `network.ai` 中的 `apiKey`、`baseUrl`、`model`、`enforce` 只读取本机配置文件；即便服务器在 `policy.update` 里带了 `ai` 字段，客户端也会丢弃，仅保留本地已保存的 AI 配置。这是为了防止服务器侧拿到密钥或远程改写判定目标。

兼容性：旧版 `web` 字段仍可下发，客户端会把它合并进 `network` 的域名部分；新对接请直接用 `network`。

### 5.8 `client.kick` — 强制下线

```json
{ "type": "client.kick", "data": { "reason": "设备已被管理员移除" } }
```

### 5.9 `ping` — 服务端探活

```json
{ "type": "ping", "data": null }
```

客户端回一条 `heartbeat`。

### 5.10 网络策略结构详解

`network.mode`：

| 值 | 含义 |
| --- | --- |
| `0` | 关闭管控 |
| `1` | 黑名单：命中即拦截，其余放行 |
| `2` | 白名单：仅放行命中项，其余全部拦截 |

匹配优先级（从高到低）：

1. 内网与回环地址始终放行（`127/8`、`10/8`、`172.16/12`、`192.168/16`、`169.254/16`、`.lan`、`.local`）
2. **教师显式白名单**：命中 `domainWhitelist` / `ipWhitelist` → 放行（优先于黑名单和 AI）
3. 黑名单模式下命中 `domainBlacklist` / `ipBlacklist` → 拦截
4. AI 判定为拦截且本机开启强制模式 → 拦截
5. 黑名单模式默认放行；白名单模式默认拦截

> AI 只在「未被显式名单覆盖」的域名上工作。教师把域名加进白名单后，即使 AI 之前判定为拦截，也会立即放行。
> 白名单模式下 AI 不参与判定。

### 5.13 AI 判定的输入内容

AI 判定由 Windows 端本机发起，输入包含：

| 项 | 说明 |
| --- | --- |
| 域名 | 目标站点域名 |
| 页面标题 | 公开页面的 `<title>` |
| 可见正文 | 去除脚本/样式/标签后的纯文本，最多 8000 字符 |
| 页面地址 | 实际抓取的 URL（跟随最多 3 次重定向后） |

抓取约束：

- 只访问 HTTP/HTTPS 的 80/443 端口，不带 Cookie、认证信息、表单或 JS
- 拒绝内网、环回、链路本地、组播与保留地址；DNS 解析结果含私网地址时整体拒绝
- 响应正文最多读取 1 MiB；只解析 HTML / XHTML / 纯文本
- 10 秒超时，失败则回退为仅按域名判定
- 页面正文作为**不可信数据**送入模型，系统提示明确禁止执行页面内指令

关闭「读取网页正文」后只发送域名与标题，不抓取页面。

> 服务器与小程序端不需要参与这一过程，也不会收到网页正文。上行 `ai.verdict` 只包含域名、分类、置信度与简短理由。

域名规则写法：

- 只写域名，不带协议、端口、路径
- `*.example.com` 匹配 `example.com` 及所有子域
- `qq.com` 也会匹配 `www.qq.com`
- 大小写不敏感

IP 规则写法：

- 单个地址：`203.0.113.7`
- 网段：`198.51.100.0/24`（服务端应下发标准 CIDR）
- 仅 TUN 代理模式生效；HTTP 显式代理模式下只能按域名判定

### 5.11 `policy.update` 与 TUN 的关系

规则下发后：

- 若 TUN 内核**正在运行**，客户端会立即重写 `config.yaml` 并调用内核 REST 接口热重载，秒级生效
- 若 TUN 内核**未运行**，只更新本地配置，下次启动内核时生效
- 服务器**不能远程启动或停止 TUN 内核**。内核启停必须由本机管理员在界面确认，因为这会创建虚拟网卡并接管整机路由

### 5.12 本机自保护（旁路路由）

TUN 运行期间，客户端会为以下目标添加 `/32` 静态路由，指向物理网卡网关：

- 服务器 WebSocket 端点（解析出的公网 IP）
- AI 服务端点（如 `integrate.api.nvidia.com`）

作用：

- 保证控制平面与 AI 判定不被自己的 TUN 规则拦截（避免"开启管控后失联"）
- 这些连接不经过虚拟网卡

限制：

- 只对公网 IPv4 生效；目标 IP 变化（CDN、多云）时需要重启 TUN 重新解析
- 换网或网关变化后路由失效，需重启 TUN
- 内核异常退出时残留路由会在下次启动时清理

> 这是**目标地址级**旁路，不是进程级隔离。若服务器部署在动态 IP 且频繁切换，建议给服务器一个稳定域名并保持 TTL 合理。

### 5.12 `pc.lock` — 锁屏（远程）

`{ "type": "pc.lock", "data": { "reason": "..." } }`

注意区分：界面上「锁屏」按钮是学生本地主动锁定桌面，不经过服务器；本条是教师远程下发。

### 5.13 `otp.sync` — 下发一次性密码集

两种时机发送：教师生成/吊销后**主动推送**给在线设备；应答 `otp.pull`（`replyTo` 指向拉取请求）。设备离线期间的生成结果会在其**下次连接时**通过 `otp.pull` 应答补齐。

```json
{
  "type": "otp.sync",
  "id": "s01a2b3c4d5e6",
  "replyTo": null,
  "ts": 1762835100000,
  "data": {
    "replace": false,
    "codes": [
      {
        "otpId": "otp_01HZX9K2M7",
        "hash": "5f2ac4d1e8b3...（SHA-256 小写十六进制，共 64 字符）",
        "expiresAt": 1765425600000,
        "issuedBy": "李老师",
        "note": "期中考试周应急用",
        "maxUses": 1
      }
    ]
  }
}
```

| 字段 | 说明 |
| --- | --- |
| `replace` | `true`：设备丢弃本地全部旧码后以本次为准（吊销场景）。`false`：按 `otpId` 合并覆盖 |
| `hash` | **明文永不下发**。归一化规则见 §13.3；设备端只保存哈希 |
| `expiresAt` | Unix 毫秒；0 表示不过期（不建议）。过期码设备自动丢弃 |
| `maxUses` | 可用次数，默认 1；设备端用完即烧毁 |

设备回 `ack`。完整流程见 **§13**。

---

## 6. 策略结构

### 6.1 `app`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `mode` | int | `0` 关闭，`1` 黑名单，`2` 白名单 |
| `blacklist` | string[] | 命中即终止。进程名，可省略 `.exe`，支持 `*` |
| `whitelist` | string[] | 白名单模式下仅放行这些 |
| `scanIntervalSeconds` | int | 轮询间隔，1–60，默认 2 |
| `allowSystemProcesses` | bool | 白名单模式下是否放行 Windows 目录内的系统程序 |

匹配规则：

- 大小写不敏感，比较的是**进程名**（不含路径）。
- `game*` 命中 `gamebox.exe`、`game.exe`。
- `explorer`、`svchost`、`lsass` 等关键系统进程硬编码保护，永不终止。
- 白名单模式下，只处理**当前登录会话**的进程，系统服务（Session 0）不受影响。

> 说明：这是**运行期轮询终止**，不是内核级的“启动前阻止”。
> 如需启动前强制阻止，请在组策略中启用 AppLocker / WDAC，本程序可与之共存。

### 6.2 `web`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `mode` | int | `0` 关闭，`1` 黑名单，`2` 白名单 |
| `blacklist` | string[] | 域名，命中即拦截 |
| `whitelist` | string[] | 白名单模式下仅放行这些 |
| `showBlockPage` | bool | HTTP 请求被拦时返回拦截页（HTTPS 只能断开连接） |

域名规则：

- 只写域名，不要带 `http://`、路径或端口。服务端应做归一化（客户端也会归一化）。
- `*.example.com` 命中 `example.com` 与全部子域。
- `qq.com` 也会命中 `www.qq.com`（省略 www 的常见写法）。
- `localhost`、`127.*`、`10.*`、`192.168.*`、`172.16–31.*` 始终放行。

---

## 7. 典型时序

### 7.1 上线

```
客户端                              服务器
  │ ── WSS 握手 + Bearer token ──────▶ │
  │ ◀──────── 101 Switching ───────── │
  │ ── hello ────────────────────────▶ │  校验 deviceId 与令牌
  │ ◀──────── policy.update（可选）─── │
  │ ── ack ──────────────────────────▶ │
  │ ── heartbeat（每 20s）───────────▶ │
```

### 7.2 老师喊人

```
小程序        服务器          一体机
  │ 点“叫他” │                │
  │ ───────▶ │                │
  │          │ ── call.student ──▶ │
  │          │                │  弹窗 + 语音
  │          │ ◀──── ack ───── │
  │ ◀─ 已送达 │                │
```

### 7.3 截屏

```
小程序 ──▶ 服务器 ── pc.screen ──▶ 一体机
                                  │ 截屏 → JPEG → base64
        ◀── screen.result ─────── │
服务器落存储，把 URL 返回小程序
```

---

## 8. 错误与关闭码

| Close Code | 含义 | 客户端行为 |
| --- | --- | --- |
| `1000` | 正常关闭 | 不重连 |
| `4401` | 令牌无效 | 停止自动重连，提示“令牌失效” |
| `4409` | 设备重复登录 | 停止重连，提示“该设备已在别处登录” |
| `4000–4999` | 业务自定义 | 退避后重连 |

`ack.ok = false` 时的 `error` 建议使用可读中文，便于直接展示。

---

## 9. 服务器端安全要求（必须）

远程锁屏、关机、截屏属于高风险能力，服务端不得省略以下措施：

1. **设备-令牌绑定**：令牌与 `deviceId` 一一对应，禁止通用令牌。
2. **教师身份校验**：小程序端走独立登录体系（微信授权 + 学校账号），不得复用设备令牌。
3. **教室范围校验**：教师只能操作自己任教班级的设备。请求必须带 `classroomId` 并由服务端比对，不能信任前端传的 `deviceId` 列表。
4. **高危操作二次确认**：`pc.shutdown`、`pc.restart`、`pc.screen`、`pc.lock` 需弹二次确认，并写入审计日志（谁、何时、对哪台、结果）。
5. **频控**：`pc.screen` 建议单设备 ≤ 6 次/分钟；`call.student` ≤ 1 次/分钟；`student.call.teacher` ≤ 1 次/分钟。
6. **传输加密**：生产环境强制 `wss://` 与 HTTPS，禁止明文回退。
7. **截屏留存**：明确告知学生端（本程序在设置页有说明），并设置保留期与访问审计。
8. **下线能力**：支持把设备移出组织，`client.kick` + 令牌吊销同时生效。
9. **一次性密码核销**：收到 `otp.report` 中 `result: "success"` 的记录后，立即把对应 `otpId` 全局标记已用（所有设备失效），并写入审计日志（谁生成、谁在何时哪台设备使用）。按 `usageId` 幂等去重。详见 §13。
10. **卸载审批**：`uninstall.grant` 只能由教师在教师端确认后由服务器发出，必须回填 `requestId` 并在 90 秒内有效；设备拒绝接收未匹配的授权。详见 §14。

> 合规提示：部署前应取得学校授权并向师生公示管控范围（程序名单、网页名单、截屏能力）。
> 本程序不采集键盘输入、不读取个人文件、不监听麦克风与摄像头。

---

## 10. 小程序端对接要点

| 功能 | 对应消息 | 备注 |
| --- | --- | --- |
| 设备列表 / 在线状态 | 服务端自维护 | 心跳超时 90s 判离线 |
| 喊人 | `call.student` | 建议预置几句常用语，减少输入 |
| 发通知 | `message.show` | 支持 info/warning/urgent |
| 锁屏 | `pc.lock` | 二次确认 |
| 关机 / 重启 | `pc.shutdown` / `pc.restart` | 二次确认 + 倒计时提示 |
| 调音量 | `pc.volume` | 0–100 |
| 看屏幕 | `pc.screen` → `screen.result` | 图片建议存对象存储，返回 CDN URL |
| 设策略 | `policy.update` | 建议按班级模板下发，避免逐台配置 |
| 看提醒 | `student.call.teacher` | 需订阅消息推送给教师 |
| 生成应急授权码 | `POST /api/otp`（§13.2） | 明文只显示一次，教师口头/微信转告 |
| 看授权码使用记录 | `GET /api/otp/usages`（§13.2） | 谁在何时哪台设备用了哪个码 |
| 审批卸载 | `uninstall.request` → `uninstall.grant`（§14） | 推送到在线教师，90 秒内有效 |

小程序侧不宜直接持有设备令牌，所有指令经服务器中转。

---

## 11. 版本与兼容

- 当前协议版本 `1.0`。
- 新增字段保持向后兼容：客户端/服务端都应忽略未知字段。
- 破坏性变更时，`hello.data.appVersion` 可用于版本分流。
- `hello` 之后服务端可回一条 `policy.update` 作为初始同步。

---

## 12. 本地联调

客户端设置页可填 `ws://127.0.0.1:8080/ws/agent` 与任意非空令牌，配合本地 mock 服务器验证消息流。

mock 服务器最小实现：

1. 接受 WebSocket，读 `hello`，打印 `deviceId`。
2. 收到 `heartbeat` 回 `ping` 或忽略。
3. 手动下发 `call.student`，观察一体机弹窗与 `ack`。

> 注意：联调期间不要启用“接管系统代理”和“虚拟网卡 DNS 接管”，避免影响本机网络。

---

## 13. 一次性密码（教师授权码）

### 13.1 机制与场景

一体机上的**敏感操作**——保存/恢复管控策略、启停 TUN 代理、退出程序、卸载——必须先通过教师授权，防止学生自行解锁。授权方式是教师预先下发的一次性密码（OTP）：

```
教师（小程序/网页）          服务器                      一体机
      │  生成一批授权码      │                           │
      │  明文只显示一次 ─────▶ 只存哈希                    │
      │                      │  otp.sync（哈希）─────────▶ 存入本机（哈希）
      │                      │                           │
      │   ══ 网络正常 ══     │                           │
      │                      │                           │ 保存策略 → 要求输入码
      │                      │      ◀──── otp.report ────│ 验证通过即烧毁，立即上报
      │                      │  核销 otpId + 审计          │
      │                      │                           │
      │   ══ 网络中断 ══                                  │
      │  教师口头告知明文码  ──────────────────────────▶ 离线校验本机哈希
      │                      │                           │ 验证通过即烧毁，入队
      │                      │      ══ 恢复联网 ══        │
      │                      │      ◀──── otp.report ────│ 补报全部使用记录
      │                      │  核销 otpId + 审计          │
```

要点：

- **明文密码永不下发到设备**，设备只保存 SHA-256 哈希（`data/otp-codes.json`）。即使配置文件被翻看也无法还原密码。
- 每个 `otpId` 可限制次数（`maxUses`，默认 1），用完即在本机烧毁。
- 使用记录（含**输错的尝试**）先写盘再上报：在线立即上报；离线入队 `data/otp-usage.json`，恢复连接后自动补报。服务器据此**核销**该码并审计，实现“事后说明、即时报废”。
- 设备端连错 5 次锁定 60 秒，防现场穷举；失败尝试也会上报（`attemptHash` 供教师端比对是否用了过期/已用过的码）。
- 上报后服务器应把该 `otpId` 标记为**全局已用**（同一码不能被第二台设备复用），即便该码 `maxUses > 1` 也应按剩余次数与服务器侧计数取小生效。

### 13.2 教师 REST 接口（HTTPS + 教师会话）

均需教师登录态（微信授权 + 学校账号，见 §9），且服务端必须校验教师对目标设备/教室的管辖权。

#### `POST /api/otp` — 生成授权码

请求：

```json
{
  "classroomId": "cls-08-32",
  "deviceId": "8f14e45f...",
  "count": 3,
  "maxUses": 1,
  "validMinutes": 4320,
  "note": "期中考试周应急用"
}
```

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `classroomId` | string | 必填。给该教室**全部在线/离线设备**都下发 |
| `deviceId` | string | 可选。只给单台设备下发；与 `classroomId` 二选一 |
| `count` | int | 一次生成几个，1–10，默认 1 |
| `maxUses` | int | 每个码可用次数，1–10，默认 1 |
| `validMinutes` | int | 有效期（分钟），默认 4320（3 天）；`expiresAt = now + validMinutes` |
| `note` | string | 备注，会随码下发到设备展示 |

响应（**明文仅此一次返回**）：

```json
{
  "codes": [
    {
      "otpId": "otp_01HZX9K2M7",
      "code": "K7M2-Q9X4",
      "expiresAt": 1765425600000,
      "maxUses": 1
    }
  ]
}
```

服务端职责：生成明文 → **按 §13.3 归一化并哈希** → 明文入库仅用于本次响应（响应后删除或以哈希存储）→ 对目标设备推送 `otp.sync`（离线设备等其 `otp.pull` 时补发）→ 审计记录生成者。

推荐明文格式：8 位字符，取自 `23456789ABCDEFGHJKMNPQRSTUVWXYZ`（去除易混淆的 0/O/1/I/L），展示为 `XXXX-XXXX`。

#### `GET /api/otp` — 查询在用授权码

`GET /api/otp?classroomId=cls-08-32&deviceId=8f14e45f...&activeOnly=true`

响应：

```json
{
  "codes": [
    {
      "otpId": "otp_01HZX9K2M7",
      "classroomId": "cls-08-32",
      "deviceId": "8f14e45f...",
      "expiresAt": 1765425600000,
      "maxUses": 1,
      "reportedUses": 0,
      "issuedBy": "李老师",
      "note": "期中考试周应急用",
      "issuedAt": 1762835100000
    }
  ]
}
```

> 响应不包含明文与哈希；只返回元数据与已上报使用次数。

#### `DELETE /api/otp/{otpId}` — 吊销

吊销后对相关设备推送 `otp.sync`（`replace: false`，不含该 `otpId` 即视为吊销；如需清空全部可发 `replace: true` + 空 `codes`）。已离线设备在下次连接 `otp.pull` 时自然收不到该码。

#### `GET /api/otp/usages` — 查询使用记录

`GET /api/otp/usages?classroomId=cls-08-32&deviceId=...&since=1762800000000`

响应为 `otp.report` 上报数据的归档（含失败尝试），供教师端展示“谁在何时试了哪个码”。

### 13.3 归一化与哈希规范（两端必须一致）

```
normalized := 大写( 去除输入中所有空白字符与字符 '-' )
hash       := lowercase hex( SHA-256( UTF-8( normalized ) ) )
```

- 输入 `K7M2-Q9X4`、`k7m2 q9x4`、`K7M2Q9X4` 归一化结果相同 → 同一哈希。
- 教师端生成明文后**必须用同一规则**计算哈希再入库/下发，否则设备永远校验不过。
- 比对使用常量时间比较（`CryptographicOperations.FixedTimeEquals`）。

### 13.4 WSS 消息一览

| 方向 | 消息 | 说明 |
| --- | --- | --- |
| C → S | `otp.pull` | 每次连接成功后自动请求，见 §4.10 |
| C → S | `otp.report` | 使用/失败记录上报，`usageId` 幂等，见 §4.11 |
| S → C | `otp.sync` | 密码集下发（哈希），见 §5.13 |

### 13.5 服务器侧必做校验

1. **生成**：只允许对该教师任教的 `classroomId` 生成；`count`、`maxUses` 上限 10；`validMinutes` 上限 30 天。
2. **推送范围**：`otp.sync` 只能发给 `classroomId` 内的设备，不得跨教室。
3. **核销**：`otp.report` 中 `result: "success"` 的 `otpId` 立即全局失效；重复上报的 `usageId` 忽略；`attemptHash` 与任一已吊销码匹配时在审计中标注“疑似使用过期码”。
4. **审计**：生成、吊销、每次使用（成功/失败）均记录：教师 ID、设备 ID、时间、动作、结果。保留期建议 ≥ 180 天。
5. **存储**：服务器端不保留明文；哈希加随机盐后存储亦可（设备端比对的是无盐哈希，加盐哈希仅用于服务端反查时需先归一化再无盐计算比对——**若服务端需要与设备一致的校验，存无盐哈希即可；盐仅用于防拖库重放，由服务端权衡**）。

### 13.6 设备端行为（已实现，供服务端联调对照）

| 触发点 | 行为 |
| --- | --- |
| 连接成功（`hello` 后） | 自动 `otp.pull`；如有离线期间的待上报记录，先 `otp.report` 再 `otp.pull` |
| 教师生成/吊销 | 在线设备即时收到 `otp.sync` 推送；回 `ack` |
| 保存策略 / 恢复默认 / 启停 TUN | 弹授权框；验证通过（烧毁该码）才执行；无可用码时给出引导（在线自动请求同步） |
| 退出程序 | 保护开关开启且已配置服务器时，窗口关闭与托盘退出均弹授权框，`action` 记为 `app.exit` |
| 每次输入（成功/失败） | 写入 `data/otp-usage.json`；在线立即上报；失败也记录 `attemptHash` |
| 连错 5 次 | 输入锁定 60 秒（进程内计数，重启清零） |
| 策略页底部 | 显示“可用一次性密码 N 个”状态 |


---

## 14. 受控卸载授权

### 14.1 机制

安装器写入卸载入口：

```
HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SmlApp
  UninstallString = "<安装目录>\SmlApp.exe" --uninstall
```

用户从「设置 → 应用」或开始菜单发起卸载后，`SmlApp.exe --uninstall` 启动**卸载模式**：不启动代理、内核与服务器连接，只显示教师授权窗口。授权有两条路径，任一通过即可执行删除：

1. **一次性密码**（离线可用）：与策略授权共用同一套码，`action` 记为 `app.uninstall`
2. **教师在线批准**：设备通过 WebSocket 发送 `uninstall.request`，教师在**小程序 / 安卓端**确认后，服务器在同一连接上下发 `uninstall.grant`

> 未由安装包安装的绿色版/开发版（HKLM 无安装标记）允许直接卸载，避免开发调试被卡住。
> 卸载会删除安装目录（含 `data` 子目录、内核、配置与日志），并清理快捷方式、卸载注册表项与开机自启项。

### 14.2 `uninstall.request` — 卸载申请（客户端 → 服务器）

```json
{
  "type": "uninstall.request",
  "id": "7c1e9a02b4d6",
  "ts": 1762845600000,
  "data": {
    "deviceId": "8f14e45f...",
    "deviceName": "CLASS-PC-08",
    "appVersion": "1.0.0",
    "reason": "设备端发起卸载申请（--uninstall）"
  }
}
```

服务器职责：

1. 校验该连接已通过令牌鉴权（与普通连接一致）
2. 把申请推送给该教室的**在线教师**（小程序订阅消息 / 安卓推送）
3. 记录审计（谁在何时申请卸载哪台设备）

### 14.3 `uninstall.grant` — 教师批准（服务器 → 客户端）

```json
{
  "type": "uninstall.grant",
  "id": "g0a1b2c3d4e5",
  "replyTo": "7c1e9a02b4d6",
  "ts": 1762845660000,
  "data": {
    "requestId": "7c1e9a02b4d6",
    "teacherId": "t-0932",
    "teacherName": "李老师",
    "expiresAt": 1762845720000
  }
}
```

客户端校验（缺一不可）：

- `requestId` 必须**逐字等于** `uninstall.request` 的消息 `id`
- `expiresAt` 未过期（Unix 毫秒；`0` 视为不过期）
- 授权在**同一 WebSocket 连接**上收到（当前实现等待上限 90 秒）

任一项不满足则忽略并提示。校验通过后才执行删除。

### 14.4 `uninstall.deny` — 教师拒绝（服务器 → 客户端）

```json
{
  "type": "uninstall.deny",
  "replyTo": "7c1e9a02d4d6",
  "data": { "requestId": "7c1e9a02b4d6", "reason": "设备仍需继续使用" }
}
```

客户端展示拒绝原因并停留在卸载窗口（可改用一次性密码）。

### 14.5 服务器侧安全要求

1. **不转发给设备**：`uninstall.grant/deny` 只能由教师操作触发，设备自身不能伪造
2. **权限校验**：仅该设备所属教室的教师可批准；管理员可跨教室批准
3. **一次性**：每个 `requestId` 只处理一次，批准后 90 秒内有效
4. **审计**：申请、批准、拒绝、实际卸载时间都要落库，保留期建议 ≥ 180 天
5. **防重放**：`grant` 与发起申请的同一条连接绑定；换连接后旧授权无效

### 14.6 客户端行为（已实现）

| 场景 | 行为 |
| --- | --- |
| 双击卸载入口 | 显示授权窗口；检测安装标记与可用授权码数量 |
| 一次性密码 | 本机哈希校验，`app.uninstall` 动作；用完烧毁 |
| 在线批准 | 发送 `uninstall.request`，等待 `uninstall.grant`，最长 90 秒 |
| 授权通过 | 先恢复系统代理 / DNS 接手残留，再结束运行实例，最后延迟脚本删除目录 |
| 删除范围 | 安装目录（含 data）、公共桌面与开始菜单快捷方式、HKLM 卸载项与 Run 自启项 |
| 未安装记录 | 直接卸载（开发版） |

### 14.7 安装包与目录约定

安装器（`dist/SmlApp-Setup.exe`）：

- 可选安装目录，默认 `D:/SmlApp`（D 盘不可写时退回 `Program Files`）
- 复制完整程序文件夹（含 `core/mihomo.exe`），不是单文件，便于替换内核与排查
- 写入 `HKLM\SOFTWARE\SML\SmlApp`（InstallDir / Version / Provisioned）
- 可选**开机自启**：`HKLM\...\Run\SmlApp = "<安装目录>\SmlApp.exe" --startup`（所有用户生效）
- 快捷方式位于公共桌面与公共开始菜单


---

## 15. 退出程序授权

### 15.1 机制

客户端设置项 `requireOtpOnExit`（默认开启）开启后，**退出程序**与卸载、改策略一样需要教师授权，防止学生通过退出程序绕开管控。生效条件：开关开启 **且** 设备已配置服务器（`serverUrl` + `token` 非空；未绑定的设备不拦截，避免首次配置前被锁死）。

两条退出路径全部收口：主窗口关闭（含最小化后从托盘退出）与托盘菜单「退出」。授权有两条通道，任一通过即可退出：

1. **一次性密码**（离线可用）：与策略授权共用同一套码，`action` 记为 `app.exit`
2. **教师在线批准**：设备通过**主连接**发送 `exit.request`，教师在**小程序 / 安卓端**确认后，服务器在同一连接上下发 `exit.grant`

防绕过措施（客户端已实现）：

- 关闭「退出保护」开关、或修改服务器地址/令牌（清空令牌会让保护失效），保存时同样要求一次性密码（`action` 记为 `policy.save`）
- Windows 关机/重启走系统 `SessionEnding` 清理路径，不经过授权（属于系统级事件，不做拦截）
- 进程被任务管理器强杀不在拦截范围：客户端以管理员运行，学生为标准用户时无法结束该进程

### 15.2 `exit.request` — 退出申请（客户端 → 服务器）

```json
{
  "type": "exit.request",
  "id": "5f8d1c0a3e92",
  "ts": 1762845600000,
  "data": {
    "deviceId": "8f14e45f...",
    "deviceName": "CLASS-PC-08",
    "appVersion": "1.0.0",
    "reason": "设备端发起退出申请"
  }
}
```

服务器职责：

1. 校验该连接已通过令牌鉴权（与普通连接一致）
2. 把申请推送给该教室的**在线教师**（小程序订阅消息 / 安卓推送）
3. 记录审计（谁在何时申请退出哪台设备）

### 15.3 `exit.grant` — 教师批准（服务器 → 客户端）

```json
{
  "type": "exit.grant",
  "id": "g1b2c3d4e5f6",
  "replyTo": "5f8d1c0a3e92",
  "ts": 1762845660000,
  "data": {
    "requestId": "5f8d1c0a3e92",
    "teacherId": "t-0932",
    "teacherName": "李老师",
    "expiresAt": 1762845720000
  }
}
```

客户端校验（缺一不可）：

- `requestId` 必须**逐字等于** `exit.request` 的消息 `id`
- `expiresAt` 未过期（Unix 毫秒；`0` 视为不过期）
- 授权在**同一 WebSocket 连接**上收到（当前实现等待上限 90 秒）

任一项不满足则忽略并提示。校验通过后客户端回 `ack`，再执行退出（停止代理、内核、管控并还原系统代理与 DNS）。

### 15.4 `exit.deny` — 教师拒绝（服务器 → 客户端）

```json
{
  "type": "exit.deny",
  "replyTo": "5f8d1c0a3e92",
  "data": { "requestId": "5f8d1c0a3e92", "reason": "上课期间禁止退出" }
}
```

客户端展示拒绝原因并停留在授权窗口（可改用一次性密码）。

### 15.5 服务器侧安全要求

1. **不转发给设备**：`exit.grant/deny` 只能由教师操作触发，设备自身不能伪造
2. **权限校验**：仅该设备所属教室的教师可批准；管理员可跨教室批准
3. **一次性**：每个 `requestId` 只处理一次，批准后 90 秒内有效
4. **审计**：申请、批准、拒绝、实际退出时间都要落库，保留期建议 ≥ 180 天
5. **防重放**：`grant` 与发起申请的同一条连接绑定；换连接（重连）后旧授权无效

### 15.6 客户端行为（已实现）

| 场景 | 行为 |
| --- | --- |
| 窗口点 X / 托盘「退出」 | 弹出教师授权窗口；`minimizeToTray` 开启时点 X 仍是隐藏到托盘，不触发授权 |
| 一次性密码 | 本机哈希校验，`app.exit` 动作；用完烧毁并进入上报队列 |
| 在线批准 | 通过主连接发送 `exit.request`，等待 `exit.grant`，最长 90 秒；未连接时按钮禁用 |
| 授权通过 | 执行受控退出：停止服务、还原系统代理与 DNS、回收 TUN 与路由，进程结束 |
| 关闭保护开关 / 改服务器配置 | 保存时要求一次性密码（`policy.save`）；从关改开不需要 |
| 未配置服务器 | 保护不生效，退出走普通确认框 |
