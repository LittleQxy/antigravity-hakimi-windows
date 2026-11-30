'use strict';

const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const { createHash } = require('node:crypto');
const { readCliStatus } = require('./cli-status.cjs');

const maxDays = 365;
const maxSpeedSamples = 200;
const maxLineBytes = 4 * 1024 * 1024;
const fields = ['input', 'output', 'cache'];
const sourceFolders = { desktop: 'antigravity', cli: 'antigravity-cli' };
const fileCache = new Map();
let cached;
let inFlight;

function dateKey(date) {
  const pad = value => String(value).padStart(2, '0');
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

function bucket() {
  return { input: 0, output: 0, cache: 0, total: 0, calls: 0, known: { input: 0, output: 0, cache: 0 } };
}

function addBucket(target, part) {
  for (const key of fields) {
    target[key] += part[key] ?? 0;
    target.known[key] += part.known[key];
  }
  target.total += part.total;
  target.calls += part.calls;
}

function count(value) {
  if (typeof value !== 'number' && !(typeof value === 'string' && /^\d+$/.test(value))) return null;
  const n = Number(value);
  return Number.isSafeInteger(n) && n >= 0 ? n : null;
}

function seconds(value) {
  if (typeof value === 'string' && /^\d+(?:\.\d+)?s?$/.test(value)) value = Number(value.replace(/s$/, ''));
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : null;
}

function textField(...fields) {
  return fields.find(value => typeof value === 'string' && value.trim())?.trim().slice(0, 160) || null;
}

function modelDetails(model, event) {
  const id = textField(model.modelOrAlias?.model, model.modelId, event.modelId, model.model, model.responseModel);
  const label = textField(model.modelDisplayName, event.modelLabel, model.responseModel, model.model, event.model, id);
  const explicit = textField(model.effort, model.thinkingEffort, model.reasoningEffort, event.effort);
  // Only a recognized final effort label may be separated from a model name.
  const suffix = label?.match(/(?:\s*[(（]|\s+)(extra[ -]high|xhigh|low|medium|high|extra|minimal|max)[)）]?$/i);
  const idSuffix = id?.match(/[-_](extra[-_]?high|x[-_]?high|low|medium|high|extra|minimal|max)$/i);
  const effort = explicit || suffix?.[1] || idSuffix?.[1] || null;
  let display = suffix ? label.slice(0, suffix.index).trim() : label;
  if (idSuffix && display === id) display = id.slice(0, idSuffix.index);
  return {
    model: label,
    groupModel: display || label,
    modelId: id || display || label,
    effort: effort?.replace(/[-_]+/g, ' ').toLowerCase().replace(/^x high$/, 'xhigh').replace(/^extrahigh$/, 'extra high') || null
  };
}

function observation(event, state) {
  if (!event || typeof event !== 'object' || event.isSynthetic === true || event.isEstimated === true ||
      event.isStreaming || event.status === 'streaming') return null;
  const model = event.chatModel ?? {};
  const usage = model.usage ?? {};
  const input = count(usage.inputTokens ?? event.inputTokens ?? event.input_tokens);
  const output = count(usage.outputTokens ?? event.outputTokens ?? event.output_tokens);
  const cache = count(usage.cacheReadTokens ?? event.cacheReadTokens ?? event.cacheTokens ?? event.cache_read_tokens);
  const total = (input ?? 0) + (output ?? 0) + (cache ?? 0);
  if (total === 0) return null;

  const rawTime = event.created_at ?? event.createdAt ?? event.timestamp;
  const ms = (typeof rawTime === 'string' || typeof rawTime === 'number') ? new Date(rawTime).getTime() : NaN;
  if (!Number.isFinite(ms)) return { ms };
  if (ms < state.from || ms >= state.until) return null;
  const ttft = seconds(model.timeToFirstToken ?? event.ttftSec);
  const streaming = seconds(model.streamingDuration ?? event.streamingSec);
  // Match the upstream end-to-end rate only when the entire duration is known.
  const duration = ttft !== null && streaming !== null ? ttft + streaming : seconds(event.durationSec);
  const reportedRate = seconds(event.tps);
  const rate = reportedRate > 0 ? reportedRate : (duration > 0 ? output / duration : null);
  return {
    input, output, cache, total, calls: 1,
    known: { input: Number(input !== null), output: Number(output !== null), cache: Number(cache !== null) },
    ms, ...modelDetails(model, event), duration,
    failed: !!(event.error || model.error || (Array.isArray(model.retryInfos) && model.retryInfos.at(-1)?.error)
      || event.status === 'error' || event.status === 'failed'),
    tps: output > 0 && rate > 0 && Number.isFinite(rate) ? Math.round(rate * 10) / 10 : null
  };
}

function cacheStats() {
  return { hitRate: null, coveredCalls: 0, uncachedTokens: 0, cachedTokens: 0, totalInputTokens: 0 };
}

function addSpeedSample(groups, record, source) {
  if (!record.groupModel || !(record.tps > 0) || !(record.duration > 0)) return;
  const key = JSON.stringify([record.modelId.toLowerCase(), record.effort]);
  let group = groups.get(key);
  if (!group) {
    group = { model: record.groupModel, modelId: record.modelId, effort: record.effort, samples: [] };
    groups.set(key, group);
  }
  const samples = group.samples;
  // Keep the newest 200 per group regardless of directory enumeration order.
  if (samples.length === maxSpeedSamples) {
    if (record.ms <= samples[0].ms) return;
    samples.shift();
  }
  let lo = 0, hi = samples.length;
  while (lo < hi) {
    const mid = (lo + hi) >>> 1;
    if (samples[mid].ms <= record.ms) lo = mid + 1;
    else hi = mid;
  }
  samples.splice(lo, 0, { ms: record.ms, tps: record.tps, source });
}

function speedSummary(groups, from) {
  const rows = [];
  for (const { model, modelId, effort, samples } of groups.values()) {
    const selected = samples.filter(sample => sample.ms >= from);
    const count = selected.length;
    if (!count) continue;
    const speeds = selected.map(sample => sample.tps).sort((a, b) => a - b);
    const mid = Math.floor(count / 2);
    const median = count % 2 ? speeds[mid] : (speeds[mid - 1] + speeds[mid]) / 2;
    const desktop = selected.filter(sample => sample.source === 'desktop').length;
    rows.push({ model, modelId, effort, medianTps: Math.round(median * 10) / 10, count, desktop, cli: count - desktop });
  }
  return rows.sort((a, b) => b.medianTps - a.medianTps || a.model.localeCompare(b.model));
}

// Keep at most one bounded line while streaming. Transcripts may contain large tool results.
async function* jsonLines(file, skipped) {
  let buffers = [], length = 0, oversized = false, line = 0;
  for await (const chunk of fs.createReadStream(file)) {
    let start = 0;
    while (start < chunk.length) {
      const newline = chunk.indexOf(10, start);
      const end = newline < 0 ? chunk.length : newline;
      if (!oversized && end > start) {
        length += end - start;
        if (length > maxLineBytes) {
          buffers = [];
          oversized = true;
          skipped.oversized++;
        } else {
          buffers.push(chunk.subarray(start, end));
        }
      }
      if (newline < 0) break;
      line++;
      if (length && !oversized) yield { line, text: Buffer.concat(buffers, length).toString('utf8') };
      buffers = [];
      length = 0;
      oversized = false;
      start = newline + 1;
    }
  }
  if (length && !oversized) yield { line: line + 1, text: Buffer.concat(buffers, length).toString('utf8') };
}

function callKeys(event, session, record, line) {
  const usage = event.chatModel?.usage;
  const ids = [usage?.responseId, event.responseId, event.callId, usage?.messageId]
    .filter(id => typeof id === 'string' && id.length > 0);
  if (ids.length) return ids.map(id => 'id:' + (id.length <= 160 ? id : createHash('sha256').update(id).digest('hex')));
  const step = count(event.step_index ?? event.stepIndex ?? event.stepIndices?.[0]);
  return [JSON.stringify([session, record.ms, step === null ? 'line' : 'step', step ?? line])];
}

// Preserve the two most recent distinct times so narrower date windows and out-of-order
// directory traversal yield the same comparison. Session keys never leave this scan.
function trackTime(pair, ms) {
  if (ms > pair[0]) { pair[1] = pair[0]; pair[0] = ms; }
  else if (ms < pair[0] && ms > pair[1]) pair[1] = ms;
}

function trackDesktopCache(state, session, record) {
  const key = record.modelId ? JSON.stringify([session, record.modelId.toLowerCase(), record.effort]) : null;
  if (key && !record.failed && record.input !== null && record.cache !== null && record.input + record.cache > 0) {
    let comparable = state.cacheHistory.get(key);
    if (!comparable) {
      comparable = { any: [0, 0], hits: [0, 0] };
      state.cacheHistory.set(key, comparable);
    }
    trackTime(comparable.any, record.ms);
    if (record.cache > 0) trackTime(comparable.hits, record.ms);
  }
  if (!state.lastDesktop || state.lastDesktop.record.ms < record.ms) state.lastDesktop = { key, record };
}

function desktopCacheObservation(last, previous, from) {
  if (!last || last.record.ms < from) return null;
  const r = last.record;
  const before = pair => !!pair?.some(ms => ms >= from && ms < r.ms);
  const prior = before(previous?.any);
  const priorHit = before(previous?.hits);
  const scope = r.effort ? '同会话同模型档位' : '同会话同模型';
  const diagnostic = {
    at: new Date(r.ms).toISOString(), model: r.model, cachedTokens: r.cache, uncachedTokens: r.input,
    hitRate: null, level: 'unknown', label: ''
  };
  if (r.failed) { diagnostic.label = '该调用记录了错误，无法判断缓存状态。'; return diagnostic; }
  if (r.input === null || r.cache === null || r.input + r.cache <= 0) {
    diagnostic.label = '缺少完整的输入 Token 计数，无法判断缓存状态。';
    return diagnostic;
  }
  const total = r.input + r.cache;
  const rate = Math.round(1000 * r.cache / total) / 10;
  diagnostic.hitRate = rate;
  if (!prior && r.cache === 0) {
    diagnostic.level = 'possible-cold';
    diagnostic.label = '没有缓存读取。所选时段内未找到' + scope + '的更早可比记录，可能是冷启动。';
  } else if (total < 12000) {
    diagnostic.level = 'small';
    diagnostic.label = '本次总输入不足 12,000 Token，按小输入样本处理。';
  } else if ((rate < 25 && r.input >= 20000) || (rate < 50 && r.input >= 15000)) {
    diagnostic.level = priorHit ? (rate < 25 && r.input >= 20000 ? 'low' : 'warn') : 'unconfirmed';
    diagnostic.label = priorHit ? '缓存命中偏低。' + scope + '此前有缓存读取，本次有较多输入需要重新处理。'
      : '本次缓存命中偏低。缺少' + scope + '此前命中的证据，无法判断是否发生失效。';
    if (!r.effort) diagnostic.label += '档位未记录。';
  } else {
    diagnostic.level = rate >= 75 ? 'high' : 'normal';
    diagnostic.label = rate >= 75 ? '本次至少 75% 的输入命中了缓存。' : '本次输入未达到低缓存命中告警条件。';
  }
  return diagnostic;
}

function applyRecord(record, keys, source, session, state) {
  const duplicate = keys.some(key => state.seen.has(key));
  for (const key of keys) state.seen.add(key);
  if (duplicate) return;
  if (source === 'desktop') trackDesktopCache(state, session, record);
  const daily = state.calendar.get(dateKey(new Date(record.ms)));
  addBucket(daily[source], record);
  if (record.input !== null && record.cache !== null && record.input + record.cache > 0) {
    daily.cache.uncachedTokens += record.input;
    daily.cache.cachedTokens += record.cache;
    daily.cache.coveredCalls++;
  }
  addSpeedSample(state.speed, record, source);
  if (!daily.latest || record.ms >= Date.parse(daily.latest.at)) {
    daily.latest = {
      source, at: new Date(record.ms).toISOString(), model: record.model, effort: record.effort,
      input: record.input, output: record.output, cache: record.cache, total: record.total, tps: record.tps
    };
  }
}

async function readTranscript(file, session, source, stat, state) {
  const signature = [stat.size, stat.mtimeMs, stat.ctimeMs, state.from, state.until].join('/');
  const previous = fileCache.get(file);
  if (previous && previous.signature === signature) {
    for (const { record, keys } of previous.rows) applyRecord(record, keys, source, session, state);
    for (const key of Object.keys(previous.skipped)) state.skipped[key] += previous.skipped[key];
    return;
  }

  let rows = [];
  const skipped = { malformed: 0, oversized: 0, undated: 0 };
  for await (const { line, text } of jsonLines(file, skipped)) {
    let event;
    try {
      event = JSON.parse(text);
    } catch {
      if (text.trim()) skipped.malformed++;
      continue;
    }
    const record = observation(event, state);
    if (!record) continue;
    if (!Number.isFinite(record.ms)) {
      skipped.undated++;
      continue;
    }
    const keys = callKeys(event, session, record, line);
    applyRecord(record, keys, source, session, state);
    if (rows && rows.length < 256) rows.push({ record, keys });
    else rows = null;
  }
  for (const key of Object.keys(skipped)) state.skipped[key] += skipped[key];
  fileCache.delete(file);
  if (rows) {
    // Retain only compact usage observations. Never cache JSON, tool results or prompt text.
    if (fileCache.size >= 256) fileCache.delete(fileCache.keys().next().value);
    fileCache.set(file, { signature, rows, skipped });
  }
}

async function scanSource(source, state) {
  const info = { available: true, files: 0 };
  const root = path.join(os.homedir(), '.gemini', sourceFolders[source], 'brain');
  try {
    const realRoot = await fs.promises.realpath(root);
    const directory = await fs.promises.opendir(realRoot);
    for await (const entry of directory) {
      if (!entry.isDirectory()) continue;
      const session = path.join(realRoot, entry.name);
      for (const suffix of [['.system_generated', 'logs', 'transcript.jsonl'], ['transcript.jsonl']]) {
        try {
          const file = await fs.promises.realpath(path.join(session, ...suffix));
          const relative = path.relative(realRoot, file);
          if (path.isAbsolute(relative) || relative === '..' || relative.startsWith('..' + path.sep)) continue;
          if (state.files.has(file)) continue;
          const stat = await fs.promises.stat(file);
          if (!stat.isFile()) continue;
          state.files.add(file);
          await readTranscript(file, entry.name, source, stat, state);
          info.files++;
        } catch (err) {
          if (err.code !== 'ENOENT' && err.code !== 'ENOTDIR') state.skipped.unreadable++;
        }
      }
    }
  } catch (err) {
    info.available = err.code === 'ENOENT' ? false : null;
    if (info.available === null) state.skipped.unreadable++;
  }
  return info;
}

async function scan(now, days) {
  const first = new Date(now.getFullYear(), now.getMonth(), now.getDate() - days + 1);
  const until = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1);
  const state = {
    from: +first, until: +until, files: new Set(), seen: new Set(), calendar: new Map(), speed: new Map(),
    cacheHistory: new Map(), lastDesktop: null,
    skipped: { unreadable: 0, malformed: 0, oversized: 0, undated: 0 }
  };
  for (const date = new Date(first); date < until; date.setDate(date.getDate() + 1)) {
    state.calendar.set(dateKey(date), { desktop: bucket(), cli: bucket(), cache: cacheStats(), latest: null });
  }
  const sources = {};
  for (const source of Object.keys(sourceFolders)) sources[source] = await scanSource(source, state);
  const lastDesktopHistory = state.lastDesktop ? state.cacheHistory.get(state.lastDesktop.key) : null;
  return { calendar: state.calendar, speed: state.speed, lastDesktopHistory, lastDesktop: state.lastDesktop,
    skipped: state.skipped, sources, day: dateKey(now), generatedAt: new Date().toISOString() };
}

async function readUsage({ days = 7 } = {}) {
  if (!Number.isInteger(days) || days < 1 || days > maxDays) throw new RangeError('天数须为 1 至 ' + maxDays + ' 的整数');
  const now = new Date();
  while (!cached || cached.day !== dateKey(now) || cached.calendar.size < days || +now - Date.parse(cached.generatedAt) >= 15000) {
    if (!inFlight) inFlight = scan(now, days).then(result => { cached = result; }).finally(() => { inFlight = null; });
    await inFlight;
  }
  const { generatedAt, sources, skipped } = cached;
  const result = {
    generatedAt, days, totals: bucket(), daily: [], sources: {}, latest: null,
    cache: cacheStats(), speedGroups: [], skipped: { ...skipped }, warnings: []
  };
  for (const source of Object.keys(sourceFolders)) result.sources[source] = { ...bucket(), ...sources[source] };
  for (const [date, entry] of Array.from(cached.calendar).slice(-days)) {
    const daily = { date, ...bucket() };
    for (const source of Object.keys(sourceFolders)) {
      addBucket(daily, entry[source]);
      addBucket(result.sources[source], entry[source]);
    }
    addBucket(result.totals, daily);
    result.daily.push(daily);
    result.cache.coveredCalls += entry.cache.coveredCalls;
    result.cache.uncachedTokens += entry.cache.uncachedTokens;
    result.cache.cachedTokens += entry.cache.cachedTokens;
    if (entry.latest) result.latest = { ...entry.latest };
  }
  const from = new Date(now.getFullYear(), now.getMonth(), now.getDate() - days + 1);
  result.speedGroups = speedSummary(cached.speed, +from);
  result.desktopCache = desktopCacheObservation(cached.lastDesktop, cached.lastDesktopHistory, +from);
  const cache = result.cache;
  cache.totalInputTokens = cache.cachedTokens + cache.uncachedTokens;
  if (cache.totalInputTokens > 0) cache.hitRate = Math.round(1000 * cache.cachedTokens / cache.totalInputTokens) / 10;
  if (!result.totals.calls) result.warnings.push('所选时段未读到带 Token 统计的日志记录。');
  if (Object.values(skipped).some(n => n > 0)) result.warnings.push('扫描时跳过了部分文件或记录，结果仅含可读取的带时间记录。');
  result.cliStatus = readCliStatus();
  return result;
}

module.exports = { readUsage, maxDays };
