# 西门子 TIA Portal 自动化插件（DSH）

在 DeepSeek Harness 中通过西门子官方 **TIA Portal Openness V20** 接口读取、修改并编译校验博途项目（当前版本 0.2.2）：

- **LAD 梯形图**：查看网络、操作数及 FC 调用管脚；切换常开/常闭；替换操作数或常量；串入、并上普通触点（并联生成原生 OR 分支框）；**一步在主程序新增原生 FC 调用网络**；导出/导入完整原生 LAD XML。
- **PLC 块导入**：`tia_project action=import_scl` 可用一份 SCL 源码创建/替换 FC、FB 或全局 DB，自动备份、编译并回滚新增错误；**OB 主程序块不允许由 SCL 生成/替换，仍用 `tia_ladder` 保持 LAD**。
- **HMI 画面**：同时支持 **WinCC Classic** 与 **WinCC Unified**；查看画面与控件；修改按钮、文本域等已有控件的多语言文本和属性，以及画面属性。
- **项目生命周期**：无界面打开 `.ap20` 副本、查看 PLC/块/HMI 概览、编译 PLC、保存、关闭。

> 只对**项目副本**操作。所有写入先在内存中生效，必须显式调用 `tia_project action=save` 才会写入磁盘。

## 环境要求

| 项目 | 要求 |
| --- | --- |
| 操作系统 | Windows（Openness 与本地告警任务均为 Windows 能力） |
| TIA Portal | V20，默认安装路径 `C:\Program Files\Siemens\Automation\Portal V20`；已实机验证 20.0.4 |
| DeepSeek Harness | 支持本地 bundle 插件；已适配 `0.4.0-rc.2` 及兼容的 0.4.x；Node.js ≥ 20 |
| 权限 | 首次注册桥任务、写入 Openness 白名单需管理员；日常项目中操作不需要再次同意权限提示 |
| 网络 | 不访问外网。桥只监听 `127.0.0.1`，RPC 使用每个安装随机生成的本地令牌 |

运行时依赖已随插件提供：`bin\DshTiaBridge.exe` 是无需 .NET SDK 运行的 .NET Framework 4.x 程序。系统没有 TIA V20 时，工具可加载，但 `status/open` 会明确报错。

> 插件源码通过 `@deepseek-ai/dsh-tools` 的 `defineTool` 注册工具，因此 `package.json` 声明了对应的 `peerDependencies`。若把源码复制到别处后 DSH 报 `Cannot find package '@deepseek-ai/dsh-tools'`，请从本目录整体安装（不要只复制 `index.js`），安装后在插件管理中重新启用；需要 DSH `0.4.0-rc.2` 或兼容的 0.4.x。

## 安装与首次启动

1. 把本目录作为**本地插件 bundle** 安装到 DSH，然后在插件管理里确认 `dsh-tia-portal-automation` 已启用。安装后应出现 `tia_project`、`tia_ladder`、`tia_hmi` 三个工具。
2. 在**以管理员身份运行的 PowerShell** 中执行一次：

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\ensure-bridge.ps1
   ```

   脚本做两件事：
   - 为 `bin\DshTiaBridge.exe` 的**当前绝对路径、修改时间和 SHA-256**写入本机 Openness 白名单（`HKLM\SOFTWARE\Siemens\Automation\Openness\20.0\Whitelist`）；
   - 注册并启动计划任务 `DshTiaAutomationBridge`，以当前用户的 **S4U 最高权限**运行桥。这是在本机上获取 `Siemens TIA Openness` 安全组、避免 Openness 报访问权限错误所必需的托管方式，本插件**不会**直接以 DSH 子进程身份创建 TIA Portal。

3. 执行后访问 `http://127.0.0.1:47625/health` 应返回 `ok: true`。也可以从 DSH 调用：

   ```json
   {"action":"status"}
   ```

以后插件发现桥未运行时，会调用同一个脚本按需启动。若 DSH 没有管理员权限且桥任务尚未运行，会返回 `BRIDGE_START_FAILED` 并提示执行上面的命令。重建或升级了桥程序（文件路径/修改时间/哈希变化）后，也必须重新执行一次脚本刷新白名单并重启任务。若使用了自定义 Openness API 路径，构建时向 `scripts\build-bridge.ps1 -ApiDir ...` 指定，运行时为桥任务设置 `DSH_TIA_API_DIR`。

### 卸载 / 清理本机注册

以管理员 PowerShell 执行：

```powershell
Stop-ScheduledTask -TaskName DshTiaAutomationBridge -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName DshTiaAutomationBridge -Confirm:$false -ErrorAction SilentlyContinue
Remove-Item -LiteralPath 'HKLM:\SOFTWARE\Siemens\Automation\Openness\20.0\Whitelist\DshTiaBridge.exe' -Recurse -Force -ErrorAction SilentlyContinue
```

然后从 DSH 停用/移除本插件。备份、日志和工作目录在 `%LOCALAPPDATA%\DshTiaAutomation`；确认不再需要后可删除。清理前先关闭工程。

## 使用方式

用自然语言让 DSH 使用 `tia_*` 工具。推荐流程：

1. 复制并备份工程（TIA 自己的 `.zap20` 或文件副本均可）。
2. `tia_project action=open path=<副本.ap20>`，再用 `overview` 看软件、块和画面名称。
3. 用 `inspect` 读取真实网络/控件/属性；不要手猜 `uid`、`itemId` 或属性名。
4. 修改；检查返回的 `applied`、`verification`、`rolledBack`。
5. `tia_project action=save` 写入磁盘。可关闭重开再检查，最后 `close`。

编写调用型程序的推荐顺序：`import_scl` 创建 FC/FB/DB → `tia_ladder action=inspect` 确认接口/现有网络 → `add_call` 在 LAD 主程序新建调用网络 → `inspect`/`compile` → `save`。

### 示例：梯形图

```json
{"action":"inspect","block":"Main","network":1}
```

```json
{"action":"set_contact_negated","block":"Main","network":1,"uid":"48","negated":true}
{"action":"set_operand","block":"Main","network":1,"old":"旧变量","new":"新变量"}
{"action":"set_constant","block":"Main","network":1,"uid":"12","value":"25","constantType":"Int"}
{"action":"add_series_contact","block":"Main","network":1,"uid":"49","operand":"%I0.3","negated":false}
{"action":"add_parallel_contact","block":"Main","network":1,"uid":"49","operand":"%I0.4","negated":true}
```

`uid` 只在所属网络内有效，先查看当前返回；导入后 TIA 可能重新编号，继续操作应重新 `inspect`，或使用写入结果里的 `afterUid/newContactUid`。`add_parallel_contact` 会在目标触点所在的一段上增加并联支路，并回连到分支汇合点；它不是插入一条全新的网络。

#### 自动添加 FC 调用（`add_call`）

`inspect` 的结果现在包含 `calls`（调用名、类型、EN 与各管脚连接），无须手猜 XML。`add_call` 会读取目标 FC 的真实接口，在块内下一个空 `CompileUnit` 网络壳中生成原生调用和接线，然后自动编译/回滚：

```json
{
  "action": "add_call",
  "block": "Main",
  "callee": "FC_ThreeColorLight",
  "bindings": [
    {"pin": "Enable", "operand": "DB_ThreeColorLight.Enable"},
    {"pin": "Red", "operand": "DB_ThreeColorLight.Red"},
    {"pin": "Yellow", "operand": "DB_ThreeColorLight.Yellow"},
    {"pin": "Green", "operand": "DB_ThreeColorLight.Green"}
  ]
}
```

调用网络的 EN 自动接 `powerrail`，每调用一次新增一个网络。`bindings` 必须恰好覆盖该 FC 的全部 `Input`/`Output` 管脚（`scope` 可设为 `LocalVariable`，默认 `GlobalVariable`）；目前仅支持 `Void` 返回、标量 `Input`/`Output` 的 FC，不接 `InOut` 或非 Void 返回值，调用 FB 或更复杂接口请用原生 XML `import`。如块中没有空的网络壳，会明确返回 `NO_EMPTY_NETWORK`。写入后应重新 `inspect` 并以返回的 `verification`/`applied` 为准。

### 示例：导入 SCL 块（仅 FC/FB/全局 DB）

`tia_project action=import_scl` 可传内联 `code`，或 UTF-8 `sourceFile`（建议绝对路径）；`sourceName` 是临时外部源名（ASCII）。源码可以包含多个 FC/FB/全局 DB 声明。

```json
{
  "action": "import_scl",
  "code": "FUNCTION \"FC_Example\" : Void\nVERSION : 0.1\nVAR_INPUT\n  Start : Bool;\nEND_VAR\nVAR_OUTPUT\n  Lamp : Bool;\nEND_VAR\nBEGIN\n  #Lamp := #Start;\nEND_FUNCTION"
}
```

同名块已存在时须用 `replace: ["FC_Example"]` 显式允许替换；此时会先备份旧块，生成新块后编译，若出现新增错误或生成失败会删除新块/恢复备份并重编译，返回 `COMPILE_REGRESSION`、`rolledBack`、回滚结果。未给 `replace` 的已存在块返回 `SCL_BLOCK_EXISTS`。`ORGANIZATION_BLOCK`、`Main` 等主程序 OB 会以 `SCL_OB_UNSUPPORTED` 拒绝，修改 LAD 主程序请继续使用 `tia_ladder`。生成成功只是内存修改，仍须 `tia_project action=save`。

#### 完整 LAD XML 导入/导出

- `tia_ladder action=export`：把当前 LAD 块的完整原生 XML 写到 `outputPath`（省略时写桥数据目录），返回路径、字节数、块名和语言，便于备份、分析或复用模板。
- `tia_ladder action=import`：用 `xmlFile` 导入单个 LAD 块并**替换当前块**。只接受单顶层 LAD 块、块名与 `block` 一致；自动备份、编译并与基线比较，新增错误会重新导入原 XML 回滚。它可携带 `inspect` 尚未细分的原生 LAD 图元，但不会验证你的工艺意图；应先用 `export` 取得可靠模板并小步检查。

### 示例：HMI

先列出画面，或直接检查一个画面：

```json
{"action":"inspect"}
{"action":"inspect","target":"HMI_RT_1","screen":"主画面"}
```

**Classic** 用 `itemId`：

```json
{"action":"set_item_text","target":"HMI_RT_1","screen":"主画面","itemId":"1A","compositionName":"Text","plainText":"设备运行中"}
{"action":"set_item_property","target":"HMI_RT_1","screen":"主画面","itemId":"1A","property":"ForeColor","value":"0, 128, 0"}
{"action":"set_screen_property","target":"HMI_RT_1","screen":"主画面","property":"BackColor","value":"240, 248, 255"}
```

**Unified** 用 0 起 `itemIndex`，或唯一名称 `item`：

```json
{"action":"set_item_text","target":"HMI_RT_2","screen":"主画面","item":"启动按钮","plainText":"自动运行"}
{"action":"set_item_property","target":"HMI_RT_2","screen":"主画面","itemIndex":3,"property":"BackColor","value":"#FFCC00"}
```

`set_item_text` 的 `property` 默认 `Text`；按钮的另一个状态文本可写 `TextOff` 或 `TextOn`。`culture` 可指定 `zh-CN`/`en-US`，省略则用现有第一语言。`plainText` 转义纯文本并转换换行；Classic 写入为 TIA 富文本 `<body><p>…</p></body>`，Unified 也接受 `text` 中以 `<body` 开头的完整富文本片段。颜色建议用 `#RRGGBB` 或列举的 `R, G, B` 字符串；布尔/数字按 inspect 所示类型写文本值。

只支持已有控件的文本/属性及画面属性；不支持新建或删除控件、修改事件脚本、变量表、报警、配方或任意代码逻辑。

### 编译、回滚与持久化

- **LAD、SCL 块和 Classic HMI**：每次成功导入/生成修改后自动编译对应软件，并与修改前基线比较。诊断只统计真实编译错误的叶子节点，不把 `Compiling finished` 汇总行算作错误。若出现**新增错误**，插件会恢复原块/回滚新建块并重新编译，返回 `COMPILE_REGRESSION` 和 `rolledBack: true`；原有错误不会被当成这次修改引入的错误。`tia_project action=compile` 也返回递归后的 `errorCount/warningCount`。
- **Unified HMI**：当前 TIA V20 的该控件未公开 HMI 编译提供程序，修改成功只能是导入和读回成功。结果含 `verification.compileSkipped: true`，**不会自动编译**；请在 TIA 中打开副本并实际编译，再按需要在线运行验证。
- `verification` 报告 `state/errorCount/warningCount`、基线错误数、新错误数与警告样例；`save` 返回实际路径；`close save=false` 丢弃未保存修改，`save=true` 先保存再关闭。
- 每次写入在 `%LOCALAPPDATA%\DshTiaAutomation\backups` 保留原/修改后的 XML 诊断副本。这**不是**完整项目备份，也不替代版本控制。
- 同一份工程不能被另一个 TIA Portal 实例同时打开；若 `open` 报占用，请先关闭 TIA 中的该工程或换一个副本。

### 查看故障

- `%LOCALAPPDATA%\DshTiaAutomation\logs\bridge.log`：桥启动、连接与 Openness 异常。
- `%LOCALAPPDATA%\DshTiaAutomation\bridge.json`：本地端口、PID、令牌、版本；不要把它分享给不可信的人。
- `%LOCALAPPDATA%\DshTiaAutomation\work\`：最近一次的中间 XML。
- 若报 `OPENNESS_GROUP_MISSING`/访问被拒：确认桥由计划任务启动，而不是从终端直接运行 exe；重建后重新执行 `ensure-bridge.ps1` 刷新白名单。

## 支持边界

详细设计、实测矩阵和已知限制见 [docs/DETAIL.md](docs/DETAIL.md)。核心边界：

- 仅 TIA Portal V20 路径与 `Siemens.Engineering.dll`/`Siemens.Engineering.Hmi.dll` V20。未测试 V19/V21。
- LAD 的细粒度编辑只处理 `inspect` 能识别的既有网络中的标量触点/线圈（普通、取反、赋值/置位/复位线圈等）。`add_call` 只新增“EN 接 powerrail、Void 标量 Input/Output FC”的调用网络；不支持 InOut、非 Void 返回值、FB 多实例调用或任意复杂指令。`export/import` 可复制/替换任意合法 LAD 原生 XML，但写前应自行核对模板。`set_operand` 只改操作数引用，不改 PLC 变量表或重命名变量；新名须保持原层级/数组维度。
- `import_scl` 仅创建/替换 FC、FB 或全局 DB，拒绝 OB；支持 SCL 编译器接受的常见新/旧语法由 TIA 自身决定。原始源文件、备份、诊断与导入结果在 `%LOCALAPPDATA%\DshTiaAutomation`；不要用它覆盖 LAD 的 `Main`。SCL 块与 LAD 调用均可能依赖正确的变量/DB 类型，编译成功不等于工艺正确。
- HMI 只编辑已有的一层 `ScreenItems` 中可由公共属性访问的控件；混合框架、深层嵌套自定义控件、脚本/变量连接创建等不在范围内。
- HMI 的实际 PLC 联动、通信掉线、运行时行为、OB/安全程序、HMI 仿真无法由本插件单独验证；自动编译通过不等于设备安全验收。

## 开发与重建

目录结构：

```text
index.js                    DSH 工具定义（tia_project / tia_ladder / tia_hmi）
lib/bridge-client.js        自动确保桥启动、令牌、串行 RPC 客户端
bridge/*.cs                 C# 本地桥与 Openness 逻辑（使用 V20 公共 API）
bin/DshTiaBridge.exe        预编译桥
scripts/ensure-bridge.ps1  白名单 + S4U 计划任务托管
scripts/build-bridge.ps1   用系统自带 .NET Framework csc 编译
locale/                     DSH 插件标题和简介
```

修改 `bridge/*.cs` 后，停止打开工程，然后重建并重启：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-bridge.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\ensure-bridge.ps1
```

第一条脚本可传 `-KeepRunning` 仅编译到 `DshTiaBridge.build.exe` 做编译检查；正常构建会尝试停止旧桥，成功编译后才替换正式 exe。没有 .NET SDK 也可构建（只需要 .NET Framework 4.x 的 `csc.exe` 和已安装的 TIA V20 API 程序集）。

## 许可

MIT，见 [LICENSE](LICENSE)。
