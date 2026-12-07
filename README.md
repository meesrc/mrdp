# mrdp — RDP 远程连接管理器（C# / WinForms）

基于 **微软 MsRdpClient ActiveX** 控件（`mstscax.dll`，Windows 自带）做的 Windows 轻量 RDP 连接管理器 +
客户端：卡片式启动器管理连接，每次连接开一个独立会话子进程承载 RDP 控件。**完全独立项目，无运行期外部依赖。**

## 技术栈（已落地）
- **语言/UI**：C# + **.NET Framework 4.8** + WinForms，AnyCPU —— **同一个 exe 支持 x86 / x64 / ARM64**。
- **RDP 引擎**：`MsTscAx` ActiveX（`mstscax.dll`），用 `AxHost` 子类 + **晚绑定（dynamic）** 托管，
  **不需要** 生成 AxInterop/Interop 程序集。见 `src/session/RdpAxHost.cs`、`SessionForm.cs`。
- **加密**：`v2:` AES-256-GCM + PBKDF2-SHA256(600k) + DPAPI + `obf1$` 混淆。
  .NET 4.8 没有 `AesGcm`，用 **CNG BCrypt P/Invoke** 实现（`src/store/BCryptGcm.cs`）。
- **存储**：SQLite，**直接 P/Invoke `sqlite3.dll`**。x86 / x64 / ARM64 三份官方 dll 压缩后**内嵌进 exe**，
  启动时按当前进程架构释放到 `%LOCALAPPDATA%\mrdp\native\<架构>-<指纹>\` 并加载 →
  **单文件可移植，拷一个 exe 即可运行**（`src/NativeLibs.cs`）。
- **进程模型**：单 exe 双模式 —— `mrdp` 启动器；`mrdp --session …` 会话子进程，口令经私有环境变量
  `MRDP_SESSION_PASSWORD` 传入、读后即清（不走命令行）。

## 目录
```
mrdp/
├── README.md / CLAUDE.md / LICENSE
├── mrdp.sln / mrdp.csproj / app.manifest
├── lib/{x86,x64,arm64}/sqlite3.dll.gz   # SQLite 官方 dll（gzip），编译时内嵌进 exe
├── Properties/AssemblyInfo.cs
└── src/
    ├── Program.cs NativeLibs.cs SingleInstance.cs Log.cs   # 入口调度 / 内嵌 dll 释放 / 单实例 / 日志
    ├── store/     Crypto BCryptGcm KeySealing Sqlite Db ConnectionRecord ProxyRecord SelfTest
    ├── launcher/  Pal Dialogs LauncherForm   # 卡片式自绘 UI + 各对话框
    └── session/   SessionArgs SessionForm RdpAxHost FsButtonPopup JobObject ProxyRelay ProxyRelayTest
```

## 构建
csproj 用 `FrameworkPathOverride` 指向 .NET Framework 4.8 **运行时**程序集目录，所以不装 4.8 Developer Pack
也能编（需要 Roslyn 编译器，C# 6+ 语法）。有 VS2022 / Build Tools 时用 MSBuild：
```powershell
$msb = "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
& $msb mrdp.sln /p:Configuration=Release
# 产物：bin\Release\mrdp.exe（sqlite3.dll 已内嵌）
```
没有 VS 时，可下载 NuGet 包 `Microsoft.Net.Compilers.Toolset` 解压，直接调用其中的 `tasks\net472\csc.exe`：
```powershell
$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
[xml]$p = Get-Content mrdp.csproj
$src  = $p.Project.ItemGroup.Compile | % { $_.Include }
$refs = "mscorlib","System","System.Core","System.Drawing","System.Windows.Forms","System.Security","Microsoft.CSharp" | % { "/r:$fw\$_.dll" }
$res  = "x86","x64","arm64" | % { "/resource:lib\$_\sqlite3.dll.gz,Mrdp.lib.$_.sqlite3.dll.gz" }
& <toolset>\tasks\net472\csc.exe /nologo /noconfig /nostdlib+ /target:winexe /platform:anycpu /optimize+ /deterministic `
    /define:TRACE /out:bin\Release\mrdp.exe /win32manifest:app.manifest /win32icon:icon.ico `
    @res @refs @src
```
> 若装了 .NET Framework 4.8 Developer Pack，可删掉 csproj 里的 `FrameworkPathOverride` /
> `TargetFrameworkRootPath` 两行，走标准引用程序集。

## 运行 / 自检
```powershell
bin\Release\mrdp.exe              # 启动器（首次自动在 data\ 建库 + 生成 DEK）
bin\Release\mrdp.exe --selftest   # 无界面：加密 + DB + 代理握手自检（应输出 ALL SELFTESTS PASSED，40 项）
```
> exe 是 WinExe，自检输出要这样看：
> `Start-Process bin\Release\mrdp.exe --selftest -Wait -NoNewWindow -RedirectStandardOutput selftest.txt`

## 分发到其他设备（单文件）
`bin\Release\mrdp.exe` 就是全部 —— **只拷这一个 exe** 到目标机器即可运行，sqlite3.dll 已内嵌、首次启动自动释放。
连接库默认建在 **exe 同目录的 `data\connections.db`**（目录只读时回退到 `%LOCALAPPDATA%\mrdp\data`）；
`v2:` 默认用可移植的混淆 DEK，所以**整个文件夹连 data 一起拷到别的机器，连接和密码照样能用**。

目标机器的前置条件（基本都满足，无需安装）：
- **x86（32 位）/ x64 / ARM64 Windows 均可**，同一个 exe，自动选用对应架构的 sqlite。
  ARM64 上装有 .NET Framework **4.8.1**（Windows 11 22H2+ 自带）时原生运行，否则以 x64 仿真运行。
- **.NET Framework 4.8 运行时** —— Windows 10 1903+ 与 Windows 11 **系统自带**；很老的系统才需要装一次。
- RDP 控件 `mstscax.dll`、`bcrypt.dll` 等均为 Windows 自带，无需附带。

## 功能
- 卡片式启动器：增删改连接、双击连接、按最近使用排序；未存用户/密码时连接前弹框输入（不回写）。
  启动器只运行一个，重复打开会把已有窗口调到前台；会话窗口可以同时开多个。
- 无边框全屏时屏幕边缘有一个深蓝半圆按钮（可拖到顶边或右边），点击退出全屏，里面实时显示到服务器的延迟
  （≤100ms 绿 / ≤300ms 黄 / 更高红）。延迟取自 RDP 协议自身的网络检测（控件的 OnNetworkStatusChanged），
  是这条会话连接的真实往返时间，走代理时也包含代理那一段；服务器不提供时不显示数字。
  窗口模式下同样的延迟显示在标题栏「切换无边框全屏」按钮的左边。
- 连接选项：窗口模式（默认 / 全屏 / 无边框全屏，F11 或标题栏按钮切换）、远端缩放（自适应 / 自动拉伸）、
  色彩深度、禁止剪贴板、连接前执行命令（随会话窗口关闭整棵进程树被结束）。
- 代理：SOCKS5 / HTTP CONNECT，单连接指定或全局默认；会话内本地回环中转，只接受本进程连接。
- 安全：字段级 AES-256-GCM 加密；可选启动密码（PBKDF2 600k）；日志默认关闭。

## 已验证 ✅
- `--selftest` 40 项全过：AES-256-GCM / `v2:` / `obf1$` / PBKDF2 封装 / 防篡改 / DB 全链路 / 代理握手。
- 真实 RDP 服务器：上屏、键鼠、全屏(F11)、分辨率自适应。

## 已知限制 ⚠️
- **不校验服务器证书**：`AuthenticationLevel=0`。ActiveX 控件不暴露证书回调，要做 TOFU 需启动器在派生会话前
  自行预连接 TLS 探测拿指纹（暂未做）。在不可信网络上存在中间人风险。
- 走代理时 NLA 的 SPN 变成 `TERMSRV/127.0.0.1`（Kerberos 退 NTLM），服务器重定向会绕过代理。

## 许可证
[MIT](LICENSE)。`lib/*/sqlite3.dll.gz` 为 SQLite 3.54.1 官方构建（`sqlite-dll-win-{x86,x64,arm64}-3540100.zip`
中的 `sqlite3.dll`，gzip 压缩），SQLite 属公有领域（public domain）。
