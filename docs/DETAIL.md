# 设计、实测与限制

版本：0.2.2（DSH 本地 bundle）

实现基础：TIA Portal V20 官方 Openness API，不向 TIA 进程注入代码，不伪造项目数据库。

## 架构

```text
DSH 对话 / 模型
   └─ index.js：defineTool 暴露 tia_project、tia_ladder、tia_hmi
        └─ lib/bridge-client.js：校验配置、按需启动、令牌、同一个 Promise 队列串行化 RPC
             └─ http://127.0.0.1:<port>/rpc（X-Dsh-Tia-Token）
                  └─ DshTiaBridge.exe（计划任务 S4U 高权限，位于带 Openness 组的登录会话）
                       ├─ 一个常驻 TiaPortal 实例，一次仅打开一个项目
                       ├─ 导出 SimaticML / WinCC XML 或生成 SCL 外部源 → 结构修改/生成 → Import(Override) → 编译校验
                       └─ %LOCALAPPDATA%\DshTiaAutomation\{work,backups,export,logs}
```

### 为什么用计划任务宿主

本机实测：从已经提升的 DSH/终端进程直接 `new TiaPortal(...)` 仍会因缺少本机 `Siemens TIA Openness` 安全组而被 Openness 拒绝。注册为当前用户、S4U、最高运行等级的计划任务后，桥进程获得该组；同时 Openness 还需要为本桥 exe 在注册表写入路径、修改时间、SHA-256 白名单。`ensure-bridge.ps1` 自动处理两者，客户端只与本机回环端口通信。

注意：桥不会被设计成暴露到局域网；令牌文件在用户本机 `%LOCALAPPDATA%`，不同 Windows 用户不共享。DSH 工具调用串行执行，防止并发写入同一个 Openness 会话。

## 工具与参数

### `tia_project`

| action | 必填 | 结果 |
| --- | --- | --- |
| `status` | — | 桥健康、是否已有打开工程、若已打开则概览 |
| `open` | `path` | 打开指定 `.ap20` 的副本并返回工程名、PLC/HMI 概要及可查看的块/画面目录；首次启动 TIA 可能约 30–60 秒 |
| `overview` | — | 重新读取当前工程；软件/设备、PLC 块/组、HMI 软件与画面 |
| `compile` | 可选 `plc` | 编译指定 PLC 软件，单 PLC 可省略；返回 state/errorCount/warningCount/errors/warnings |
| `save` | — | 将当前内存修改写入磁盘 |
| `close` | 可选 `save` 布尔 | 默认 `false`（不保存并关闭）；`true` 先保存。关闭不会结束桥或杀死 TIA 进程 |
| `import_scl` | `code` 或 `sourceFile`，可选 `sourceName`、`replace` | 用一份完整 SCL 源创建/替换 FC、FB 或全局 DB；生成后编译，失败或新增错误会回滚；拒绝 OB |

`open` 的路径必须是现有绝对 `.ap20` 文件；同一时刻只接受一个项目。

`import_scl` 的 `code` 是内联 UTF-8 完整源；`sourceFile` 是 UTF-8 源文件（建议绝对路径）；`sourceName` 为临时源名，仅 ASCII 字母数字下划线，可省略。`replace` 是当前 PLC 根层块名数组，只有列入的同名块才允许被源码覆盖；覆盖前先导出原 XML 备份。无 `replace` 的已存在块返回 `SCL_BLOCK_EXISTS`。`ORGANIZATION_BLOCK` 声明的 OB 一律以 `SCL_OB_UNSUPPORTED` 拒绝；`Main` 等主程序须保持 LAD。生成失败、编译失败或有新增编译错误时删除新块或用备份重新导入，并将 `rolledBack:true`、`rollback`、诊断和新错误一起返回。

### `tia_ladder`

目标通过 `plc`（可选，只有一个 PLC 时自动选择）与 `block`（块名或 `组/块` 路径）定位。只有 `inspect` 与读取操作是只读的；其余均为修改。

| action | 主要参数 | 行为 |
| --- | --- | --- |
| `inspect` | `block`，可选 `network` | 列出可识别网络、图元类型、UId、操作数、常量及接线关系，并返回 `calls`（调用名、类型、en、每脚 section/type/connection）；指定 N 只返回该网络（1 起） |
| `export` | `block`，可选 `outputPath` | 导出当前 LAD 块完整 SimaticML 原生 XML，返回路径与字节数；只读 |
| `import` | `block`、`xmlFile` | 用单个 LAD 原生 XML 替换当前 LAD 块；校验单顶层块/块名/语言/FlgNet，备份后编译回归回滚 |
| `add_call` | `block`、`callee`、`bindings` | 读取现有 FC 接口，在下一个空 CompileUnit 网络壳中创建新的原生 LAD 调用网络；EN 接 powerrail；编译/回滚 |
| `set_contact_negated` | `uid`、`negated` | 在 Contact 的 `operand` 引脚下增加/移除 `<Negated/>`：`true` 常闭，`false` 常开 |
| `set_coil_negated` | `uid`、`negated` | 对 Coil / SCoil / RCoil 等取反线圈设置同样标志 |
| `set_operand` | `old` 或 `uid`，`new` | 修改原 Access 操作数引用的同层级变量名，保留数组索引结构；不改变量声明，允许全局/局部语法；必须唯一匹配或按 UId 定位 |
| `set_constant` | `uid`，`value`，可选 `constantType` | 修改常量文本；可选类型如 Int/DInt/Real/Bool/Word，实际可用类型以 TIA 校验为准 |
| `add_series_contact` | 目标触点 `uid`、`operand`、可选 `scope`/`negated` | 在目标触点后串入普通触点，重接线路及新操作数引脚 |
| `add_parallel_contact` | 目标触点 `uid`、`operand`、可选 `scope`/`negated` | 创建与目标触点并联的支路并生成 TIA 原生 OR 分支框/汇合接线；不是生成任意布尔表达式 |

`scope` 为 `GlobalVariable`（默认）或 `LocalVariable`。`uid`/`network` 的查找只在指定网络（若给了 `network`）或全块中唯一时成立；歧义会报错。导入后 TIA 会按自己的规则重排 UId，续作请重新 `inspect`，或使用本次返回的 `afterUid` / `newContactUid`。

`add_call` 的 `bindings` 是 `{pin, operand, scope?}` 数组，必须恰好覆盖目标 FC 接口中的每个 `Input`/`Output` 管脚，`scope` 默认 `GlobalVariable`，可设 `LocalVariable`；不存在的管脚、重复或缺失绑定都在写 XML 前报错且不修改工程。当前只支持 `Void` 返回、标量 `Input`/`Output` 的 FC，`InOut` 非空、结构化/复合管脚或非 Void 返回返回明确的不支持错误。它只调用已有 FC，不创建 FC/DB/变量；EN 固定 `powerrail`；每次调用新增一个网络。若块中无空闲 `CompileUnit` 壳，返回 `NO_EMPTY_NETWORK`，可用 `export/import` 手工添加。写入后编译并与基线比较；有新增错误就重新导入原 XML 回滚。

`export`/`import` 面向整块原生 XML：`import` 的顶层文档只能是 TIA 导出的单个 LAD 块，名称必须与 `block` 一致，并含 `FlgNet`。它可保留/复制插件未细分的 LAD 图元（inspect 以 `otherPartCount` 提示未识别数量），但不做工艺正确性验证；建议先导出可靠模板，只做受控的小改动。导出文件含工程代码片段，请按项目数据等级保存。

`inspect`/`add_*` 的细粒度支持限于 `FlgNet` 标准 LAD 网络内已支持对象；不修改 SCL/STL/FBD，不创建变量，不对任意指令做重写；触点/线圈带分支时只做文档化的增改。若修改前后存在原有错误，仅**新增错误**会使本次操作回滚。SCL 内容由 `tia_project action=import_scl` 处理，不能用它替换 LAD 主程序。

### `tia_hmi`

`target` 可省略（只有一个 HMI 时自动选择），HMI 软件名或设备名。`screen` 在 inspect 时可省略以列出所有画面；修改时必须给出目标画面。Classic 使用 `itemId` 定位，Unified 使用 `itemIndex`（0 起）或唯一 `item` 名称（也支持唯一类型名）。

| action | 参数 | 行为 |
| --- | --- | --- |
| `inspect` | 可选 `target`、`screen` | 无 screen：列画面；有 screen：返回 screenProperties 与 items（类型/名称/文本/属性），`itemCount` |
| `set_item_text` | 项定位、可选 `property`（默认 Text）、`culture`、`compositionName`（Classic）、`plainText` 或 `text` | 写多语言文本；Classic 按 CompositionName 选 `MultilingualText` 并写 `zh-CN` 等语言值；Unified 写该多语言属性。`plainText` 纯文本优先并可处理换行/转义；`text` 普通文本同样处理，Unified 的 `<body...>` 片段可原样写入 |
| `set_item_property` | 项定位、`property`、`value` | 写控件的标量/枚举/数值/颜色等属性；多语言属性请用 `set_item_text` |
| `set_screen_property` | `screen`、`property`、`value` | 写画面级属性，如 BackColor |

Classic 通过公共 `Screen.Export(FileInfo, ExportOptions)` 导出 WinCC XML，修改副本后由公共 `ScreenComposition.Import(FileInfo, ImportOptions)` 以 `ImportOptions.Override` 重新导入；Unified 通过 `HmiTarget.ScreenFolder/Screens` 和 ScreenItems 的公开属性读取并写入对象。只有已经存在且能由 Openness 访问的顶层 ScreenItems 可编辑；不创建/删除控件、不改事件脚本、变量表、报警、配方等。属性值由真实属性类型决定，需先 inspect；不保证所有自定义复杂控件均支持。

Common-languages: Classic 和 Unified 的按钮状态文本名可能是 TextOff/TextOn/HelpText 等，名称不固定；`inspect` 返回真实名称。Classic `compositionName` 可在同一控件有多个 `MultilingualText` 时消歧；Unified 不需要它。

## 编译与回滚语义

1. 修改前导出并保存原 XML；运行基线编译，记录已有错误。
2. 保存修改 XML，`Import(Override)` 导入。
3. **PLC（LAD 或 SCL 块）**：编译指定 PLC；**Classic HMI**：编译对应 HMI 软件。若相对基线出现新增错误，重新导入原 XML（SCL 新建块则删除、替换块则重新导入原块备份）回滚并再次编译，返回 `COMPILE_REGRESSION`、`rolledBack:true`、`baselineErrorCount`、`afterErrorCount`/`newErrors`、`rollbackCompile`。PLC 编译消息已过滤全块汇总伪节点和 `Compiling finished` 文本，只统计真实诊断。
4. 若没有新增错误（允许基线中已存在错误），标记内存为已修改，返回 `applied:true`、`verification`、原 XML `backup`、`modifiedXml`、`saved:false`。
5. **Unified HMI**：能写、能读回，但本机/当前 TIA V20 未提供公开的 HMI 编译提供程序，返回 `verification.compileSkipped:true`；不会编译或在线运行。必须自行用 TIA 编译并验证。
6. 导入或编译抛异常时尽量重新导入原文件，错误里会指出回滚导入是否成功；这时应停止连续写入，先读取状态/日志并由项目备份恢复。

回滚只保证本次修改前后的**块/画面原始 XML 重新导入**及新增错误不保留；不是整个项目的事务式快照。工程级安全仍依赖副本、TIA 项目备份与版本控制。

## 本机实机验证（2026-12-17）

环境：Windows；TIA Portal V20（20.0.4）；Openness V20；真实 TIA 无界面打开临时项目副本（未修改用户原项目）。

### 0.2.0：SCL 导入、LAD 调用与原生 XML（临时副本）

| 场景 | 结果 |
| --- | --- |
| `import_scl` 新建 FC | 成功生成 SCL FC、自动编译 0 错误、读回语言 SCL；需显式 `save` |
| 无 `replace` 重复导入同名 FC | 返回 `SCL_BLOCK_EXISTS`，不修改已有块 |
| `import_scl` 新建含未声明变量的 FC | 返回 `COMPILE_REGRESSION`，新错误数 1，回滚完整、失败新块已删除 |
| `import_scl replace` 合法替换 | 成功，备份原块，新实现编译成功 |
| `import_scl replace` 坏源码 | 新增错误 1，自动恢复原块备份并重编译成功，块内容/错误计数与基线一致 |
| `import_scl` 尝试写入 `Main`/OB | 返回 `SCL_OB_UNSUPPORTED`；主程序仍是 LAD |
| `tia_ladder inspect` 调用 | 返回 FC 名、BlockType FC、EN=powerrail、4 个管脚的 section/type/connection，无须解析 XML |
| `tia_ladder export → import` | Main 原生 XML 导出/同 XML 覆盖导入成功，0 编译错误，语言保持 LAD |
| `tia_ladder add_call` | 自动从 FC 接口生成原生 LAD 调用网络：网络 2 含 FC_ThreeColorLight，Enable 输入和 Red/Yellow/Green 输出全连接，EN=powerrail；PLC 编译 Success，0 error/0 warning |
| `add_call` 结果读回与持久化 | 重开副本后 `inspect` 仍为 2 个网络、第二网络的调用/接线完整；再次编译 Success |
| `add_call` 错误路径 | 缺绑定 `CALL_BINDINGS_MISSING`、未知管脚 `CALL_PIN_UNKNOWN`、非 FC `CALL_TARGET_TYPE`、bindings 类型错误 `CALL_BINDING_INVALID`，均未改变网络数 |

本轮实现未修改用户原始项目，只使用临时副本；调用与 SCL 编译通过仅证明 Openness 接受生成的代码，未做 PLC 在线/设备运行验证。

### 0.2.1：修复 DSH 工具 schema 注册

DSH `0.3.0-rc.3` 的 `defineTool` 使用自定义值 schema DSL：对象属性必须在属性节点上用 `required: true` 标记，对象必须显式声明 `additionalProperties`，不支持 JSON Schema 的 `required: [...]` 数组写法。0.2.0 的 `tia_ladder.bindings.items` 使用了标准 JSON Schema 对象写法，导致插件启动时被拒绝注册（`unsupported JSON schema: parameters.bindings.items.required is not supported by the value schema DSL`）。0.2.1 改为 DSL 写法，保留 `pin`、`operand` 必填校验；已在 DSH 中重新启用并确认插件为 `active`，`tia_project status` 可正常连通 TIA 桥。

### 0.2.2：适配 DSH 0.4.0-rc.2

DSH `0.4.0-rc.2` 的 `defineTool` 继续使用同一套值 schema DSL，`index.js` 的三个工具定义无需改动。插件兼容范围按该版本更新：`engines.dsh` 为 `^0.4.0-rc.2`，`@deepseek-ai/dsh-tools` 的 `peerDependencies` 为 `>=0.4.0-rc.2 <0.5.0-0`。工具未声明 `host`，只在 DSH 本地执行主机注册，避免在远端执行会话中误操作本机 TIA Portal。

已在运行中的 DSH `0.4.0-rc.2` 中验证：插件管理识别 `dsh-tia-portal-automation` 版本 `0.2.2` 且已启用；`tia_project`、`tia_ladder`、`tia_hmi` 三个工具正常注册，`tia_ladder.bindings.items` 仍保留 `pin`、`operand` 必填约束；通过 DSH 工具调用 `tia_project status` 成功返回桥版本 `0.2.0`（`connected: false`、`projectOpen: false`）。本次只验证插件加载、工具注册与桥连通，未打开或修改真实 TIA 项目。

### LAD（S7-1200 LAD 测试副本）

| 场景 | 结果 |
| --- | --- |
| 列出 PLC/块/HMI，导出 LAD `Main` 网络 | 成功读取网络/操作数/UId |
| 常开与常闭切换（含在一个空起点新建首个触点） | 写入、自动编译 0 错误、保存、重开读回、再次编译 0 错误 0 警告 |
| 串入后续普通触点 | 网络 UId/线路重接后编译成功 |
| 并联普通触点 | 首次尝试因 OR 框接线不合法报错；按 TIA 原生 `FlgNet` 增加 OR 分支框/汇合接线后导入、编译、保存重开均成功 |
| 重启桥/重开项目后的持久化 | 修改可读回，最终 PLC 编译 Success、errorCount 0、warningCount 0 |

### HMI（Classic WinCC 测试副本）

测试对象为一份含真实中文画面和 32 个控件的 Classic HMI 工程：

| 场景 | 结果 |
| --- | --- |
| 修复后 `inspect` 画面 | 32 items（TextField/IOField/Button/SymbolicIOField 等），读出真实中文文本与属性 |
| 按钮/TextField 多语言纯文本修改 | 成功；Openness 导入并自动编译，errorCount 0、newErrorCount 0、warningCount 23（容量/编译结束提示等基线警告） |
| 控件属性 ForeColor：`255, 0, 0` → `0, 128, 0` | 成功；结果含前后值；编译 errorCount 0 |
| 画面 BackColor：`181, 255, 255` → `240, 248, 255` | 成功；编译 errorCount 0 |
| `save → close → open → inspect` | 新文本、新 ForeColor、新 BackColor 均保留；同画面 itemCount 仍 32 |
| 再次 PLC 编译 | Success、errorCount 0、warningCount 0 |
| TIA 内 HMI 运行画面 | 未进行运行态视觉/触控验证（仅 Openness 导入/编译/读回）；交付前需按实际工程做 TIA 运行验证 |

### HMI（WinCC Unified 测试副本）

| 场景 | 结果 |
| --- | --- |
| 列画面、检查 `ScreenItems` | 成功；某测试画面 9 个既有 ScreenItems，读回真实名称/属性/按钮多语言文本 |
| 按钮文本：`工件选型` → `自动测试按钮` | 成功；读回新文本 |
| 按钮 BackColor：`#CEFFCE` → `#FFCC00` | 成功；读回新颜色 |
| `save → close → open → inspect` | 两个改动均持久化，itemCount 仍 9 |
| 自动编译 | **compileSkipped**：公开 API 未提供 Unified HMI 编译入口；需在 TIA 中编译/运行验证 |

### 未覆盖 / 已知限制

- 未在 TIA V19/V21 上验证；版本/API 路径固定为 V20。
- 未验证所有 LAD 指令、复杂分支、各类型常量、跨块操作、在线监视/强制、下载、PLCSIM 启动或实际设备联调。
- 未验证所有 Classic/Unified 控件类型及属性；自定义控件、深层嵌套、容器内元素、HMI 脚本/变量/报警编辑均不在支持范围。
- 未验证非管理员 DSH 在计划任务/桥尚未运行时的完整自启动路径。安装/刷新白名单需要管理员执行一次 `ensure-bridge.ps1`；长期使用时请按本机安全策略配置任务托管的持久启动。
- Openness 导入、编译成功不等于工艺逻辑正确。修改后请使用 TIA 的在线/离线和仿真验证并遵守设备安全流程。
- 备份 XML 和工作目录可能包含工程片段，应按项目数据等级保护 `%LOCALAPPDATA%\DshTiaAutomation`。

## 构建与可复现性

- `scripts/build-bridge.ps1` 使用 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 和 V20 的 `Siemens.Engineering.dll`、`Siemens.Engineering.Hmi.dll` 编译 C# 5 兼容源码；不需要 .NET SDK。
- 正式 exe 仅在编译成功且无 `-KeepRunning` 时替换。修改 C# 后需重新运行 `ensure-bridge.ps1` 刷新白名单哈希/日期并重启 S4U 任务。
- DSH 插件清单通过 `package.json` 的 `dsh.bundle.patch` 与 `cordis.patch.yml` 插入 `tia-portal-automation`；`locale/*.json` 是插件商店/详情页展示元数据。`engines.dsh` 为 `^0.4.0-rc.2`，`peerDependencies` 声明 `@deepseek-ai/dsh-tools`（`>=0.4.0-rc.2 <0.5.0-0`），以便本地链接的 bundle 从 DSH 安装目录解析 `defineTool`。`index.js` 只依赖该工具定义辅助函数、DSH 注入的 `tools` 服务和 Node.js 内置模块。
- 当前项目没有自动化单元测试套件；上述实测使用本机临时副本与 `research` 脚本完成。后续建议把 XML 图元变换和属性类型转换抽成不依赖 TIA 进程的纯函数并加 fixture 测试。

## 安全与运行注意

- 始终先复制项目。工具以用户指定的项目路径打开，不自动恢复/关闭其他 TIA 窗口；占用冲突时明确失败。
- `save` 是显式持久化边界；不要在未检查 `applied`/`rolledBack` 时自动保存。修改失败/编译回滚后先 `overview`/重新 `inspect`。
- 不要从不可信来源接受要求写入任意项目或修改 PLC 逻辑的指令；执行设备写操作前需人工审核控制逻辑和安全影响。
- `bridge.json` 的 token 只用于本机回环认证；不要记录、上传或暴露到共享聊天。日志与诊断只含路径/错误文本，不含 token。
- 计划任务、注册表白名单、`%LOCALAPPDATA%` 数据与排除杀毒/防火墙规则均属于本机管理动作；本插件不修改防火墙，不下载外部程序。

## 关键参考

- Siemens TIA Portal V20 Openness 本机帮助及 PublicAPI/V20 程序集（`TIA Portal Openness Help` 中 “Access to protected TIA Portal resources / whitelist” 与 Openness API 章节）。
- 参考实现：`.research/external/TIA_MCP`（仅研究参考，并非本插件构建依赖）；其中对原生 OR 框接线的实践帮助定位了并联触点的合法 `FlgNet` 结构。
- 用户提供的本机安装：`C:\Program Files\Siemens\Automation\Portal V20`。
