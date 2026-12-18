# 参与 FlowNote

欢迎提交可复现的问题、文档纠错和小范围改进。涉及存储格式、迁移或交互习惯的改动，建议先开 Issue 讨论兼容性。

1. Fork 仓库，从 main 新建分支。使用 Windows 和 .NET 10 SDK。
2. 在 `src/` 修改 WPF 应用，在 `tests/` 增加对应的 xUnit 测试。测试使用临时目录和虚构数据。
3. 在仓库根目录运行以下命令。涉及文件写入时，覆盖原件变化、失败恢复和重启读取的场景。

```powershell
dotnet build FlowNote.slnx -c Release
dotnet test FlowNote.slnx -c Release --no-build
```

提交 PR 时说明如何复现和验证。手动运行应用会使用当前 Windows 用户的笔记库，请先备份，使用独立测试账户验证迁移或删除。请勿提交真实笔记、索引、含私人路径的截图或构建产物。
