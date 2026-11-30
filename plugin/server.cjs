'use strict';

const fs = require('node:fs/promises');
const path = require('node:path');
const readline = require('node:readline');
const { readUsage, maxDays, historyRoots, invalidateHistory } = require('./data.cjs');
const { watch } = require('node:fs');
const { randomUUID } = require('node:crypto');
const { readCliStatus } = require('./cli-status.cjs');
const manifest = require('./plugin.json');

const mimeType = 'text/html;profile=mcp-app';
const resource = { uri: 'ui://hakimi-usage/dashboard.html', name: '哈基米用量面板', mimeType };
const versions = ['2025-11-25', '2025-06-18', '2025-03-26', '2024-11-05'];
const inputSchema = {
  type: 'object',
  properties: { days: { type: 'integer', minimum: 0, maximum: maxDays, default: 7, description: '包含今天的本地日历天数，0 为全部已知历史' } },
  additionalProperties: false
};
const annotations = { readOnlyHint: true, destructiveHint: false, openWorldHint: false };
const showTool = {
  name: 'show_usage', title: '哈基米用量面板',
  description: '打开本地用量面板。',
  inputSchema: { type: 'object', properties: {}, additionalProperties: false },
  annotations,
  _meta: {
    ui: { resourceUri: resource.uri, visibility: ['app'] },
    'com.google.antigravity/ui': { entrypoints: [{ type: 'aux_pane', title: '哈基米用量面板' }] }
  }
};
const readTool = {
  name: 'read_usage', title: '读取本地用量', description: '按面板中选择的时段读取统计。',
  inputSchema, annotations, _meta: { ui: { visibility: ['app'] } }
};
const cliTool = {
  name: 'read_cli_status', title: '读取 CLI 状态', description: '读取仍有效的本地 CLI 状态栏上报。',
  inputSchema: showTool.inputSchema, annotations, _meta: { ui: { visibility: ['app'] } }
};
const revisionTool = { ...cliTool, name: 'history_revision', title: '检查用量变化', description: '查询本地用量归档的变更标记。' };
const watchEpoch = randomUUID();
const watchers = new Map();
let revision = 0, watchExpiry;
function changed() { revision++; invalidateHistory(); }

function historyRevision() {
  const roots = historyRoots();
  const specs = [[roots.desktop, false], [path.join(roots.desktop, 'brain'), true], [path.join(roots.cli, 'brain'), true]];
  for (const [dir, recursive] of specs) {
    if (watchers.has(dir)) continue;
    try {
      const watcher = watch(dir, { recursive, persistent: false }, (event, name) => {
        const file = name ? String(name) : '';
        const matches = recursive ? path.basename(file).toLowerCase() === 'transcript.jsonl' ||
          (event === 'rename' && file && path.dirname(file) === '.') :
          /^token_usage_archive_v[12](?:\.bak)?\.json$/i.test(file);
        if (!name || matches) changed();
      });
      watchers.set(dir, watcher);
      watcher.on('error', () => { watcher.close(); watchers.delete(dir); changed(); });
      changed(); // A missing source appeared, or monitoring resumed.
    } catch { /* A future visible poll retries absent/unavailable sources. */ }
  }
  clearTimeout(watchExpiry);
  watchExpiry = setTimeout(() => {
    for (const watcher of watchers.values()) watcher.close();
    watchers.clear();
    changed();
  }, 45000);
  watchExpiry.unref();
  return watchEpoch + ':' + revision;
}
let panelSupported = false;
let initialized = false;

function rpcError(code, message) {
  return Object.assign(new Error(message), { rpcCode: code });
}

async function handle(method, params) {
  switch (method) {
    case 'initialize': {
      if (initialized) throw rpcError(-32600, '连接已初始化');
      if (typeof params.protocolVersion !== 'string') throw rpcError(-32602, '缺少 MCP 协议版本');
      const extensions = params.capabilities?.extensions || {};
      const mimeTypes = extensions['io.modelcontextprotocol/ui']?.mimeTypes;
      const entrypoints = extensions['com.google.antigravity/ui']?.entrypoints;
      panelSupported = Array.isArray(mimeTypes) && mimeTypes.includes(mimeType)
        && Array.isArray(entrypoints) && entrypoints.includes('aux_pane');
      initialized = true;
      return {
        protocolVersion: versions.includes(params.protocolVersion) ? params.protocolVersion : versions[0],
        capabilities: { tools: {}, resources: {} },
        serverInfo: { name: manifest.name, version: manifest.version }
      };
    }
    case 'ping': return {};
    case 'tools/list': return { tools: panelSupported ? [showTool, readTool, cliTool, revisionTool] : [] };
    case 'resources/list': return { resources: panelSupported ? [resource] : [] };
    case 'resources/templates/list': return { resourceTemplates: [] };
    case 'resources/read': {
      if (!panelSupported || params.uri !== resource.uri) throw rpcError(-32002, '找不到该资源');
      const html = await fs.readFile(path.join(__dirname, 'dashboard.html'), 'utf8');
      return { contents: [{ uri: resource.uri, mimeType, text: html }] };
    }
    case 'tools/call': {
      if (!panelSupported) throw rpcError(-32602, '此工具需要 Antigravity 侧面板');
      if (params.name === showTool.name) {
        return { content: [{ type: 'text', text: '请在侧面板内选择“读取本地用量”。' }] };
      }
      if (params.name === revisionTool.name) {
        return { content: [{ type: 'text', text: '已检查本地用量归档。' }], _meta: { 'hakimi-usage/revision': historyRevision() } };
      }
      if (params.name === cliTool.name) {
        const args = params.arguments;
        if (args !== undefined && (!args || typeof args !== 'object' || Array.isArray(args) || Object.keys(args).length)) {
          throw rpcError(-32602, 'CLI 状态工具不接受参数');
        }
        return { content: [{ type: 'text', text: '已读取本地 CLI 状态。' }], _meta: { 'hakimi-usage/cli-status': readCliStatus() } };
      }
      if (params.name !== readTool.name) throw rpcError(-32602, '未知工具');
      const args = params.arguments === undefined ? {} : params.arguments;
      if (!args || typeof args !== 'object' || Array.isArray(args) || Object.keys(args).some(key => key !== 'days')) {
        throw rpcError(-32602, '只支持 days 参数');
      }
      const days = args.days === undefined ? 7 : args.days;
      if (!Number.isInteger(days) || days < 0 || days > maxDays) throw rpcError(-32602, 'days 须为 0 至 ' + maxDays + ' 的整数');
      try {
        const before = historyRevision();
        const snapshot = await readUsage({ days });
        snapshot.historyRevision = before;
        return { content: [{ type: 'text', text: '本地统计已就绪。' }], _meta: { 'hakimi-usage/snapshot': snapshot } };
      } catch {
        return { content: [{ type: 'text', text: '读取本地用量记录失败，请检查目录读取权限后刷新。' }], isError: true };
      }
    }
    default: throw rpcError(-32601, '不支持该方法');
  }
}

function send(id, response) {
  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, ...response }) + '\n');
}

const input = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
input.on('line', async line => {
  let message;
  try {
    message = JSON.parse(line);
  } catch {
    send(null, { error: { code: -32700, message: '无效的 JSON' } });
    return;
  }
  if (message?.jsonrpc !== '2.0' || typeof message.method !== 'string') {
    send(null, { error: { code: -32600, message: '无效的 JSON-RPC 请求' } });
    return;
  }
  if (message.id === undefined) return;
  try {
    const result = await handle(message.method, message.params ?? {});
    send(message.id, { result });
  } catch (error) {
    send(message.id, { error: { code: error.rpcCode ?? -32603, message: error.rpcCode ? error.message : '服务暂时不可用' } });
  }
});
