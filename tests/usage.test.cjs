'use strict';

const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn, spawnSync } = require('node:child_process');
const { once } = require('node:events');
const readline = require('node:readline');

const plugin = path.join(__dirname, '..', 'plugin');
function fixture(t, beforeCleanup) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hakimi-usage-'));
  t.after(async () => {
    if (beforeCleanup) await beforeCleanup();
    fs.rmSync(dir, { recursive: true, force: true });
  });
  return { ...process.env, HOME: dir, USERPROFILE: dir, LOCALAPPDATA: path.join(dir, 'local'),
    AG_DIR: path.join(dir, 'custom-desktop'), AG_CLI_DIR: path.join(dir, 'custom-cli') };
}

function write(file, data) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, data);
}
function run(env, args, input = '') {
  const proc = spawnSync(process.execPath, args, { env, cwd: plugin, input, encoding: 'utf8' });
  assert.equal(proc.status, 0, proc.stderr || proc.error?.message);
  return proc.stdout;
}
function usage(env, days) { return JSON.parse(run(env, ['snapshot.cjs', String(days)])); }
function at(daysAgo, seconds) {
  const now = new Date();
  return new Date(now.getFullYear(), now.getMonth(), now.getDate() - daysAgo, 0, 0, seconds).toISOString();
}
function day(iso) {
  const d = new Date(iso);
  return [d.getFullYear(), String(d.getMonth() + 1).padStart(2, '0'), String(d.getDate()).padStart(2, '0')].join('-');
}

test('failed and retried calls retain known consumption but failed output cannot distort speed', t => {
  const env = fixture(t);
  const normal = { created_at: at(0, 1), chatModel: { model: 'Model Alpha', usage: { inputTokens: 100, outputTokens: 90, cacheReadTokens: 20 },
    timeToFirstToken: '1s', streamingDuration: '2s' } };
  const retry = { created_at: at(0, 2), chatModel: { model: 'Model Alpha',
    usage: { inputTokens: 99999, outputTokens: 99999, cacheReadTokens: 99999 },
    retryInfos: [{ usage: { responseId: 'retry', inputTokens: 200, outputTokens: 30 } }],
    timeToFirstToken: '0.5s', streamingDuration: '1s' } };
  const failed = { created_at: at(0, 3), chatModel: { model: 'Model Alpha', error: 'UNAVAILABLE',
    usage: { inputTokens: 10, outputTokens: 600 }, timeToFirstToken: '1s', streamingDuration: '1s' } };
  const unmeteredError = { created_at: at(0, 4), chatModel: { model: 'Model Alpha', error: 'quota exhausted' } };
  write(path.join(env.AG_DIR, 'brain', 's', 'logs', 'transcript.jsonl'),
    [normal, retry, retry, failed, unmeteredError].map(v => JSON.stringify(v)).join('\n'));
  const data = usage(env, 7);
  assert.equal(data.totals.input, 310);
  assert.equal(data.totals.cache, 20);
  assert.equal(data.totals.known.cache, 1);
  assert.equal(data.totals.output, 720);
  assert.equal(data.totals.calls, 3);
  assert.equal(data.speedGroups.length, 1);
  assert.equal(data.speedGroups[0].count, 2);
  assert.equal(data.speedGroups[0].medianTps, 25);
  assert.equal(data.speedGroups[0].medianTtft, 0.75);
  assert.equal(data.speedGroups[0].medianDuration, 2.25);
  assert.match(data.desktopCache.label, /额度耗尽/);
});

test('legacy source floors and unallocated daily floor are not summed twice; all history stays bounded', t => {
  const env = fixture(t);
  const date = day(at(0, 1)), oldDate = day(at(560, 0));
  const row = { created_at: at(0, 1), input_tokens: 6, output_tokens: 4 };
  write(path.join(env.AG_DIR, 'brain', 'one', 'transcript.jsonl'), JSON.stringify(row));
  write(path.join(env.AG_DIR, 'token_usage_archive_v2.json'), JSON.stringify({
    dailyMapBySource: { desktop: { [date]: { total: 50, steps: 3 } }, cli: { [date]: { input: 5, output: 5, total: 10, steps: 1 } } }
  }));
  write(path.join(env.AG_DIR, 'token_usage_archive_v1.bak.json'), JSON.stringify({ dailyMap: {
    [date]: { total: 100, input: 70, output: 30, steps: 8 },
    [oldDate]: { total: 1234 }
  } }));
  const today = usage(env, 1);
  assert.equal(today.totals.total, 100);
  assert.equal(today.sources.desktop.total, 50);
  assert.equal(today.sources.desktop.input, 6);
  assert.equal(today.sources.desktop.partial.input, true);
  assert.equal(today.sources.cli.total, 10);
  assert.equal(today.sources.legacy.total, 40);
  assert.equal(today.totals.calls, 8);
  assert.equal(today.totals.output, 30);
  const all = usage(env, 0);
  assert.equal(all.daily.length, 365);
  assert.equal(all.totals.total, 1334);
  assert.equal(all.totals.unknownCalls, true);
  assert.equal(all.sources.legacy.total, 1274);
});

test('all eight error categories work without token metadata, without leaking the source error', t => {
  const env = fixture(t);
  const file = path.join(env.AG_DIR, 'brain', 's', 'transcript.jsonl');
  const cases = [
    ['maximum context length', '上下文超限'], ['quota exceeded', '额度耗尽'],
    ['429 too many requests', '触发限流'], ['AbortError', '调用已取消'],
    ['UNAUTHENTICATED', '认证或权限异常'], ['server overloaded', '服务暂不可用'],
    ['context deadline exceeded', '网络错误'], ['opaque problem', '原因未知']
  ];
  for (const [error, category] of cases) {
    write(file, JSON.stringify({ created_at: at(0, 1), callId: 'shared',
      chatModel: { model: 'Test', error: error + ' do-not-repeat-private-diagnostic' } }));
    const report = usage(env, 1);
    assert.ok(report.desktopCache.label.includes(category), report.desktopCache.label);
    assert.equal(report.totals.total, 0);
    assert.equal(report.totals.calls, 0);
    assert.doesNotMatch(JSON.stringify(report), /do-not-repeat/);
  }
  fs.appendFileSync(file, '\n' + JSON.stringify({ created_at: at(0, 2), callId: 'shared', input_tokens: 8 }));
  assert.equal(usage(env, 1).totals.total, 8);
});

test('unchanged positive and empty transcripts are cached across fresh processes and periods', t => {
  const env = fixture(t);
  const file = path.join(env.AG_DIR, 'brain', 'private-session-name', 'transcript.jsonl');
  const row = { created_at: at(0, 1), input_tokens: 9, callId: 'private-call-identifier', text: 'private-prompt' };
  write(file, JSON.stringify(row));
  write(path.join(env.AG_CLI_DIR, 'brain', 'two', 'transcript.jsonl'), '{"text":"ignored"}');
  assert.equal(usage(env, 1).totals.total, 9);
  const cached = run(env, ['-e', [
    "require('node:fs').createReadStream = () => { throw Error('opened a transcript') }",
    "require('./data.cjs').readUsage({days:30}).then(s=>console.log(JSON.stringify(s)))"
  ].join(';')]);
  assert.equal(JSON.parse(cached).totals.total, 9);
  assert.equal(JSON.parse(cached).skipped.unreadable, 0);
  const indexDir = path.join(env.LOCALAPPDATA, 'HakimiDesktop', 'UsageIndex-v1');
  for (const name of fs.readdirSync(indexDir)) assert.doesNotMatch(fs.readFileSync(path.join(indexDir, name), 'utf8'), /private-|transcript\.jsonl/);
  fs.appendFileSync(file, '\n' + JSON.stringify({ created_at: at(0, 2), output_tokens: 8 }));
  assert.equal(usage(env, 7).totals.total, 17);
});

test('CLI retains the final report in a ten-second burst, even when an older producer finishes last',
  { skip: process.platform !== 'win32' }, t => {
    const env = fixture(t);
    const slot = Math.floor(Date.now() / 10000) * 10000 - 10000;
    const clock = path.join(env.HOME, 'clock.cjs');
    write(clock, 'Date.now = () => Number(process.env.HAKIMI_FIXTURE_TIME);');
    for (const [delta, value] of [[100, 12], [500, 60], [300, 21]]) {
      run({ ...env, HAKIMI_FIXTURE_TIME: String(slot + delta) }, ['--require', clock, 'cli-status.cjs'],
        JSON.stringify({ product: 'antigravity', conversation_id: 'example',
        context_window: { current_usage: {}, used_percentage: value, context_window_size: 1000 } }));
    }
    assert.equal(JSON.parse(run(env, ['snapshot.cjs', '--cli-status'])).usedPercent, 60);
  });

test('the panel change probe invalidates cached history after a source change', { timeout: 12000 }, async t => {
  let proc, lines;
  const env = fixture(t, async () => {
    if (lines) lines.close();
    if (proc && proc.exitCode === null && !proc.signalCode) {
      const exit = once(proc, 'exit'); proc.kill(); await exit;
    }
  });
  const file = path.join(env.AG_DIR, 'brain', 'sample', 'transcript.jsonl');
  write(file, JSON.stringify({ created_at: at(0, 1), input_tokens: 4 }));
  proc = spawn(process.execPath, ['server.cjs'], { cwd: plugin, env, stdio: ['pipe', 'pipe', 'pipe'] });
  lines = readline.createInterface({ input: proc.stdout });
  let id = 0;
  async function rpc(method, params) {
    const result = once(lines, 'line');
    proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: ++id, method, params }) + '\n');
    const msg = JSON.parse((await result)[0]);
    assert.ok(!msg.error, msg.error?.message);
    return msg.result;
  }
  const call = name => rpc('tools/call', { name, arguments: {} });
  await rpc('initialize', { protocolVersion: '2025-11-25', capabilities: { extensions: {
    'io.modelcontextprotocol/ui': { mimeTypes: ['text/html;profile=mcp-app'] },
    'com.google.antigravity/ui': { entrypoints: ['aux_pane'] }
  } } });
  const before = (await call('read_usage'))._meta['hakimi-usage/snapshot'];
  assert.equal(before.totals.total, 4);
  fs.appendFileSync(file, '\n' + JSON.stringify({ created_at: at(0, 2), output_tokens: 7 }));
  let changed;
  for (let i = 0; i < 30; i++) {
    changed = (await call('history_revision'))._meta['hakimi-usage/revision'];
    if (changed !== before.historyRevision) break;
    await new Promise(done => setTimeout(done, 100));
  }
  assert.notEqual(changed, before.historyRevision);
  assert.equal((await call('read_usage'))._meta['hakimi-usage/snapshot'].totals.total, 11);
});
