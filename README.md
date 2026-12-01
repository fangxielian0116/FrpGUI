# FrpGUI

FrpGUI 是一个 Windows 便携工具，用图形界面配置和运行 FRP 客户端（`frpc`）和服务端（`frps`）。在同一个窗口里添加映射、切换配置、启停进程和查看日志。

**[下载 Windows x64 离线版](https://github.com/fangxielian0116/FrpGUI/releases/latest/download/FrpGUI-win-x64.zip)** · [版本记录](https://github.com/fangxielian0116/FrpGUI/releases) · [双机配置示例](#快速开始)

![FrpGUI 客户端界面。电脑 B 将本地 TCP 8080 映射到服务端的 18080](docs/frpgui-tcp.png)

## 下载与启动

适用于 Windows 10 22H2 和 Windows 11 x64，使用系统自带的 .NET Framework 4.8。将 `FrpGUI-win-x64.zip` 整包解压到可写目录，再双击 `FrpGUI.exe`。离线包包含官方 FRP v0.72.0 的两个核心。

## 主要功能

- 客户端与服务端可分别保存多套配置，每端运行一套，两端可以同时运行。
- 客户端支持 TCP、UDP、HTTP 和 HTTPS 映射，可单独启用或停用每条映射。
- 启动时生成并校验 TOML。运行日志实时显示，可复制排查问题。
- 关闭窗口后继续在系统托盘运行。配置随程序目录携带。

## 快速开始

### 让电脑 A 访问电脑 B 的 TCP 端口

假设 B 有个网站监听在 `127.0.0.1:8080`，B 能访问 A 的 IP（示例为 `192.168.1.10`）。在 A 运行 FRP 服务端，在 B 运行 FRP 客户端。

| 在哪台电脑操作 | 在 FrpGUI 里怎么填 |
| --- | --- |
| **A · 服务端** | 监听地址填 `0.0.0.0`，连接端口填 `7000`，生成令牌，点击「启动」。 |
| **B · 客户端** | 服务端地址填 A 的 IP，连接端口填 `7000`，粘贴 A 的令牌。添加 TCP 映射，本地地址填 `127.0.0.1`，本地端口填 `8080`，远端端口填 `18080`。保存映射后启动。 |

客户端日志出现 `start proxy success` 后，在 **A** 的浏览器打开 `http://127.0.0.1:18080`，即可访问 **B** 的网站。

```text
B 的 frpc ──连接──▶ A 的 frps:7000
A 的浏览器 → A:18080 ──转发──▶ B:8080
```

`7000` 是 FRP 两端建立连接的端口。`18080` 是访问入口，由 `frps` 在 A 上监听。`8080` 是 B 上实际运行的网站端口。若 B 连不到 A 的 `7000`，可以把 `frps` 放在两台电脑都能访问的服务器上，使用该服务器的 IP 作为连接和访问地址。[FRP 官方 TCP 示例](https://gofrp.org/zh-cn/docs/examples/ssh/)

想在一台电脑上先验证连接时，两端都选「本机联调」，按服务端、客户端的顺序启动。预填配置使用本机地址、端口 `7000` 和相同的令牌。要验证转发，可以在本机启动一个监听 `8080` 的网站，再用客户端添加上面的 TCP 映射。

### 选择映射类型

| 类型 | 客户端映射 | 服务端入口 |
| --- | --- | --- |
| TCP / UDP | 填本地地址、本地端口和远端端口 | 访问服务端的远端端口 |
| HTTP / HTTPS | 填本地地址、本地端口和域名 | 填对应的 HTTP / HTTPS 入口端口，并将域名指向服务端 |

HTTPS 映射要求后端服务本身提供 HTTPS。令牌用于客户端连接 FRP 服务端，业务访问权限由被转发的服务自行管理。[FRP 配置参考](https://gofrp.org/zh-cn/docs/reference/)

## 托盘与配置迁移

- 双击托盘图标或再次运行同目录的 `FrpGUI.exe`，可以唤回窗口。
- 从托盘菜单选择「退出」，会停止由 FrpGUI 启动的进程。
- 配置和令牌保存在程序旁的 `data` 目录。备份或迁移时，先从托盘退出，再复制整个解压目录。分享文件时留意 `data` 内含令牌。

## 常见问题

| 现象 | 检查位置 |
| --- | --- |
| 客户端连不上服务端 | 确认 `frps` 已启动，客户端能访问填写的连接端口，两端令牌一致。服务端接收其他电脑的连接时，监听地址要覆盖可访问的网卡。 |
| 映射显示成功，访问仍然失败 | 先在客户端所在电脑直接访问后端服务，再检查远端端口、服务端防火墙和需要的路由器端口转发。HTTP / HTTPS 还要核对域名解析和对应入口端口。 |
| 提示端口已被占用 | 查看是哪台电脑上的进程占用了连接端口或映射入口，再为该端选一个空闲端口。 |
| `frpc.exe` 缺失或启动报 Windows 错误 5 | 查看 Windows 安全中心的保护历史记录。Microsoft Defender 可能将官方 `frpc.exe` 标记为 `PUA:Win32/FRProxy`。请核对发布来源和 SHA-256，按电脑的安全策略处理。[微软说明](https://support.microsoft.com/zh-cn/windows/security/windows-security/protection-history-in-the-windows-security-app) |

## 构建与测试

在 Windows x64 的 PowerShell 中运行以下命令。构建脚本使用 .NET Framework 自带的 C# 编译器，校验官方 FRP 压缩包的 SHA-256。

```powershell
# 编译并打开调试版，使用独立的配置目录
powershell -NoProfile -File .\build.ps1 -RunDebug

# 生成离线发布包
powershell -NoProfile -File .\build.ps1

# 使用已有的官方核心压缩包构建
powershell -NoProfile -File .\build.ps1 -FrpArchive .\frp_0.72.0_windows_amd64.zip
```

调试版在 `build\debug`，正式 ZIP 在 `dist\FrpGUI-win-x64.zip`。重新构建调试版前，从托盘退出正在运行的调试实例。

构建后可以运行回环验收脚本，覆盖配置界面、四种转发、鉴权和托盘行为。OpenSSL 仅用于生成测试用的 TLS 证书。

```powershell
powershell -NoProfile -File .\tests\smoke.ps1 -OpenSsl 'C:\path\to\openssl.exe'
```

FrpGUI 使用 [fatedier/frp](https://github.com/fatedier/frp) 的官方核心。随包分发的 `frpc.exe` 和 `frps.exe` 遵循附带的 Apache 2.0 许可证。
