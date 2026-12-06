# CAMPUS NETWORK AUTO CONNECTION

安徽大学校园网自动连接工具，适用于 Windows 10/11 x64。持续检测网页连通性，断网后自动认证，支持系统托盘、登录自启与移动热点维护。

## 下载与使用

从本仓库的 **Releases** 下载 Windows x64 ZIP，解压后双击 `CAMPUS NETWORK AUTO CONNECTION.exe`。首次填写校园网账号和密码，点击「开始监控」。账号与平时网页登录格式一致，需要运营商后缀时一并填写。

- 默认每 15 秒检测一次，检测间隔可设为 5～300 秒。连续两次检测失败后自动连接。
- 有线连接优先，否则尝试连接已保存的 `ahu.portal`。首次使用无线网络时，先在 Windows 中手动连接一次以保存 Wi-Fi 配置。
- 关闭监控中的窗口会缩到系统托盘；双击托盘图标打开窗口，通过托盘菜单「退出」结束程序。
- 勾选「登录 Windows 后自动开始」并开始监控，注册当前用户的登录启动项。移动 EXE 后重新保存设置以更新路径。
- 「联网后自动开启和恢复移动热点」使用 Windows 当前的共享连接、热点名称和密码，可按需关闭。

运行环境：Windows PowerShell 5.1、系统 curl、.NET Framework 4.7.2 或更新版本。Windows 10 较新版本和 Windows 11 通常已包含这些组件。

## 连接与配置

程序针对安徽大学的 `172.16.253.3` 门户与 `ahu.portal` 配置，并非通用校园网认证客户端。有线或无线网卡的校园网 IPv4 用于绑定认证请求，认证通过后再次检查互联网是否可用。

单次连接最多等待约 10 分钟，期间不重复启动连接任务。临时失败后依次等待 30、60、120、240、300 秒重试。账号被拒绝或门户协议改变时暂停认证，修正配置并重新开始监控后恢复。暂停或退出会取消当前连接任务。

账号和密码以当前 Windows 用户的 DPAPI 加密保存在 `%LOCALAPPDATA%\CampusNetworkKeeper\settings.json`。如果已存在兼容的 `%LOCALAPPDATA%\CampusNetworkAutoLogin\credential.xml`，账号和密码同时留空时可以使用该凭据。最近一次连接结果位于 `%LOCALAPPDATA%\CampusNetworkAutoLogin\last-run.txt`。

发布包不包含任何账号、密码、用户配置或运行日志。

## 构建与测试

在 Windows PowerShell 或 PowerShell 中运行：

```powershell
.\Build.ps1 -Test
.\Build.ps1
.\Release.ps1
```

直接使用 Windows 内置 .NET Framework C# 编译器，无需安装 Visual Studio。联网和热点脚本嵌入 EXE，分发时不需要额外放置脚本。

测试覆盖持续监控、热点恢复、脚本调用、中文与特殊字符凭据、失败退避、超时和取消，使用模拟脚本，不提交真实认证或主动断开网络。真实校园网登录与掉线恢复仍取决于校园网环境；门户协议变化需要更新程序。

轮询工作流参考 [AutoNetworkConnection](https://github.com/kuakuaw/Automatic-network-connection)。历史协议实现保留用于回归检查，运行中的自动认证使用内嵌 PowerShell 实现。
