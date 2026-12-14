# Codex Proxy Launcher

Windows x64 上的 Codex 桌面版和 CLI 局部代理启动器。用 C# 和 WPF 编写，按会话启动 [Mihomo](https://github.com/MetaCubeX/mihomo)，不修改 Windows 系统代理，不创建 TUN 设备。

启动器会先通过本地代理检查出口 IPv4，结果符合本地配置后才允许启动 Codex。窗口会分别显示出口核验结果和实际观测到的目标连接。

## 快速开始

需要 Windows 10 或 11 x64、.NET Framework 4.8、系统自带的 `curl.exe`、已安装的 Codex，以及你有权使用的 VLESS + REALITY 节点。示例中没有可用凭据。

1. 将项目下载或克隆到自己有写入权限的目录。进入项目根目录，运行以下命令。

```powershell
.\src\build.cmd
if (!(Test-Path -LiteralPath .\codex-proxy.yaml)) {
    Copy-Item -LiteralPath .\codex-proxy.example.yaml -Destination .\codex-proxy.yaml
}
notepad.exe .\codex-proxy.yaml
```

2. 在新建的 `codex-proxy.yaml` 里填写下表内容。**不要直接编辑示例文件**，编译时会将它嵌入启动器，用来检查运行时配置。请保留原缩进、字段顺序和固定规则。

| 配置项 | 填写内容 |
| --- | --- |
| `# expected-exit-ip` | 预期的公网出口 IPv4。保留行首的 `#`，启动器会读取这行注释 |
| `server`、`port` | 节点的 IPv4 和 TCP 端口。服务器地址可以与出口地址不同 |
| `uuid` | 服务端分配的 UUID |
| `servername` | REALITY 的服务器名称 |
| `public-key` | 43 字符的 Base64URL 公钥 |
| `short-id` | 2 至 16 个十六进制字符，长度为偶数 |

3. 双击根目录中的 `CodexLauncher.exe`。缺少内核时会从 [Mihomo v1.19.35 官方发布页](https://github.com/MetaCubeX/mihomo/releases/tag/v1.19.35) 下载 Windows AMD64 compatible 版本，并分别校验压缩包和程序的 SHA-256。
4. 出口通过核验后，点击「启动桌面版」。如果已有桌面版，先保存工作，点「等待退出并启动」，再从系统托盘退出旧实例。启动器会在旧进程退出后重新核验。也可以点「启动命令行」并选择工作目录。
5. 保持启动器运行，可以最小化。彻底退出桌面版或 CLI 后，启动器会关闭本次内核。提前关闭启动器同样会释放代理端口，此时仍在运行的客户端可能无法联网。

要从桌面打开，请为 `CodexLauncher.exe` 创建快捷方式。单独复制 EXE 会使程序找不到同目录的配置。

## 怎么判断是否走了代理

- **出口已核验** 表示通过 `http://127.0.0.1:17897` 请求 `https://api.ipify.org` 的返回值与预期一致。端口被占用时会提示所属 PID，不会结束其他程序。
- **已见目标流量** 表示 Mihomo 记录到 `openai.com`、`chatgpt.com` 或其子域名通过 `CODEX-PROXY[Primary]` 建立连接，且本地 TCP 连接所属程序路径与识别出的 Codex 安装路径相符。
- 点「清空显示」后可以重新观察。HTTPS 和 WebSocket 会复用连接，发送一条消息不一定产生新的日志。启动器不解密聊天内容，连接日志不能证明每一个请求的路径。

## 使用范围

- 只给新建的客户端进程设置 `HTTP_PROXY`、`HTTPS_PROXY` 和 `NO_PROXY`。桌面版另带 Chromium 代理参数及 `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS`。本地回调地址绕过代理。
- 由 Codex 启动的子进程可能继承代理变量。端口只监听本机，但未对本机应用做访问控制。其他主动指定该端口的程序也能使用它。忽略代理设置的应用仍可能直连。
- 可选的「隔离登录」调用 `codex login --device-auth`，并用独立 Chrome 或 Edge 配置目录打开授权页。账号或工作区须允许设备码登录。是否复用 CLI 凭据由桌面端决定。启动器不更改默认浏览器。参见 [Codex 身份验证](https://developers.openai.com/codex/auth/)。
- `codex-proxy.yaml` 含明文节点凭据，`launcher.log` 可包含访问域名和程序名。上述文件、缓存、内核及生成的 EXE 已加入 `.gitignore`。分享日志前请检查敏感内容。

## 命令与测试

```powershell
# 进入桌面版启动流程
.\CodexLauncher.exe --desktop

# 独立核验，结束后释放端口。退出码 0 成功，1 失败，2 已有启动器实例。
$p = Start-Process -FilePath .\CodexLauncher.exe -ArgumentList '--check' -WindowStyle Hidden -Wait -PassThru
$p.ExitCode
Get-Content -Encoding UTF8 .\launcher.log -Tail 10

# 编译后执行离线测试，无需节点，不会连接外网
.\tests\Smoke.ps1
```

## 源码结构

| 文件 | 用途 |
| --- | --- |
| `src/Launcher.cs`、`src/Window.xaml` | 窗口、状态和会话生命周期 |
| `src/Clients.cs` | 识别桌面进程、启动客户端和独立登录窗口 |
| `src/Engine.cs` | 下载校验、监听检查、出口核验和日志 |
| `src/NodeConfig.cs` | 校验配置结构和可填写字段 |
| `src/Native.cs` | Windows 端口归属、管道和作业对象 |

这是独立项目，与 OpenAI 及 MetaCubeX 无隶属关系。仓库不包含 Mihomo 二进制文件，其源码与许可见 [Mihomo 上游项目](https://github.com/MetaCubeX/mihomo/tree/v1.19.35)。
