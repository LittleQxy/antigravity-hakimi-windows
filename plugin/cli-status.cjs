'use strict';

const fs = require('node:fs');
const path = require('node:path');
const { createHash, randomUUID } = require('node:crypto');

const ttlMs = 5 * 60 * 1000;
const intervalMs = 10000;
const filePattern = /^(\d{13})-([a-f0-9]{32})\.json(?:\.[a-f0-9-]+\.tmp)?$/;
const safeId = /^[A-Za-z0-9][A-Za-z0-9_.:-]{0,95}$/;

function cacheDir() {
  if (process.platform !== 'win32' || !process.env.LOCALAPPDATA) return null;
  return path.join(process.env.LOCALAPPDATA, 'HakimiDesktop', 'CliStatus');
}

function numeric(value, max = Number.MAX_SAFE_INTEGER) {
  return Number.isFinite(value) && value >= 0 && value <= max ? value : null;
}

function limitedId(value) {
  return typeof value === 'string' && safeId.test(value) ? value : null;
}

function resetTime(bucket, at) {
  if (typeof bucket.reset_time === 'string' && /^\d{4}-\d\d-\d\dT/.test(bucket.reset_time)) {
    const parsed = Date.parse(bucket.reset_time);
    if (Number.isFinite(parsed)) return new Date(parsed).toISOString();
  }
  const wait = numeric(bucket.reset_in_seconds, 365 * 24 * 3600);
  return wait === null ? null : new Date(at + wait * 1000).toISOString();
}

function collect(input, at) {
  const context = input.context_window || {};
  const measured = context.current_usage != null;
  const size = numeric(context.context_window_size);
  const modelId = input.model?.id;
  const quotas = [];
  for (const [key, info] of Object.entries(input.quota || {})) {
    if (quotas.length >= 64) break;
    if (!limitedId(key) || !info || typeof info !== 'object') continue;
    quotas.push({
      bucket: key, remainingFraction: numeric(info.remaining_fraction, 1),
      remainingAmount: numeric(info.remaining_amount), resetAt: resetTime(info, at),
      disabled: typeof info.disabled === 'boolean' ? info.disabled : null
    });
  }
  return {
    updatedAt: new Date(at).toISOString(), expiresAt: new Date(at + ttlMs).toISOString(),
    model: typeof modelId === 'string' && /^[A-Za-z0-9][A-Za-z0-9_.() -]{0,95}$/.test(modelId) ? modelId : null,
    effort: limitedId(input.model?.effort),
    windowSize: size > 0 ? size : null,
    usedPercent: measured ? numeric(context.used_percentage, 100) : null,
    remainingPercent: measured ? numeric(context.remaining_percentage, 100) : null,
    quota: quotas
  };
}

function recentFiles(dir, at, pruneSession = null) {
  const entries = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const match = filePattern.exec(entry.name);
    if (!entry.isFile() || !match) continue;
    const slot = Number(match[1]);
    if (slot + intervalMs + ttlMs <= at || (match[2] === pruneSession && slot + intervalMs < at)) {
      if (pruneSession) {
        try { fs.unlinkSync(path.join(dir, entry.name)); } catch { /* Another CLI may have pruned it. */ }
      }
    } else if (slot <= at && entry.name.endsWith('.json')) {
      entries.push(entry.name);
    }
  }
  return entries;
}

function persist(dir, session, snapshot, at) {
  fs.mkdirSync(dir, { recursive: true, mode: 0o700 });
  const key = createHash('sha256').update(session).digest('hex').slice(0, 32);
  // An older callback finishing late cannot replace a newer report. Legacy 10-second
  // bucket filenames remain readable until they expire.
  const target = path.join(dir, at + '-' + key + '.json');
  const tmp = target + '.' + randomUUID() + '.tmp';
  try {
    fs.writeFileSync(tmp, JSON.stringify(snapshot), { flag: 'wx', mode: 0o600 });
    // Publish complete files only. Independent conversations use independent targets.
    fs.renameSync(tmp, target);
  } finally {
    try { fs.unlinkSync(tmp); } catch { /* Normal after a successful rename. */ }
  }
  recentFiles(dir, at, key);
}

function readCliStatus() {
  const dir = cacheDir();
  if (!dir) return null;
  const at = Date.now();
  let files;
  try { files = recentFiles(dir, at).sort().reverse(); } catch { return null; }
  let latest = null, latestMs = 0;
  for (const name of files) {
    const slot = Number(name.slice(0, 13));
    if (slot + intervalMs <= latestMs) break;
    try {
      const file = path.join(dir, name);
      if (fs.statSync(file).size > 32768) continue;
      const value = JSON.parse(fs.readFileSync(file, 'utf8'));
      const ms = Date.parse(value.updatedAt);
      if (!Number.isFinite(ms) || ms < slot || ms >= slot + intervalMs ||
          ms > at || ms + ttlMs <= at || ms <= latestMs || !Array.isArray(value.quota)) continue;
      // Reapply the allowlist when reading so even a malformed cache cannot expose extra fields.
      const quota = Object.create(null);
      for (const row of value.quota.slice(0, 64)) {
        if (row && limitedId(row.bucket)) quota[row.bucket] = {
          remaining_fraction: row.remainingFraction, remaining_amount: row.remainingAmount,
          reset_time: row.resetAt, disabled: row.disabled
        };
      }
      latest = collect({
        model: { id: value.model, effort: value.effort },
        context_window: { current_usage: {}, used_percentage: value.usedPercent,
          remaining_percentage: value.remainingPercent, context_window_size: value.windowSize },
        quota
      }, ms);
      latestMs = ms;
    } catch { /* Skip incomplete, expired or concurrently pruned files. */ }
  }
  return latest;
}

async function statusLine() {
  if (process.argv[2] === '--print-settings') {
    if (process.platform !== 'win32' || !path.win32.isAbsolute(process.execPath) || /[%!"\r\n]/.test(process.execPath)) {
      process.stderr.write('请在 Windows 上使用安装于常规路径的 node.exe 生成状态栏配置。\n');
      process.exitCode = 1;
      return;
    }
    // A leading cmd built-in preserves both quoted paths in the CLI's cmd /c invocation.
    // Pin this Node executable so cmd never searches an active project's working directory.
    const node = '"' + process.execPath + '"';
    const command = 'if exist ' + node + ' ' + node + ' "%LOCALAPPDATA%\\Programs\\HakimiDesktop\\plugin\\cli-status.cjs"';
    console.log(JSON.stringify({ statusLine: { type: 'command', command, enabled: true, stack_with_default: true } }, null, 2));
    return;
  }
  const dir = cacheDir();
  if (!dir) return;
  let length = 0;
  const chunks = [];
  for await (const chunk of process.stdin) {
    length += chunk.length;
    if (length > 256 * 1024) return;
    chunks.push(chunk);
  }
  const payload = JSON.parse(Buffer.concat(chunks, length).toString('utf8'));
  if (payload?.product !== 'antigravity' || typeof payload.conversation_id !== 'string' || !payload.conversation_id) return;
  const at = Date.now();
  const snapshot = collect(payload, at);
  persist(dir, payload.conversation_id, snapshot, at);
  process.stdout.write('Hakimi CLI · 上下文 ' + (snapshot.usedPercent === null ? '未知' : snapshot.usedPercent + '%') + '\n');
}

if (require.main === module) statusLine().catch(() => {
  process.stdout.write('Hakimi CLI · 状态暂不可用\n');
});
module.exports = { readCliStatus };
