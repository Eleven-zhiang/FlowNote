# FlowNote

[![Windows](https://github.com/Eleven-zhiang/FlowNote/actions/workflows/windows.yml/badge.svg)](https://github.com/Eleven-zhiang/FlowNote/actions/workflows/windows.yml)
[![License MIT](https://img.shields.io/badge/license-MIT-16765d)](LICENSE)

把散落在电脑里的 TXT 整理成一个本地笔记库。用标签切换草稿，按文件夹分类，把完成的任务移到文末。正文始终可以用普通文本编辑器读取。

A local-first plain text notebook for Windows. Organize TXT files, pin tabs, merge notes and recover earlier drafts. Chinese interface.

**[下载 Windows x64 版](https://github.com/Eleven-zhiang/FlowNote/releases/latest)** · [使用手册与快捷键](docs/guide.md) · [反馈问题或建议](https://github.com/Eleven-zhiang/FlowNote/issues/new/choose)

![FlowNote 笔记菜单，可按标题搜索、查看最近关闭的笔记和管理分类](docs/library.png)

## 第一次使用

1. 安装 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10) 的 Windows x64 版本。下载发行页中的 FlowNote ZIP，完整解压后运行 `FlowNote.exe`。
2. 按 `Ctrl+N` 新建笔记，输入标题后回车。停笔约 650 毫秒后自动保存草稿。按 `Ctrl+M` 搜索标题或拖动笔记到分类。
3. 选中整行，右键「标记完成」，任务会移到末尾。按 `Ctrl+Z` 可撤销。历史版本可作为独立草稿打开。

## 托盘与可选扩展

关闭窗口或按 Alt+F4 会保存草稿并收起到系统托盘。单击托盘图标或再次启动程序即可恢复。备份或升级前，请右键托盘图标选择「退出」。

在「设置 → 扩展管理」中启用股票行情或加密市场，再点击「新建笔记」右侧的箭头打开行情标签。扩展默认停用，刷新时分别联网获取腾讯沪深行情或 OKX 现货行情。笔记功能可以离线使用。详见[扩展说明](docs/guide.md#扩展)。

## 处理已有 TXT

| 目的 | 操作 | 原件会怎样 |
| --- | --- | --- |
| 继续编辑原文件 | 打开 → 编辑 | 自动保存只写草稿，按 Ctrl+S 才写回原件 |
| 批量收进笔记库 | 整理 → 导入所选 | **默认移动**，如需复制请先勾选「保留原文件」 |
| 把多份文件拼成新笔记 | 整理 → 合并所选 | 只读取原件 |

笔记库默认位于 `%LOCALAPPDATA%\FlowNote`，数据未加密。备份时请退出应用，复制整个当前笔记库。关联的外部原件需单独备份。详见[存储与升级](docs/guide.md#存储与升级)。

## 从源码运行

在 Windows 上安装 .NET 10 SDK，在仓库根目录运行以下命令。

```powershell
dotnet build FlowNote.slnx -c Release
dotnet test FlowNote.slnx -c Release --no-build
dotnet run --project src/FlowNote.csproj -c Release --no-build
```

从源码运行时，解决方案会分别编译两个扩展。打开「设置 → 扩展管理」，安装对应的输出文件夹后再启用。仅安装可信来源的扩展，扩展以当前用户权限运行。

- 股票行情 — `extensions/Stocks/bin/Release/net10.0`
- 加密市场 — `extensions/Crypto/bin/Release/net10.0`

欢迎[参与开发](CONTRIBUTING.md)。项目采用 [MIT 许可证](LICENSE)。
