# FrpGUI

FrpGUI 是一个 Windows 便携工具，可配置 FRP 端口映射，也可让两台电脑共用客户端的网络出口。两端各运行一个 FrpGUI，即可为浏览器、命令行工具和其他应用提供本地 HTTP / SOCKS5 代理。

**[下载 Windows x64 离线版](https://github.com/fangxielian0116/FrpGUI/releases/latest/download/FrpGUI-win-x64.zip)** · [版本记录](https://github.com/fangxielian0116/FrpGUI/releases) · [双机配置示例](#快速开始)

![FrpGUI 客户端界面。电脑 B 将本地 TCP 8080 映射到服务端的 18080](docs/frpgui-tcp.png)

## 下载与启动

适用于 Windows 10 22H2 和 Windows 11 x64，使用系统自带的 .NET Framework 4.8。将 `FrpGUI-win-x64.zip` 整包解压到可写目录，再双击 `FrpGUI.exe`。离线包包含官方 FRP v0.72.0 和 Xray-core v26.11.9。

**从旧版升级**：选择方便中断隧道的时间，从托盘退出 FrpGUI，备份并保留原目录中的 `data`，再把新版 ZIP 完整解压覆盖到原目录。服务端分流需要 `xray\geosite.dat` 和 `xray\geoip.dat`，请连同核心程序一起更新。重新打开后可继续使用原有配置和配对码。

## 主要功能

- 客户端与服务端可分别保存多套配置，每端运行一套，两端可以同时运行。
- 客户端支持 TCP、UDP、HTTP 和 HTTPS 映射，可单独启用或停用每条映射。
- 两台电脑可分别开启本地代理，使用客户端电脑的网络访问网站。支持 HTTP、HTTPS CONNECT 和 SOCKS5 TCP。
- 启动时生成并校验 TOML。运行日志实时显示，可复制排查问题。
- 关闭窗口后继续在系统托盘运行。配置随程序目录携带。

## 快速开始

### 两台电脑共用客户端的网络

1. 在出口电脑的「客户端」页配置好 FRP 连接，勾选「开启本地代理」。首次启用时，点「复制配对码」并确认，然后点击主界面的「启动」。这台电脑的本地代理会独立运行，在服务端离线时也能使用。
2. 在日常电脑的「服务端」页勾选「使用客户端代理」，粘贴配对码后启动。看到「系统代理已开启」时，浏览器即可通过隧道使用出口电脑的网络。两边可以按任意顺序启动，以后使用已保存的配置即可。
3. 两端默认监听各自的 `127.0.0.1:17890`。读取 Windows 系统代理的应用会自动使用它。已指定代理地址的应用可以填 `http://127.0.0.1:17890`，或在 FrpGUI「设置」中沿用旧端口；首次迁移时请先退出占用该端口的旧代理程序。

FrpGUI 自动建立私有 STCP 隧道，现有的 FRP 连接端口即可使用，不用手动添加代理映射。配对码是这个代理出口的访问密钥，只分享给使用端。系统代理适用于当前 Windows 用户的默认网络连接。

### 哪些网站走本机，哪些走客户端？

在「使用客户端代理」的电脑上，FrpGUI 根据目标地址选择出口。系统代理、显式 HTTP 代理和 SOCKS5 入口使用相同的分流规则。

| 目标 | 默认出口 |
| --- | --- |
| 内置规则命中的国内域名和国内 IP、局域网地址、额外直连白名单 | 本机网络 |
| B 站、抖音的主站及常用视频和图片域名 | 本机网络，离线规则库已收录，无须手动添加 |
| 微软商店目录、账号登录、授权和下载等预设端点 | 本机网络，两端还会将这些地址加入 Windows 代理例外 |
| Google 服务及未命中直连规则的地址 | 通过 FRP 隧道，从客户端电脑出网 |

「服务端 → 设置 → 直连白名单」只显示额外规则。每行可填一个域名、网址、IP 或 CIDR 网段。网址按主机名匹配，普通域名包含子域，`keyword:文字` 匹配域名中的关键词。手动指定的直连域名优先。首次打开尚未配置白名单的服务端配置时，程序会尝试读取本机 v2rayN 的直连规则，也可点击「从 v2rayN 导入」选择 `binConfigs/config.json`。运行中修改并确定后，代理分流会重新启动，普通端口映射继续运行。[微软商店网络端点](https://learn.microsoft.com/en-us/intune/fundamentals/endpoints)

代理就绪后，点击「启动 Antigravity」即可用本页显示的端口启动程序。启动按钮设置本次进程的 HTTP 和 HTTPS 代理，并传入 Chromium 代理参数。已打开 Antigravity 时，请先完全退出再从此按钮启动。

关闭代理或从托盘退出时，FrpGUI 恢复之前的 Windows 代理配置；如果已手动更改，优先保留手动设置。服务端失去客户端时先恢复原设置，重连后自动切回。异常退出后重新打开 FrpGUI 可恢复遗留设置。恢复记录保存在当前账户的 `%LOCALAPPDATA%\FrpGUI\SystemProxy` 下。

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
| 远端已连接，代理仍显示已退出 | 查看 Xray 的启动日志。若提示找不到 `geosite.dat` 或 `geoip.dat`，将本版 ZIP 中的 `xray` 目录完整解压到程序旁，在服务端页关闭并重新勾选「使用客户端代理」。 |
| `frpc.exe` 缺失或启动报 Windows 错误 5 | 查看 Windows 安全中心的保护历史记录。Microsoft Defender 可能将官方 `frpc.exe` 标记为 `PUA:Win32/FRProxy`。请核对发布来源和 SHA-256，按电脑的安全策略处理。[微软说明](https://support.microsoft.com/zh-cn/windows/security/windows-security/protection-history-in-the-windows-security-app) |

## 构建与测试

在 Windows x64 的 PowerShell 中运行以下命令。构建脚本使用 .NET Framework 自带的 C# 编译器，并校验 FRP 与 Xray 官方压缩包的 SHA-256。

```powershell
# 编译并打开调试版，使用独立的配置目录
powershell -NoProfile -File .\build.ps1 -RunDebug

# 生成离线发布包
powershell -NoProfile -File .\build.ps1

# 使用已有的官方核心压缩包构建
powershell -NoProfile -File .\build.ps1 -FrpArchive .\frp_0.72.0_windows_amd64.zip
```

调试版在 `build\debug`，正式 ZIP 在 `dist\FrpGUI-win-x64.zip`。重新构建调试版前，从托盘退出正在运行的调试实例。

构建后可以运行回环验收脚本，覆盖四种端口映射、鉴权、双端代理、国内和自定义分流、掉线重连、托盘及代理设置恢复。测试使用独立配置与回环端口，OpenSSL 用于生成临时 TLS 证书。

```powershell
powershell -NoProfile -File .\tests\smoke.ps1 -OpenSsl 'C:\path\to\openssl.exe'
```

离线构建可以同时传入 `-FrpArchive` 和 `-XrayArchive` 指定两个官方 ZIP。构建脚本校验固定版本的 SHA-256，并随包分发许可证。

FrpGUI 使用 [fatedier/frp](https://github.com/fatedier/frp) 和 [XTLS/Xray-core](https://github.com/XTLS/Xray-core) 的官方核心。许可证分别位于离线包的 `frp/LICENSE` 和 `xray/LICENSE`。
