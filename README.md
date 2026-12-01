# FrpGUI

FrpGUI 是一个 Windows 便携图形工具。它可以配置并运行本机的 FRP 客户端和服务端，支持 TCP、UDP、HTTP 和 HTTPS 映射。

## 使用

1. 将离线 ZIP 解压到可写目录，运行 `FrpGUI.exe`。适用系统为 Windows 10 22H2 或 Windows 11 x64。
2. 在「服务端」填写监听地址和连接端口。HTTP 和 HTTPS 映射需要分别设置对应的入口端口。
3. 在「客户端」填写服务端地址、连接端口和相同的令牌，再添加所需映射。HTTPS 映射的本地服务需要提供 HTTPS。
4. 先启动服务端，再启动客户端。可以在各自的「运行日志」里查看连接和映射结果。首次本机联调可使用两端预填的配置。

同一工具可以在两台 Windows 电脑上分别运行服务端和客户端。服务端应监听客户端能访问的地址，客户端填写该地址。用另一台电脑访问映射时，还需要将对应端口放行到服务端。

关窗后，FrpGUI 继续在系统托盘运行。双击托盘图标或再次运行同一目录的 `FrpGUI.exe` 可重新打开窗口。从托盘菜单选择「退出」会停止本工具启动的 FRP 进程。

配置和令牌保存在程序旁的 `data` 目录。迁移前先退出程序，再复制整个解压目录。分享日志时使用界面上的「复制」，配置目录含有令牌。

如果客户端日志提示 `frpc.exe` 缺失或被 Windows 拒绝运行，可到 Windows 安全中心查看保护历史记录。Microsoft Defender 可能将官方 FRP 客户端识别为 `PUA:Win32/FRProxy`。请核对官方来源和 SHA-256，并按当前电脑的安全策略处理。

## 从源代码构建

先运行 `powershell -NoProfile -File .\build.ps1 -RunDebug` 打开调试版。调试配置单独保存在 `build\debug\data`。再次构建前可从托盘退出调试版。

在源代码目录运行 `powershell -NoProfile -File .\build.ps1`，生成 `dist\FrpGUI-win-x64.zip`。已有官方 FRP v0.72.0 Windows x64 压缩包时，可使用 `-FrpArchive` 指定路径。构建脚本会比对 FRP 官方的 SHA-256。

发布包中的 FRP 核心遵循随包附带的 Apache 2.0 许可证。发行文件和配置说明见 [FRP 官方发布页](https://github.com/fatedier/frp/releases/tag/v0.72.0)。

构建后可运行 `powershell -NoProfile -File .\tests\smoke.ps1 -OpenSsl <openssl.exe 路径>`，在回环地址验证配置界面、四种转发和托盘行为。测试用的 OpenSSL 只用于生成临时 TLS 证书。
