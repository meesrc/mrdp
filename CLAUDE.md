# CLAUDE.md — mrdp 项目工作指南

> 给在本仓库工作的 Claude / AI 助手看的导航文档。**mrdp 是一个完全独立的项目**，不依赖、也不与任何其他项目保持兼容性约束。改动时不要引入对外部项目的「字节兼容」假设。

## 这是什么

**mrdp** —— 一个 RDP 远程连接管理器（Windows 桌面）。卡片式启动器管理连接，双击/连接后开一个独立会话子进程承载微软 RDP ActiveX 控件。连接信息（含密码）加密存储在本地 SQLite 库。

## 技术栈

- **语言/UI**：C# + **.NET Framework 4.8** + WinForms，**AnyCPU（x86 / x64 / ARM64 同一个 exe）**。进程内原生库：mstscax 由 Windows 按架构自带；sqlite 三种架构各内嵌一份、运行时按进程架构选。`Prefer32Bit` 必须保持 false。
- **RDP 引擎**：`MsTscAx` ActiveX（`mstscax.dll`，Windows 自带）。用 `AxHost` 子类 + **晚绑定（`dynamic`）** 托管，**不生成** AxInterop/Interop 程序集（`src/session/RdpAxHost.cs`）。
- **加密**：`v2:` AES-256-GCM + PBKDF2-SHA256(600k) + DPAPI + `obf1$` 混淆。.NET 4.8 无 `AesGcm`，用 **CNG BCrypt P/Invoke** 实现（`src/store/BCryptGcm.cs`）。
- **存储**：SQLite，**直接 P/Invoke `sqlite3.dll`**（`src/store/Sqlite.cs`）。x86/x64/arm64 三份官方 dll 以 gzip **内嵌进 exe**，启动时按进程架构释放到 `%LOCALAPPDATA%\mrdp\native\<arch>-<内容指纹>\sqlite3.dll` 并 `LoadLibrary`（文件名必须是 sqlite3.dll，DllImport 按模块名绑定） → **单文件可移植**（`src/NativeLibs.cs`）。
- **进程模型**：单 exe 双模式。`mrdp` = 启动器；`mrdp --session …` = 会话子进程。口令经私有环境变量 `MRDP_SESSION_PASSWORD` 传入、读后即清，**不走命令行**。

## 目录结构

```
mrdp/
├── CLAUDE.md / README.md / LICENSE
├── mrdp.sln / mrdp.csproj / app.manifest  (PerMonitorV2 DPI 清单)
├── lib/{x86,x64,arm64}/sqlite3.dll.gz      # SQLite 3.54.1 官方 dll（gzip），内嵌进 exe
├── icon.ico / Properties/AssemblyInfo.cs
└── src/
    ├── Program.cs        # 入口：--session 调度 / --selftest / 解锁门 / 启动器
    ├── NativeLibs.cs     # 内嵌 sqlite3.dll 的释放+加载
    ├── SingleInstance.cs # 启动器单实例（Local\ 命名互斥 + 广播消息唤起已运行的那个）
    ├── Log.cs            # 追加式日志（默认关闭，见下）
    ├── store/
    │   ├── Crypto.cs           # v2: / obf1$ / pbkdf2 封装 / hex 编解码
    │   ├── BCryptGcm.cs        # CNG AES-256-GCM + PBKDF2-SHA256（P/Invoke bcrypt.dll）
    │   ├── KeySealing.cs       # DPAPI 机器封装（CryptProtectData，CurrentUser）
    │   ├── Sqlite.cs           # sqlite3.dll 最小 P/Invoke 封装
    │   ├── Db.cs               # 连接存储 + 透明字段加密 + DEK/启动密码逻辑
    │   ├── ConnectionRecord.cs # 一条连接（内存中始终是明文）
    │   ├── ProxyRecord.cs      # 一条代理（内存中始终是明文）
    │   └── SelfTest.cs         # --selftest 无界面加密/DB 全链路自检
    ├── launcher/
    │   ├── Pal.cs        # 配色/字体/圆角路径（主题）
    │   ├── Dialogs.cs    # 自绘控件（PageTabs/FlatList/FlatCombo/InputBox…）+ 各对话框：
    │   │                 #   Edit / Settings(一般·安全·代理 三页) / ProxyEdit / Unlock / CredPrompt
    │   └── LauncherForm.cs  # 自绘卡片列表 + 按钮栏 + 派生会话子进程
    └── session/
        ├── SessionArgs.cs    # 解析 --session 命令行 + 从 env 取密码
        ├── ProxyRelay.cs     # 代理转发：本地回环 → SOCKS5 / HTTP CONNECT → 真实主机
        ├── ProxyRelayTest.cs # 假代理回环自检（被 --selftest 调用）
        ├── RdpAxHost.cs      # AxHost 托管 MsTscAx；IMsRdpExtendedSettings 接口
        ├── SessionForm.cs    # 会话窗口：连接/全屏/分辨率自适应/事件
        └── FsButtonPopup.cs  # 无边框全屏切换的「第 4 个标题栏按钮」
```

## 构建 / 运行 / 自检

```powershell
# 构建（本机只有 .NET FW 4.8 运行时、无开发包 → csproj 用 FrameworkPathOverride 指向运行时程序集）
$msb = "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
& $msb mrdp.sln /p:Configuration=Release      # 产物：bin\Release\mrdp.exe（sqlite3 已内嵌）。无 VS 时的直接 csc 编译命令见 README

bin\Release\mrdp.exe              # 启动器
bin\Release\mrdp.exe --selftest   # 无界面加密+DB 自检，期望输出「ALL SELFTESTS PASSED」(40 项)
```

> 改动加密/存储/序列化后**必跑 `--selftest`**。改 UI/会话逻辑无法自动测，需手动或真机验证（需要一台真实 RDP 服务器）。

## 数据与密钥模型（关键）

- **DB 位置**：默认 `<exe>\data\connections.db`；exe 目录只读时回退 `%LOCALAPPDATA%\mrdp\data`（`Program.ResolveDbPath`）。
- **DEK（数据加密密钥，32 字节）** 三种存放形态，存在 `app_meta` 表：
  - `dek_v2_obf`（`obf1$…`）—— **可移植**、无启动密码（默认）。用固定**公开**混淆 key 包裹，整个文件夹拷走仍可解。
  - `dek_v2_pw`（`pbkdf2-sha256$…`）—— 启动密码模式，用 PBKDF2(600k) 派生 key 包裹 DEK。
  - `dek_v2`（`dpapi:` hex）—— 旧的 DPAPI 机器封装；打开时若能解封会**自动迁移**成 `dek_v2_obf`。
- **字段加密**：连接表里 `name/host/username/password/domain/precmd` 以 `v2:`（AES-256-GCM）存储；`ConnectionRecord` 在内存中始终是明文。`proxies` 表同理：`name/host/username/password` 加密，`kind/port` 是明文整数。
- **代理**：`proxies` 表 + `app_meta` 里的 `proxy_global_enabled` / `proxy_global_id`（全局默认代理）。连接表用 `proxy_enabled` / `proxy_id` 引用；删代理会连带清掉引用它的连接和全局默认。
  - **生效顺序**：连接自己勾选的代理 > 全局默认代理 > 直连。启动器（唯一开库的进程）在 `Db.ResolveProxy` 里定好，再经 `--proxy/--proxyhost/--proxyport/--proxyuser` + env `MRDP_PROXY_PASSWORD` 交给会话子进程。
  - **转发实现**：`ProxyRelay` 在会话子进程里起本地回环监听，控件连 `127.0.0.1:<临时端口>`，中转去和代理做 SOCKS5 / HTTP CONNECT 握手。**副作用：NLA 的 SPN 变成 `TERMSRV/127.0.0.1`、Kerberos 退 NTLM、服务器重定向会绕过代理。**
- **启动密码**：启用 = 把同一个 DEK 改用密码包裹（DEK 不变，旧密文仍可解），并删除两份无密码 DEK 副本。`Program.cs` 在打开启动器前弹解锁门。

## 约定与注意

- **DPI**：全程**手动**按 `GetDpiForWindow` 缩放，`AutoScaleMode.None`，**不加 app.config**（保持单文件）。**切勿** 同时开 AutoScale，会双重缩放。
- **日志**：`Log.Enabled` 默认 **false**，`Log.Line` 是 no-op。通过设置里「启用日志」开关（`app_meta.log_enabled`）开启；启动器开了才会给会话子进程加 `--log`。排查问题前先开开关再连接。
- **启动器单实例**：每个登录会话只允许一个启动器；再次启动会把已运行的那个（含其打开的对话框/解锁框）调到前台后退出。`--session` / `--selftest` 不参与，会话窗口可以开任意多个、启动器关了也照常运行。
- **会话子进程不开库**：所有数据经 `--session` 命令行 + `MRDP_SESSION_PASSWORD` env 传入；只有启动器进程碰 SQLite。
- **命令行拼接**：派生会话进程时字符串参数必须用 `LauncherForm.Q()`（按 CommandLineToArgvW 规则转义，正确处理结尾反斜杠/引号），不要用朴素的 `\"…\"` 包裹。
- **`IMsRdpExtendedSettings` 必须按 DISPID 调用**，按名调用会静默失败 —— 这是最容易踩的坑。

## 现状

- 加密/DB 全链路自检通过；已用真实 RDP 服务器验证过上屏、键鼠、全屏(F11)、分辨率自适应。
- 证书校验/TOFU **未实现**：`AuthenticationLevel=0`，不校验服务器证书。ActiveX 控件不暴露证书回调，要做 TOFU 需启动器在派生会话前自行预连接 TLS 探测拿指纹。相关字段/接口已从代码中清除。
