<p align="left"><img src="src/XGLauncher/Assets/XG.png" alt="XG Launcher 标志" width="108"></p>

# XG Launcher（瞎搞启动器）

适用于 Windows 10/11 x64 的 Minecraft Java 版启动器。作者及维护者为 **Zc345370669**。

- 支持 Microsoft 正版及离线账号、独立实例、整合包和游戏加载器管理。
- 支持 Java 自动检测与下载、后台下载、断点续传及模组更新事务恢复。
- 已安装模组和更新按实例分类，可独立展开、滚动和搜索。

## 安装与运行

在 [GitHub Releases](https://github.com/Zc345370669/XG-Launcher/releases) 选择所需的正式版本。v0.1.4 的运行包为 [XGLauncher_v0.1.4_win-x64.zip](https://github.com/Zc345370669/XG-Launcher/releases/download/v0.1.4/XGLauncher_v0.1.4_win-x64.zip)，校验值见同页附件。

1. 解压到可写目录，双击 `XGLauncher.exe`。程序自包含 .NET 运行时。
2. 在「个人游玩」创建或导入实例，按提示准备游戏资源和 Java。
3. 从 v0.1.3 升级时，先关闭旧程序，再将运行包内的新 EXE 替换到原启动器目录。保留原有游戏、存档和账户数据。

[更新日志](CHANGELOG.md) · [历史版本](docs/history/README.md) · [已知问题](docs/KNOWN_ISSUES.md)

## 源码构建

使用 .NET 10 SDK，运行 `dotnet restore`、`dotnet build -c Release` 与 `dotnet test -c Release`。Windows 自包含构建使用 `build-windows.ps1`，详见[构建说明](docs/BUILD.md)。

## 许可证与鸣谢

项目自有代码采用[标准 MIT License](LICENSE)。第三方并不因此成为 MIT，原许可与鸣谢见[第三方声明](THIRD-PARTY-NOTICES.md)。
