'use strict';

const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const { createHash, randomUUID } = require('node:crypto');
const { readCliStatus } = require('./cli-status.cjs');

const maxDays = 365;
const maxSpeedSamples = 200;
const maxLineBytes = 4 * 1024 * 1024;
const fields = ['input', 'output', 'cache'];
const sourceFolders = { desktop: 'antigravity', cli: 'antigravity-cli' };
let cached;
let inFlight;
let historyGeneration = 0;

function historyRoots() {
  const home = process.env.USERPROFILE || os.homedir();
  return { desktop: process.env.AG_DIR || path.join(home, '.gemini', sourceFolders.desktop),
    cli: process.env.AG_CLI_DIR || path.join(home, '.gemini', sourceFolders.cli) };
}
function invalidateHistory() { historyGeneration++; }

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
  if (part.archive) target.archive = true;
  if (part.unknownCalls) target.unknownCalls = true;
  for (const field of fields) {
    if (part.partial?.[field]) (target.partial ||= {})[field] = true;
  }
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

function lastAttempt(model) {
  return Array.isArray(model?.retryInfos) ? model.retryInfos.at(-1) : null;
}

function failureKind(error) {
  // Persist only a category; error messages can contain paths, URLs and user input.
  const message = typeof error === 'string' ? error : (typeof error?.message === 'string' ? error.message : '');
  if (/input token count exceeds|maximum context length|context (?:window|length|limit) exceeded/i.test(message)) return '上下文超限';
  if (/quota (?:exceeded|exhausted)|out of quota/i.test(message)) return '额度耗尽';
  if (/rate.limit|too many requests|\b429\b/i.test(message)) return '触发限流';
  if (/\bcancell?ed\b|request was aborted|AbortError/i.test(message)) return '调用已取消';
  if (/unauthenticated|permission.denied|\b40[13]\b/i.test(message)) return '认证或权限异常';
  if (/unavailable|overloaded|bad gateway|\b50[234]\b/i.test(message)) return '服务暂不可用';
  if (/deadline exceeded|timed? ?out|ECONNRESET|ECONNREFUSED|ENOTFOUND|socket hang up/i.test(message)) return '网络错误';
  return '原因未知';
}

function observation(event) {
  if (!event || typeof event !== 'object' || event.isSynthetic === true || event.isEstimated === true ||
      event.isStreaming || event.status === 'streaming') return null;
  const model = event.chatModel ?? {};
  const retry = lastAttempt(model);
  const usage = retry?.usage ?? model.usage ?? {};
  // A retry's explicit usage describes one attempt. Never mix its missing fields
  // with counters from a different attempt or sum both representations.
  const fallback = retry?.usage ? {} : event;
  const input = count(usage.inputTokens ?? fallback.inputTokens ?? fallback.input_tokens);
  const output = count(usage.outputTokens ?? fallback.outputTokens ?? fallback.output_tokens);
  const cache = count(usage.cacheReadTokens ?? fallback.cacheReadTokens ?? fallback.cacheTokens ?? fallback.cache_read_tokens);
  const total = (input ?? 0) + (output ?? 0) + (cache ?? 0);
  const error = retry?.error || model.error || event.error;
  const failed = !!error || event.status === 'error' || event.status === 'failed';
  if (total === 0 && !(failed && event.chatModel)) return null;

  const rawTime = event.created_at ?? event.createdAt ?? event.timestamp;
  const ms = (typeof rawTime === 'string' || typeof rawTime === 'number') ? new Date(rawTime).getTime() : NaN;
  if (!Number.isFinite(ms)) return { ms };
  const ttft = seconds(model.timeToFirstToken ?? event.ttftSec);
  const streaming = seconds(model.streamingDuration ?? event.streamingSec);
  // Match the upstream end-to-end rate only when the entire duration is known.
  const duration = ttft !== null && streaming !== null ? ttft + streaming : seconds(event.durationSec);
  const reportedRate = seconds(event.tps);
  const rate = reportedRate > 0 ? reportedRate : (duration > 0 ? output / duration : null);
  const context = model.chatStartMetadata?.contextWindowMetadata;
  return {
    input, output, cache, total, calls: 1,
    known: { input: Number(input !== null), output: Number(output !== null), cache: Number(cache !== null) },
    ms, ...modelDetails(model, event), ttft, duration, failed,
    failure: failed ? failureKind(error) : null,
    estimatedContext: count(context?.estimatedTokensUsed), contextLimit: count(context?.maxContextTokens) || null,
    tps: !failed && output > 0 && rate > 0 && Number.isFinite(rate) ? Math.round(rate * 10) / 10 : null
  };
}

function cacheStats() {
  return { hitRate: null, coveredCalls: 0, uncachedTokens: 0, cachedTokens: 0, totalInputTokens: 0 };
}

function addSpeedSample(groups, record, source) {
  if (record.failed || !record.groupModel || !(record.tps > 0) || !(record.duration > 0)) return;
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
  samples.splice(lo, 0, { ms: record.ms, tps: record.tps, ttft: record.ttft, duration: record.duration, source });
}

function median(samples, key) {
  const values = samples.map(item => item[key]).filter(Number.isFinite).sort((a, b) => a - b);
  if (!values.length) return null;
  const mid = Math.floor(values.length / 2);
  return values.length % 2 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
}

function speedSummary(groups, from) {
  const rows = [];
  for (const { model, modelId, effort, samples } of groups.values()) {
    const selected = samples.filter(sample => sample.ms >= from);
    const count = selected.length;
    if (!count) continue;
    const desktop = selected.filter(sample => sample.source === 'desktop').length;
    rows.push({ model, modelId, effort, medianTps: Math.round(median(selected, 'tps') * 10) / 10,
      medianTtft: median(selected, 'ttft'), medianDuration: median(selected, 'duration'),
      ttftCount: selected.filter(sample => Number.isFinite(sample.ttft)).length, count, desktop, cli: count - desktop });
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
  const usage = lastAttempt(event.chatModel)?.usage ?? event.chatModel?.usage;
  const ids = [usage?.responseId, event.responseId, event.callId].filter(id => typeof id === 'string' && id.length);
  if (!ids.length && typeof usage?.messageId === 'string' && usage.messageId) ids.push(usage.messageId);
  if (ids.length) return [...new Set(ids.map(id => hash('id:' + id)))];
  const step = count(event.step_index ?? event.stepIndex ?? event.stepIndices?.[0]);
  return [hash(JSON.stringify([session, record.ms, step === null ? 'line' : 'step', step ?? line]))];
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
    estimatedContext: r.estimatedContext ?? null, contextLimit: r.contextLimit ?? null,
    hitRate: null, level: 'unknown', label: ''
  };
  if (r.failed) { diagnostic.label = '该调用失败（' + r.failure + '），无法判断缓存状态。'; return diagnostic; }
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
  if (record.ms < state.from || record.ms >= state.until) return;
  if (!record.total) {
    // An unmetered failure can share a response id with a later metered row.
    if (source === 'desktop') trackDesktopCache(state, session, record);
    return;
  }
  const duplicate = keys.some(key => state.seen.has(key));
  for (const key of keys) state.seen.add(key);
  if (duplicate) return;
  if (source === 'desktop') trackDesktopCache(state, session, record);
  const daily = entryFor(state.calendar, dateKey(new Date(record.ms)));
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

function hash(value) { return createHash('sha256').update(value).digest('hex'); }

function entryFor(calendar, date) {
  let entry = calendar.get(date);
  if (!entry) {
    entry = { desktop: bucket(), cli: bucket(), cache: cacheStats(), latest: null };
    calendar.set(date, entry);
  }
  return entry;
}

// A file's index is independent of the selected time range. Its contents are
// numeric observations, model labels and hashed deduplication keys, never raw JSONL.
const indexFileLimit = 8 * 1024 * 1024;
const indexByteLimit = 64 * 1024 * 1024;
const indexCountLimit = 4096;
async function openIndex() {
  if (!process.env.LOCALAPPDATA || !path.isAbsolute(process.env.LOCALAPPDATA)) return null;
  const dir = path.join(process.env.LOCALAPPDATA, 'HakimiDesktop', 'UsageIndex-v1');
  try {
    await fs.promises.mkdir(dir, { recursive: true, mode: 0o700 });
    if (!(await fs.promises.lstat(dir)).isDirectory()) return null;
    const retained = await trimIndex(dir, null);
    return { dir, bytes: retained.bytes, files: retained.files };
  } catch { return null; }
}

function fileSignature(file, stat) {
  return hash(JSON.stringify([file, stat.dev, stat.ino, stat.size, stat.ctimeMs, stat.mtimeMs]));
}

async function cachedRows(file) {
  try {
    const stat = await fs.promises.lstat(file);
    if (!stat.isFile() || stat.size > indexFileLimit) return null;
    const data = JSON.parse(await fs.promises.readFile(file, 'utf8'));
    if (!data || !Array.isArray(data.rows) || !data.skipped ||
        !['malformed', 'oversized', 'undated'].every(k => count(data.skipped[k]) !== null)) return null;
    if (!data.rows.every(row => row && Number.isFinite(row.record?.ms) && row.record.known &&
        fields.every(k => (row.record[k] === null || count(row.record[k]) !== null) && [0, 1].includes(row.record.known[k])) &&
        count(row.record.total) !== null && row.record.calls === 1 && Array.isArray(row.keys) && row.keys.length > 0 && row.keys.length <= 3 &&
        row.keys.every(k => typeof k === 'string' && /^[0-9a-f]{64}$/.test(k)) &&
        ['model', 'modelId', 'groupModel', 'effort'].every(k => row.record[k] === null || typeof row.record[k] === 'string') &&
        (!row.record.groupModel || typeof row.record.modelId === 'string'))) return null;
    return data;
  } catch { return null; }
}

async function saveRows(file, body) {
  const temp = file + '.' + randomUUID() + '.tmp';
  try {
    await fs.promises.writeFile(temp, body, { flag: 'wx', mode: 0o600 });
    await fs.promises.rename(temp, file);
  } catch { /* Optional cache; another reader can also populate this signature. */ }
  finally { await fs.promises.unlink(temp).catch(() => {}); }
}

async function trimIndex(dir, live) {
  const kept = { bytes: 0, files: 0 };
  if (!dir) return kept;
  try {
    const files = [];
    for (const item of await fs.promises.readdir(dir, { withFileTypes: true })) {
      if (!item.isFile() || !/^[0-9a-f]{64}\.json(?:\.[0-9a-f-]{36}\.tmp)?$/.test(item.name)) continue;
      const name = path.join(dir, item.name);
      const stat = await fs.promises.lstat(name).catch(() => null);
      if (!stat || !stat.isFile()) continue;
      if (item.name.endsWith('.tmp') && Date.now() - stat.mtimeMs < 3600000) continue;
      if ((item.name.endsWith('.tmp') || (live && !live.has(name))) && Date.now() - stat.mtimeMs > 3600000) await fs.promises.unlink(name).catch(() => {});
      else files.push({ name, size: stat.size, time: stat.mtimeMs });
    }
    files.sort((a, b) => b.time - a.time);
    for (const file of files) {
      if (kept.files >= indexCountLimit || kept.bytes + file.size > indexByteLimit) await fs.promises.unlink(file.name).catch(() => {});
      else { kept.bytes += file.size; kept.files++; }
    }
  } catch { /* Statistics do not depend on pruning. */ }
  return kept;
}

async function readTranscript(file, session, source, stat, state) {
  const signature = fileSignature(file, stat);
  const indexFile = state.index && path.join(state.index.dir, signature + '.json');
  if (indexFile) state.indexFiles.add(indexFile);
  const previous = indexFile ? await cachedRows(indexFile) : null;
  if (previous) {
    for (const { record, keys } of previous.rows) applyRecord(record, keys, source, session, state);
    for (const key of Object.keys(previous.skipped)) state.skipped[key] += previous.skipped[key];
    return;
  }

  let rows = indexFile ? [] : null;
  let bytes = 256;
  const skipped = { malformed: 0, oversized: 0, undated: 0 };
  for await (const { line, text } of jsonLines(file, skipped)) {
    let event;
    try {
      event = JSON.parse(text);
    } catch {
      if (text.trim()) skipped.malformed++;
      continue;
    }
    const record = observation(event);
    if (!record) continue;
    if (!Number.isFinite(record.ms)) {
      skipped.undated++;
      continue;
    }
    const keys = callKeys(event, session, record, line);
    applyRecord(record, keys, source, session, state);
    if (rows) {
      const row = JSON.stringify({ record, keys });
      bytes += Buffer.byteLength(row) + 1;
      if (bytes <= indexFileLimit) rows.push(row);
      else rows = null;
    }
  }
  for (const key of Object.keys(skipped)) state.skipped[key] += skipped[key];
  if (rows && state.index.files < indexCountLimit && state.index.bytes + bytes <= indexByteLimit &&
      signature === fileSignature(file, await fs.promises.stat(file))) {
    state.index.files++;
    state.index.bytes += bytes;
    await saveRows(indexFile, '{"skipped":' + JSON.stringify(skipped) + ',"rows":[' + rows.join(',') + ']}');
  }
}

async function scanSource(source, state) {
  const info = { available: true, files: 0 };
  const root = path.join(state.roots[source], 'brain');
  async function take(candidate, realRoot, session) {
    try {
      const file = await fs.promises.realpath(candidate);
      const relative = path.relative(realRoot, file);
      if (path.isAbsolute(relative) || relative === '..' || relative.startsWith('..' + path.sep)) return false;
      if (state.files.has(file)) return true;
      const stat = await fs.promises.stat(file);
      if (!stat.isFile()) return false;
      state.files.add(file);
      await readTranscript(file, session, source, stat, state);
      info.files++;
      return true;
    } catch (err) {
      if (err.code !== 'ENOENT' && err.code !== 'ENOTDIR') state.skipped.unreadable++;
      return false;
    }
  }
  async function visitLegacy(dir, depth, realRoot, session) {
    try {
      for (const entry of await fs.promises.readdir(dir, { withFileTypes: true })) {
        const file = path.join(dir, entry.name);
        if (entry.name === 'transcript.jsonl') await take(file, realRoot, session);
        else if (depth < 3 && entry.isDirectory() && !['steps', 'scratch', 'node_modules', '.git'].includes(entry.name)) {
          await visitLegacy(file, depth + 1, realRoot, session);
        }
      }
    } catch (err) { if (err.code !== 'ENOENT') state.skipped.unreadable++; }
  }
  try {
    const realRoot = await fs.promises.realpath(root);
    const directory = await fs.promises.opendir(realRoot);
    for await (const entry of directory) {
      if (!entry.isDirectory()) continue;
      const session = path.join(realRoot, entry.name);
      const primary = await take(path.join(session, '.system_generated', 'logs', 'transcript.jsonl'), realRoot, entry.name);
      const direct = await take(path.join(session, 'transcript.jsonl'), realRoot, entry.name);
      if (!primary && !direct) await visitLegacy(session, 0, realRoot, entry.name);
    }
  } catch (err) {
    info.available = err.code === 'ENOENT' ? false : null;
    if (info.available === null) state.skipped.unreadable++;
  }
  return info;
}

async function readArchive(dir, version, state) {
  for (const suffix of ['.json', '.bak.json']) {
    try {
      const file = path.join(dir, 'token_usage_archive_v' + version + suffix);
      const stat = await fs.promises.lstat(file);
      if (!stat.isFile() || stat.size > 64 * 1024 * 1024) throw new Error('invalid archive');
      const archive = JSON.parse(await fs.promises.readFile(file, 'utf8'));
      if (!archive || typeof archive !== 'object' || (!archive.dailyMap && !archive.dailyMapBySource)) throw new Error('invalid archive');
      // Deliberately retain only daily accounting data, never planStatus or identity metadata.
      return { daily: archive.dailyMap || {}, sources: archive.dailyMapBySource || {} };
    } catch (err) {
      if (err.code !== 'ENOENT' && err.code !== 'ENOTDIR') state.skipped.unreadable++;
    }
  }
  return { daily: {}, sources: {} };
}

function archiveBucket(row) {
  if (!row || typeof row !== 'object') return null;
  const value = bucket();
  const calls = count(row.steps);
  value.calls = calls ?? 0;
  value.unknownCalls = calls === null;
  value.archive = true;
  for (const k of fields) {
    const n = count(row[k]);
    if (n !== null) {
      value[k] = n;
      value.known[k] = Math.max(1, value.calls);
    } else (value.partial ||= {})[k] = true;
  }
  value.total = count(row.total) ?? fields.reduce((sum, k) => sum + value[k], 0);
  return value.total > 0 ? value : null;
}

async function mergeArchives(state) {
  const v1 = await readArchive(state.roots.desktop, 1, state);
  const v2 = await readArchive(state.roots.desktop, 2, state);
  const { desktop = {}, cli = {}, legacyUnallocated = {}, all = {} } = v2.sources;
  const maps = [desktop, cli, legacyUnallocated, all, v2.daily, v1.daily];
  const dates = new Set(maps.flatMap(map => Object.keys(map ?? {})));
  for (const date of dates) {
    if (!/^\d{4}-\d{2}-\d{2}$/.test(date)) continue;
    const stamp = new Date(date + 'T00:00:00');
    if (!Number.isFinite(+stamp) || dateKey(stamp) !== date || stamp < state.from || stamp >= state.until) continue;
    const entry = entryFor(state.calendar, date);
    const archivedSum = bucket(), current = bucket();
    for (const [source, map] of [['desktop', desktop], ['cli', cli]]) {
      const archived = archiveBucket(map?.[date]);
      if (archived) {
        addBucket(archivedSum, archived);
        const raw = entry[source];
        if (archived.total > raw.total) {
          const incompatible = fields.some(k => archived.known[k] && raw[k] > archived[k]);
          // A total-only old ledger must not erase a known subtotal from the transcript.
          for (const k of fields) {
            if (!archived.known[k] || incompatible) {
              archived[k] = raw[k]; archived.known[k] = raw.known[k];
              (archived.partial ||= {})[k] = true;
            }
          }
          archived.calls = Math.max(archived.calls, raw.calls);
          entry[source] = archived;
        }
      }
      addBucket(current, entry[source]);
    }
    const oldResidual = archiveBucket(legacyUnallocated?.[date]);
    if (oldResidual) addBucket(archivedSum, oldResidual);
    // A v1/all row includes both sources. Only its excess over the current
    // per-source floors can be added. Never repair raw per-call speed or cache observations from totals.
    let allFloor = archivedSum;
    for (const map of [v1.daily, v2.daily, all]) {
      const row = archiveBucket(map?.[date]);
      if (row && row.total >= allFloor.total) allFloor = row;
    }
    // Whole-day breakdowns can be exact even if their distribution across
    // desktop / CLI / legacy is unknowable (e.g. a total-only desktop archive).
    if (allFloor.total > 0 && allFloor.total >= current.total &&
        fields.every(k => !allFloor.known[k] || allFloor[k] >= current[k]) &&
        fields.reduce((sum, k) => sum + Math.max(current[k], allFloor[k]), 0) <= allFloor.total) {
      entry.overall = allFloor;
    }
    if (allFloor.total <= current.total) continue;
    const residual = bucket();
    residual.archive = true;
    residual.total = allFloor.total - current.total;
    residual.calls = Math.max(0, allFloor.calls - current.calls);
    residual.unknownCalls = !!(allFloor.unknownCalls || current.unknownCalls);
    const incompatible = fields.some(k => allFloor.known[k] && current[k] > allFloor[k]) ||
      fields.reduce((sum, k) => sum + Math.max(0, allFloor[k] - current[k]), 0) > residual.total;
    for (const k of fields) {
      if (allFloor.known[k] && !incompatible) {
        residual[k] = Math.max(0, allFloor[k] - current[k]);
        residual.known[k] = Math.max(1, residual.calls);
      } else (residual.partial ||= {})[k] = true;
    }
    entry.legacy = residual;
  }
}

function rangeStart(now, days) {
  return days ? +new Date(now.getFullYear(), now.getMonth(), now.getDate() - days + 1) : -Infinity;
}

async function scan(now, days, roots, generation) {
  const until = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1);
  const state = {
    from: rangeStart(now, days), until: +until, roots, files: new Set(), seen: new Set(), calendar: new Map(), speed: new Map(),
    index: await openIndex(), indexFiles: new Set(),
    cacheHistory: new Map(), lastDesktop: null,
    skipped: { unreadable: 0, malformed: 0, oversized: 0, undated: 0 }
  };
  const sources = {};
  for (const source of Object.keys(sourceFolders)) sources[source] = await scanSource(source, state);
  await mergeArchives(state);
  await trimIndex(state.index?.dir, state.indexFiles);
  const lastDesktopHistory = state.lastDesktop ? state.cacheHistory.get(state.lastDesktop.key) : null;
  return { generation, roots: JSON.stringify(roots), from: state.from, calendar: state.calendar, speed: state.speed, lastDesktopHistory, lastDesktop: state.lastDesktop,
    skipped: state.skipped, sources, day: dateKey(now), generatedAt: new Date().toISOString() };
}

async function readUsage({ days = 7 } = {}) {
  if (!Number.isInteger(days) || days < 0 || days > maxDays) throw new RangeError('0 表示累计，或选择 1 至 ' + maxDays + ' 天');
  const now = new Date();
  const roots = historyRoots();
  const generation = historyGeneration;
  const from = rangeStart(now, days);
  while (!cached || cached.generation < generation || cached.roots !== JSON.stringify(roots) || cached.day !== dateKey(now) || cached.from > from || +now - Date.parse(cached.generatedAt) >= 15000) {
    if (!inFlight) inFlight = scan(now, days, roots, historyGeneration).then(result => { cached = result; }).finally(() => { inFlight = null; });
    await inFlight;
  }
  const { generatedAt, sources, skipped } = cached;
  const result = {
    generatedAt, days, totals: bucket(), daily: [], sources: {}, latest: null,
    cache: cacheStats(), speedGroups: [], skipped: { ...skipped }, warnings: []
  };
  for (const source of Object.keys(sourceFolders)) result.sources[source] = { ...bucket(), ...sources[source] };
  const startDay = Number.isFinite(from) ? dateKey(new Date(from)) : '';
  const dailyMap = new Map();
  for (const [date, entry] of cached.calendar) {
    if (date < startDay) continue;
    const daily = { date, ...bucket() };
    for (const source of Object.keys(sourceFolders)) {
      addBucket(daily, entry[source]);
      addBucket(result.sources[source], entry[source]);
    }
    if (entry.legacy) {
      addBucket(daily, entry.legacy);
      result.sources.legacy ||= { ...bucket(), available: true, files: 0 };
      addBucket(result.sources.legacy, entry.legacy);
    }
    if (entry.overall) {
      for (const k of fields) {
        const a = entry.overall;
        if (a.known[k] && !a.partial?.[k] && a.known[k] >= a.calls && a[k] >= daily[k]) {
          daily[k] = a[k]; daily.known[k] = Math.max(1, a.calls);
          if (daily.partial) delete daily.partial[k];
          daily.archive = true;
        }
      }
      if (!entry.overall.unknownCalls && entry.overall.calls >= daily.calls) {
        daily.calls = entry.overall.calls;
        daily.unknownCalls = false;
      }
    }
    addBucket(result.totals, daily);
    dailyMap.set(date, daily);
    result.cache.coveredCalls += entry.cache.coveredCalls;
    result.cache.uncachedTokens += entry.cache.uncachedTokens;
    result.cache.cachedTokens += entry.cache.cachedTokens;
    if (entry.latest && (!result.latest || entry.latest.at > result.latest.at)) result.latest = { ...entry.latest };
  }
  // The all-time ledger stays sparse. Only the displayed year is filled with empty days.
  for (const date = new Date(rangeStart(now, days || maxDays)); dateKey(date) <= dateKey(now); date.setDate(date.getDate() + 1)) {
    const day = dateKey(date);
    result.daily.push(dailyMap.get(day) ?? { date: day, ...bucket() });
  }
  result.speedGroups = speedSummary(cached.speed, from);
  result.desktopCache = desktopCacheObservation(cached.lastDesktop, cached.lastDesktopHistory, from);
  const cache = result.cache;
  cache.totalInputTokens = cache.cachedTokens + cache.uncachedTokens;
  if (cache.totalInputTokens > 0) cache.hitRate = Math.round(1000 * cache.cachedTokens / cache.totalInputTokens) / 10;
  if (!result.totals.total) result.warnings.push('所选时段未读到带 Token 统计的日志记录。');
  if (result.totals.archive) result.warnings.push('总量含旧版日账本补齐值。未分摊部分保留独立来源；速度及缓存命中率只取逐调用样本。');
  if (!days) result.warnings.push('合计覆盖全部已知历史，日表和热力图展示最近 365 天。');
  if (Object.values(skipped).some(n => n > 0)) result.warnings.push('扫描时跳过了部分文件或记录，结果仅含可读取的带时间记录。');
  result.cliStatus = readCliStatus();
  return result;
}

module.exports = { readUsage, maxDays, historyRoots, invalidateHistory };
