import { defineTool } from '@deepseek-ai/dsh-tools';
import { createBridgeClient } from './lib/bridge-client.js';

export const name = 'tia-portal-automation';
export const inject = ['tools'];

const jsonOutput = {
  schema: { type: 'json' },
  render(_args, value) {
    return [{ type: 'text', text: JSON.stringify(value, null, 2) }];
  },
};

function requireString(args, key) {
  if (typeof args[key] !== 'string' || args[key].trim() === '') throw new Error(`${key} is required.`);
  return args[key].trim();
}

function ladderPayload(args) {
  const payload = { action: 'ladder', op: args.action, block: requireString(args, 'block') };
  if (typeof args.plc === 'string' && args.plc.trim()) payload.plc = args.plc.trim();
  for (const key of ['uid', 'old', 'new', 'value', 'constantType', 'operand', 'scope']) {
    if (args[key] !== undefined) payload[key] = args[key];
  }
  if (args.network !== undefined) payload.network = args.network;
  if (args.negated !== undefined) payload.negated = args.negated;
  return payload;
}

function hmiPayload(args) {
  const payload = { action: 'hmi', op: args.action };
  for (const key of ['target', 'screen', 'item', 'itemId', 'compositionName', 'property', 'culture', 'text', 'plainText', 'value']) {
    if (args[key] !== undefined) payload[key] = args[key];
  }
  if (args.itemIndex !== undefined) payload.itemIndex = args.itemIndex;
  return payload;
}

export function apply(ctx, config = {}) {
  const client = createBridgeClient({
    port: config.port ?? 47625,
    dataDir: config.dataDir ?? '',
  });

  ctx.tools.register(defineTool({
    name: 'tia_project',
    description: '操作本机 Siemens TIA Portal V20 项目，通过官方 Openness API 读写。本工具按需启动仅监听 127.0.0.1 的本地桥。action=status 查看连接/项目状态；open 用 path 打开工程并返回 PLC、LAD/数据块清单与 HMI 画面清单（首次连接可能需要数十秒）；overview 重新读取当前工程概览；compile 编译指定 PLC（可传 plc，可省略），返回错误/警告；save 将当前修改保存到磁盘；close 关闭工程（默认 save=false 丢弃未保存修改，save=true 先保存）。请只在项目副本上练习：打开时 TIA 无界面运行并占用该副本。修改流程是 open → 读取 → 修改 → save。',
    parameters: {
      action: {
        type: 'string',
        enum: ['status', 'open', 'overview', 'compile', 'save', 'close'],
        required: true,
        description: '要执行的项目操作。',
      },
      path: {
        type: 'string',
        description: 'open 使用的 .ap20 工程副本的绝对路径；其他操作忽略此字段。',
      },
      plc: {
        type: 'string',
        description: 'compile 使用的 PLC 软件名或设备名；只有一个 PLC 时可省略。',
      },
      save: {
        type: 'boolean',
        description: '仅 close 使用：true=保存后关闭；false 或不填=不保存并关闭。',
      },
    },
    output: jsonOutput,
    timeoutMs: 360000,
    execute: async (args, exec) => {
      const signal = exec?.signal;
      switch (args.action) {
        case 'status':
          return client.call({ action: 'status' }, { timeoutMs: 60000, signal });
        case 'open': {
          const projectPath = requireString(args, 'path');
          return client.call({ action: 'open', path: projectPath }, { timeoutMs: 330000, signal });
        }
        case 'overview':
          return client.call({ action: 'overview' }, { timeoutMs: 120000, signal });
        case 'compile': {
          const payload = { action: 'compile' };
          if (typeof args.plc === 'string' && args.plc.trim()) payload.plc = args.plc.trim();
          return client.call(payload, { timeoutMs: 330000, signal });
        }
        case 'save':
          return client.call({ action: 'save' }, { timeoutMs: 300000, signal });
        case 'close':
          return client.call({ action: 'close', save: args.save === true }, { timeoutMs: 180000, signal });
        default:
          throw new Error(`Unknown tia_project action: ${args.action}`);
      }
    },
  }));

  ctx.tools.register(defineTool({
    name: 'tia_ladder',
    description: '读取或修改当前打开工程中的 LAD 梯形图程序。先用 action=inspect 查看 network（从 1 开始）及该网络内唯一的 uid；uid/index 只在所属网络内有效。支持：set_contact_negated / set_coil_negated（按 uid 设置 negated:true/false，即常开↔常闭）；set_operand（按 old 变量名或 uid 把操作数换成 new，新名须保持原层级/数组维度）；set_constant（按 uid 改常量 value，可同时给 constantType）；add_series_contact（在已有触点 uid 后串入一个普通触点）与 add_parallel_contact（并上一个普通触点），两者需要 operand 和可选 scope=GlobalVariable|LocalVariable、negated。每次修改会自动编译校验，如新增编译错误则重新导入原块回滚；成功后修改仍在内存里，必须调用 tia_project action=save 才落盘。仅支持 LAD 普通触点/线圈和上述操作，不创建空白网络、复杂图元或任意指令。',
    parameters: {
      action: {
        type: 'string',
        enum: ['inspect', 'set_contact_negated', 'set_coil_negated', 'set_operand', 'set_constant', 'add_series_contact', 'add_parallel_contact'],
        required: true,
        description: '梯形图操作；先 inspect 获取网络、uid、操作数与常量信息。',
      },
      plc: { type: 'string', description: 'PLC 软件名或设备名；只有一个 PLC 时可省略。' },
      block: { type: 'string', required: true, description: 'PLC 块名或块组路径（如 Main 或 Group/Main）。' },
      network: { type: 'integer', description: '1 起算的网络号。inspect 时传 N 只返回该网络；修改时用于消除重复 uid 的歧义。' },
      uid: { type: 'string', description: '网络内接触点/线圈/操作数/常量的 UId（来自 inspect）。' },
      negated: { type: 'boolean', description: 'set_*_negated 时 true=常闭/取反，false=常开/不取反；添加触点时默认 false。' },
      old: { type: 'string', description: 'set_operand：旧变量名，或在 access 列表中看到的完整名称。' },
      new: { type: 'string', description: 'set_operand：不含数组下标的同层级新变量名。' },
      value: { type: 'string', description: 'set_constant：新的常量值文本。' },
      constantType: { type: 'string', description: 'set_constant：可选的新常量类型（如 Int、DInt、Real、Bool、Word）。' },
      operand: { type: 'string', description: '添加触点时的新触点变量名；已有数组访问可复用其结构。' },
      scope: { type: 'string', enum: ['GlobalVariable', 'LocalVariable'], description: '添加触点的操作数范围，默认 GlobalVariable。' },
    },
    output: jsonOutput,
    timeoutMs: 360000,
    execute: async (args, exec) => client.call(ladderPayload(args), { timeoutMs: 330000, signal: exec?.signal }),
  }));

  ctx.tools.register(defineTool({
    name: 'tia_hmi',
    description: '读取或修改当前打开工程的 HMI 画面，同时支持 Classic（WinCC Classic）和 HMI Unified。先用 action=inspect（可先省略 screen 列出画面）并确定 target、screen 与真实属性名。Classic 项目用 inspect 返回的 itemId；Unified 用 itemIndex（0 起）或唯一名称 item（也可给唯一类型名）。set_item_text 改多语言文本，可传 plainText=纯文本，或 text=纯文本/（Unified）完整 <body>…</body> 富文本片段；property 默认 Text，可改其他多语言文本属性（如 ToolTipText、TextOff、TextOn），culture 省略则用该文本的第一个现有语言。set_item_property 改标量/枚举/颜色属性（如 BackColor="#RRGGBB"、Visible、Left、Top、Width；多语言文本请用 set_item_text）；set_screen_property 改画面属性。写入后由 Openness 读回，修改暂存内存，需 tia_project action=save 落盘。Classic 写入会立即编译对应 HMI 软件，新增错误时会重新导入原画面回滚并返回 COMPILE_REGRESSION；结果中的 verification 给出本次错误数/基线/警告。Unified 的 HMI 编译接口未公开，结果会标明 compileSkipped，请自行在 TIA 中编译并运行验证。仅支持属性/文本编辑和一层已有 ScreenItems，不创建/删除控件、不编辑脚本或变量。',
    parameters: {
      action: {
        type: 'string',
        enum: ['inspect', 'set_item_text', 'set_item_property', 'set_screen_property'],
        required: true,
        description: 'HMI 操作；先 inspect 读取可编辑项。',
      },
      target: { type: 'string', description: 'HMI 软件名/设备名（见 tia_project overview）；只有一个 HMI 时可省略。' },
      screen: { type: 'string', description: '画面名（顶层）。inspect 时省略则列出全部画面；编辑时必填。' },
      itemIndex: { type: 'integer', description: 'Unified 画面项的 0 起 index（来自 inspect）。' },
      item: { type: 'string', description: 'Unified：画面项的唯一名称，或唯一类型名（如 HmiButton）；也用于按唯一名称解析。' },
      itemId: { type: 'string', description: 'Classic：inspect 返回的 itemId（XML ID，或唯一 ObjectName）。' },
      property: { type: 'string', description: '要写的属性名；set_item_text 默认 Text。只能用 inspect 显示的真实属性名。' },
      culture: { type: 'string', description: '语言文化名，如 zh-CN、en-US；省略时用第一个现有语言。' },
      text: { type: 'string', description: 'set_item_text 的新文本：普通文本会被转成 TIA 所需的富文本；Unified 下若以 <body 开头则按完整富文本片段原样写入。' },
      plainText: { type: 'string', description: 'set_item_text 的纯文本快捷方式，优先于 text；换行会转为 <br/>，特殊字符会转义。' },
      compositionName: { type: 'string', description: 'Classic：多个 MultilingualText 时指定 CompositionName；Unified 不使用。' },
      value: { type: 'string', description: 'set_item_property/set_screen_property 的新标量值：字符串直接写；布尔用 true/false；数字用十进制文本；颜色用 #RRGGBB、#AARRGGBB 或 R,G,B。' },
    },
    output: jsonOutput,
    timeoutMs: 360000,
    execute: async (args, exec) => client.call(hmiPayload(args), { timeoutMs: 330000, signal: exec?.signal }),
  }));
}
