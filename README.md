# ShutdownCleanup

开机常驻的托盘程序、加速器、壁纸、商店、语音助手，经常在关机时卡住「正在关闭 N 个程序」，或者干脆让关机拖到几十秒。

**ShutdownCleanup** 是一个 16 KB 的单文件小工具：先礼貌让这些程序自己退出，超时再连同子进程一起强杀，全程不到 1 秒。

它既能被计划任务在关机时自动唤起（监听 System 事件 1074），也可以直接双击运行，手动清理一次。

---

## 它做了什么

1. **一次枚举**：`GetProcesses()` 拿全量快照，按进程名匹配清单（16 ms 级别）。
2. **礼貌关闭**：对目标进程的主窗口 `PostMessage(WM_CLOSE)`，不阻塞、不会像 `CloseMainWindow()` 那样被挂死的窗口拖住。
3. **提前收工**：每 100 ms 轮询一次，全都退出就立即返回（实测关记事本 233 ms），不再无脑睡 900 ms。
4. **强杀进程树**：幸存者用 `taskkill /F /T /PID` 并行强杀，子进程一并带走；豆包这种一次起 20 个进程的，也不会留下尾巴。
5. **复核一次**：仍有存活的再补一刀，并把结果写进日志。

## 为什么清单是这些

清单来自实测的关机阻塞日志（`cleanup.log`），只包含用户会话里的常驻程序：

| 进程名 | 是什么 | 为什么上榜 |
| --- | --- | --- |
| `Doubao` | 豆包桌面端 | 一次可起 19 个子进程，关机时排队退出很慢 |
| `GameViewer` | 联想游戏中心 | 常驻托盘 |
| `LenovoAppStore` / `LenovoTray` / `LenovoInternetSoftwareFramework` | 联想商店与托盘框架 | 常驻且不响应关机 |
| `Nahimic3` / `nahimicNotifSys` | Nahimic 音效 | 常驻音效服务前端 |
| `wallpaper32` | Wallpaper Engine | 壁纸程序，退出慢 |
| `Rainmeter` | 桌面挂件 | 常驻桌面 |
| `Steam++` / `Steam++.Accelerator` | Watt Toolkit | 网络加速常驻 |
| `fastpdf` | 极速 PDF | 常驻后台 |
| `SOGOUSmartAssistant` | 搜狗智能助手 | 常驻且会弹窗 |
| `哔哩哔哩` | B 站桌面端 | 常驻托盘 |

**永远不会碰的**：`explorer`、`dwm`、`csrss`、`winlogon`、`services`、`lsass`、`svchost`、`sihost`、`RuntimeBroker`、`audiodg`、杀软组件等外壳/系统/安全进程，配置里写进去也会被过滤；此外还会跳过 Session 0（服务会话）和自己。

## 用法

```
ShutdownCleanup.exe              正常执行：礼貌关闭 → 超时强杀进程树
ShutdownCleanup.exe --dry-run    只列出会关闭哪些进程，不动手
ShutdownCleanup.exe --verbose    额外打印配置路径等调试信息
ShutdownCleanup.exe --add=名称   把进程名追加到 config.json 的 extra_targets
ShutdownCleanup.exe --quiet      不输出到控制台，只写日志
ShutdownCleanup.exe --help       帮助
```

直接双击 exe 等同于第一条：立刻清理一次。

## 配置

`config.json` 放在 exe 同目录（便携），没找到就用 `%LOCALAPPDATA%\ShutdownCleanup\config.json`。

```json
{
  "grace_ms": 800,
  "retry_ms": 400,
  "targets": ["Doubao", "GameViewer", "..."],
  "extra_targets": ["自己的进程名"],
  "never_kill": []
}
```

- `grace_ms`：礼貌关闭的等待上限（200–5000 ms），有进程提前退出就提前结束。
- `retry_ms`：复核前再等多久。
- `targets`：完整替换内置清单。
- `extra_targets`：在内置清单上追加。
- `never_kill`：在内置保护名单上追加。

## 装到关机流程

以管理员身份运行 `install-task.cmd`，会注册计划任务 `ShutdownCleanup`：

- 触发：`System` 日志中 Provider `User32`、EventID `1074`（系统/程序发起关机）。
- 执行：exe 本体（不再经过 powershell.exe，省掉 ~300 ms 启动开销）。
- 超时上限：20 秒；失败不影响关机继续。

卸载：`uninstall-task.cmd`（或 `schtasks /delete /tn ShutdownCleanup /f`）。

## 日志

`%LOCALAPPDATA%\ShutdownCleanup\cleanup.log`，超过 1 MB 自动滚动为 `.log.1`。每次运行会记录目标、关闭耗时、强杀结果与总计耗时。

## 自己编译

需要 .NET Framework 4.x 自带的 `csc.exe`，无第三方依赖：

```
build.cmd
```

产物在 `dist\ShutdownCleanup.exe`。

## 说明

- 只杀**当前用户会话**里清单内的进程，不需要管理员权限。
- 强杀会丢掉程序未保存的状态，这是关机动作为了不卡关机的取舍；介意的话用 `never_kill` 或把该程序从 `targets` 移除。
- 已知局限：带「未保存」弹窗的程序在礼貌关闭阶段会留在原地，随后被强杀。

## License

MIT
