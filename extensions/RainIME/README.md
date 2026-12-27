# RainIME

Rain Strap 的 Roblox 输入法修复扩展。独立 EXE（.NET Framework 4.8，无需管理员权限，无额外依赖）。

只在**呼出游戏内聊天框 / 输入框**时启用你的系统输入法（微软拼音、搜狗、QQ 拼音、微信输入法等），其余时间自动关闭输入法，避免中文输入法拦截 WASD、Shift、空格等游戏按键。开启时直接复用系统里正在使用的输入法，不实现自己的候选框。

## 工作方式

- **游戏中（Playing）**：`RobloxPlayerBeta.exe` / `RobloxPlayer.exe` 在前台且没有在输入文字。守护保留进入 Roblox 前记录的输入法布局（如果被 Roblox 强制改成英语（美国）键盘会切回），但把输入法关闭（`WM_IME_CONTROL` → `IMC_SETOPENSTATUS=0`，同时把 conversion mode 的语言位清零）。游戏中按 Shift 等误开的中文输入法会被立刻关闭，按键直达游戏。
- **输入中（Input）**：检测到呼出聊天框或点进输入框，打开输入法并恢复上次记住的中英文模式；之后打字与 Shift 切换完全交给系统输入法自己处理。
- **其他（Outside）**：前台不是 Roblox Player 时不做任何修改，只记录你在其他程序里使用的输入法，供下次进入 Roblox 时恢复。

### 呼出输入框的判定（可在设置窗口分别开关）

1. 游戏中按 `Enter` 或 `/`（Roblox 默认聊天键；`/` 要求未按 Shift 的物理 `/` 键位置）；
2. 点击时鼠标光标是文本光标（系统 I 形光标，或热点位于图像中央的自定义光标，如 Roblox 的 `IBeamCursor.png`）；
3. 点击 Roblox 窗口左上角“聊天按钮区域”（默认 176×72 逻辑像素，按窗口 DPI 缩放）；
4. 兜底：点击 Roblox 窗口后 2.5 秒内把输入法切到中文（例如点进了一个未被识别的输入框然后按 Shift），也会进入输入状态并保持输入法打开。

### 退出输入状态并自动关闭输入法

聊天框/输入框内按 `Enter`（发送）、`Esc`，或点击到文本光标与聊天区域之外；Alt+Tab 切走也会记住当前模式并关闭 Roblox 窗口的输入法。

### 记住中英文模式

在聊天框/输入框内用输入法自身的方式切换中英文（如 Shift）会被观察并写回 `settings.json` 的 `RememberedChinese`：

- 记住中文 → 下次呼出时打开输入法并切到中文；
- 记住英文 → 下次呼出时保持英文（不打开中文模式），在聊天框内按 Shift 切到中文后自动记住。

设置窗口也可以手动“设为中文 / 设为英文”。

### 安全边界

- 只向 Roblox 窗口投递普通窗口消息：发往默认 IME 窗口的 `WM_IME_CONTROL`（`IMC_GETOPENSTATUS` / `IMC_SETOPENSTATUS`、`IMC_GETCONVERSIONMODE` / `IMC_SETCONVERSIONMODE`）和 `WM_INPUTLANGCHANGEREQUEST`（切回输入法布局）。
- 不注入、不挂钩 Roblox 进程、不读写其内存、不改动客户端文件、不安装/卸载键盘布局、不修改输入法列表（Preload）。
- 键盘/鼠标使用低级钩子（`WH_KEYBOARD_LL` / `WH_MOUSE_LL`）只读观察按键与点击，不拦截、不改写，忽略注入事件；只在 Roblox Player 进程存在时安装，Roblox 不运行时自动卸载。
- 退出时按记住的模式把 Roblox 窗口的输入法交还系统。

## 安装

1. 构建（生成 `dist\RainIME.exe`）：
   `powershell -ExecutionPolicy Bypass -File extensions\RainIME\build.ps1`
2. 把 `RainIME.exe` 放到 `RainStrapData\Expand\RainIME\RainIME.exe`（与启动器同目录的 `RainStrapData`，安装版即 `...\RainStrap\RainStrapData\Expand\RainIME\`）。
   也可以在构建时直接安装：
   `powershell -ExecutionPolicy Bypass -File extensions\RainIME\build.ps1 -InstallDir "D:\...\RainStrap\RainStrapData\Expand\RainIME"`
3. 双击 `RainIME.exe` 启动（托盘出现蓝色“中”图标）。关闭设置窗口会隐藏到托盘；右键托盘可打开设置、启用/停用、立即关闭输入法或退出。
4. 想登录后自动运行：把 `RainIME.exe` 的快捷方式放进 `shell:startup`。

> 当前 Rain Strap 的「扩展总控」内置了 RainGlass、RainRec、RainTranslate、RainManager 的启动逻辑，不会自动发现新的扩展，因此 RainIME 需要手动启动（或放进启动文件夹）。如果启动器的扩展总控以后按下面的环境变量约定启动它，RainIME 会以隐藏模式运行并由启动器管理生命周期。

## 作为 Rain Strap 扩展被启动（环境变量约定）

参照 RainGlass 使用的 `RAINSTRAP_*` 约定：

| 变量 | 含义 |
| --- | --- |
| `RAINSTRAP_IME_DATA` | 数据目录；默认：EXE 位于 `...\Expand\RainIME` 时为 EXE 目录，否则 `%LOCALAPPDATA%\RainIME` |
| `RAINSTRAP_IME_SETTINGS` | 启动器管理的设置 JSON 路径；默认 `<数据目录>\settings.json`。文件变化后约 0.5 秒内自动重新加载 |
| `RAINSTRAP_IME_LAUNCHER_PID` | 启动器进程 PID：设置后以隐藏模式启动（只留托盘图标），进程退出时扩展自动结束 |
| `RAINSTRAP_IME_STOP_FILE` | 停止文件路径：文件出现时扩展正常退出；启动时已存在则立即退出 |
| `RAINSTRAP_IME_HIDE_PANEL` | `1` 时启动后不显示设置窗口 |
| `RAINSTRAP_IME_TELEMETRY` | 遥测 JSON 输出路径（状态变化时及每 1 秒更新）：`state`、`trigger`、`status`、`remembered`、`ime`、`layout`、`preferred`、`layoutPending`、`robloxRunning`、`time` |

## 设置文件

`settings.json`（数据目录）字段：

| 字段 | 默认 | 说明 |
| --- | --- | --- |
| Enabled | true | 总开关 |
| OpenOnChatKeys | true | Enter / `/` 呼出聊天框时打开输入法 |
| OpenOnTextCursorClick | true | 点击文本光标时打开输入法 |
| OpenOnChatZoneClick | true | 点击左上角聊天按钮区域时打开输入法 |
| ClickThenShift | true | 点击后短时间内切到中文也进入输入状态 |
| RememberedChinese | true | 上次记住的聊天模式 |
| ChatZoneWidth / ChatZoneHeight | 176 / 72 | 左上角聊天区域大小（逻辑像素，40–800 / 24–600） |
| ClickThenShiftMs | 2500 | 兜底判定的时间窗口（毫秒） |

## 从源码构建与验证

需要 Windows 和 .NET Framework 4.x 自带的 `csc.exe`：

```powershell
powershell -ExecutionPolicy Bypass -File extensions\RainIME\build.ps1
powershell -ExecutionPolicy Bypass -File extensions\RainIME\verify\run-checks.ps1            # 离线 + 真实 IME 探针
powershell -ExecutionPolicy Bypass -File extensions\RainIME\verify\run-checks.ps1 -Offline   # 只用伪造环境离线检查
```

- 离线检查用伪造环境覆盖 `ImeGuard` 的全部状态转换（布局恢复、误开自动关闭、Enter / `/`、文本光标点击、左上角区域点击、点击后 Shift 兜底、记住中英文、离开 / 禁用 / 退出时交还输入法等）以及设置与遥测读写。
- 真实 IME 探针在子进程里创建一个临时窗口（不加载/卸载任何键盘布局），只对这个临时窗口调用真实的 `WM_IME_CONTROL` 收发接口，验证 open / conversion mode / 记忆模式在真实 Windows 输入法栈上的往返。

## 已知限制

- Roblox 不向外部暴露“聊天框是否聚焦”。除 Enter、`/` 外，点击呼出只能靠光标形状与左上角区域判断；未被识别的输入框可用“点击后按 Shift”兜底，仍不适用时可在游戏内用 Enter 或 `/` 呼出聊天框。
- 不同输入法（微软拼音、搜狗、QQ 拼音、微信输入法等）对 `IMC_SETOPENSTATUS` / `IMC_SETCONVERSIONMODE` 的实现略有差异：RainIME 按 TSF/IMM32 通用约定同时设置 open 状态与语言位（中文 = open 1 + 语言位 1，英文 = open 0 + 语言位 0），且每次操作前先读取实际状态再决定是否写入。若某个输入法完全忽略这两个接口，仍可手动用它的 Shift 切换，但自动开关可能无效；可在设置窗口的“最近状态”和 `RainIME.log` 中查看实际读写结果。
- 不能修复 Roblox 客户端自身屏蔽第三方输入法的问题（例如 Google 日本語入力、Rime 小狼毫在 Roblox 内不出现候选框）。
- 如果 Roblox 以管理员身份运行而 RainIME 不是，Windows 会隔离输入队列，此时请以相同权限运行 RainIME。
