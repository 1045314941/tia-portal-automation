import http from 'node:http';
import fs from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { fileURLToPath } from 'node:url';

const execFileAsync = promisify(execFile);
const moduleDir = path.dirname(fileURLToPath(import.meta.url));
const defaultRoot = path.resolve(moduleDir, '..');

export class TiaBridgeError extends Error {
  constructor(message, code = 'TIA_BRIDGE_ERROR', extra = {}) {
    super(message);
    this.name = 'TiaBridgeError';
    this.code = code;
    Object.assign(this, extra);
  }
}

function requestJson({ port, method, pathname, payload, headers = {}, timeoutMs = 30000, signal }) {
  const body = payload === undefined ? null : Buffer.from(JSON.stringify(payload), 'utf8');
  return new Promise((resolve, reject) => {
    let settled = false;
    const finish = (fn, value) => {
      if (settled) return;
      settled = true;
      if (signal) signal.removeEventListener('abort', onAbort);
      fn(value);
    };
    const req = http.request({
      host: '127.0.0.1',
      port,
      path: pathname,
      method,
      headers: {
        Accept: 'application/json',
        ...(body ? { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': body.length } : {}),
        ...headers,
      },
    }, (res) => {
      const chunks = [];
      res.on('data', (chunk) => chunks.push(chunk));
      res.on('end', () => {
        const text = Buffer.concat(chunks).toString('utf8');
        let parsed;
        try { parsed = text ? JSON.parse(text) : {}; }
        catch { finish(reject, new TiaBridgeError(`Invalid JSON response from bridge (HTTP ${res.statusCode}): ${text.slice(0, 500)}`, 'BRIDGE_PROTOCOL_ERROR')); return; }
        if (res.statusCode !== 200) {
          finish(reject, new TiaBridgeError(`Bridge returned HTTP ${res.statusCode}: ${parsed?.error?.message || text.slice(0, 500)}`, 'BRIDGE_HTTP_ERROR', { statusCode: res.statusCode }));
          return;
        }
        finish(resolve, parsed);
      });
      res.on('error', (err) => finish(reject, err));
    });
    const onAbort = () => req.destroy(new TiaBridgeError('The TIA operation was cancelled.', 'ABORTED'));
    if (signal) {
      if (signal.aborted) { finish(reject, new TiaBridgeError('The TIA operation was cancelled.', 'ABORTED')); return; }
      signal.addEventListener('abort', onAbort, { once: true });
    }
    req.setTimeout(timeoutMs, () => req.destroy(new TiaBridgeError(`Timed out after ${Math.round(timeoutMs / 1000)}s waiting for the TIA bridge.`, 'BRIDGE_TIMEOUT')));
    req.on('error', (err) => finish(reject, err));
    if (body) req.write(body);
    req.end();
  });
}

function formatBridgeFailure(error) {
  let message = `${error.code || 'TIA_BRIDGE_ERROR'}: ${error.message || 'Unknown TIA bridge error'}`;
  if (error.details !== undefined && error.details !== null) {
    const details = typeof error.details === 'string' ? error.details : JSON.stringify(error.details);
    message += `\nDetails: ${details}`;
  }
  if (error.hint) message += `\nHint: ${error.hint}`;
  return new TiaBridgeError(message, error.code || 'TIA_BRIDGE_ERROR', { details: error.details, hint: error.hint });
}

export function createBridgeClient(options = {}) {
  const rootDir = path.resolve(options.rootDir || defaultRoot);
  const port = Number(options.port ?? 47625);
  if (!Number.isInteger(port) || port < 1024 || port > 65535) throw new Error(`Invalid bridge port: ${options.port}`);
  const explicitDataDir = options.dataDir || process.env.DSH_TIA_DATA_DIR || '';
  const dataDir = explicitDataDir || path.join(process.env.LOCALAPPDATA || os.homedir(), 'DshTiaAutomation');
  const configPath = path.join(dataDir, 'bridge.json');
  let tail = Promise.resolve();
  let startedByUs = false;

  async function health() {
    try {
      return await requestJson({ port, method: 'GET', pathname: '/health', timeoutMs: 900 });
    } catch {
      return null;
    }
  }

  async function readConfig() {
    try {
      const cfg = JSON.parse(await fs.readFile(configPath, 'utf8'));
      if (!cfg || typeof cfg.token !== 'string' || !cfg.token) throw new Error('token is missing');
      return cfg;
    } catch (err) {
      throw new TiaBridgeError(`Cannot read bridge credentials at ${configPath}: ${err.message}. Start the bridge with scripts/ensure-bridge.ps1.`, 'BRIDGE_CONFIG_MISSING');
    }
  }

  async function startBridge() {
    const script = path.join(rootDir, 'scripts', 'ensure-bridge.ps1');
    const args = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', script, '-Port', String(port)];
    if (explicitDataDir) args.push('-DataDir', explicitDataDir);
    try {
      await execFileAsync('powershell.exe', args, { windowsHide: true, timeout: 90000, maxBuffer: 2 * 1024 * 1024 });
    } catch (err) {
      const detail = [err.stderr, err.stdout].filter(Boolean).join('\n').trim() || err.message;
      throw new TiaBridgeError(`Could not start the local TIA bridge. ${detail}`, 'BRIDGE_START_FAILED', {
        hint: `Run ${script} once from an elevated PowerShell, then retry. The bridge is hosted by the scheduled task "DshTiaAutomationBridge" so it receives the Siemens TIA Openness group.`,
      });
    }
    const h = await health();
    if (!h || !h.ok) throw new TiaBridgeError('The bridge start script returned, but the local health endpoint is still unavailable.', 'BRIDGE_START_FAILED');
    return readConfig();
  }

  async function ensureBridge() {
    let h = await health();
    if (h && h.ok) return readConfig();
    h = null;
    const cfg = await startBridge();
    startedByUs = true;
    return cfg;
  }

  async function callNow(payload, opts = {}) {
    const timeoutMs = opts.timeoutMs ?? 300000;
    const signal = opts.signal;
    const cfg = await ensureBridge();
    let response;
    try {
      response = await requestJson({
        port,
        method: 'POST',
        pathname: '/rpc',
        payload,
        headers: { 'X-Dsh-Tia-Token': cfg.token },
        timeoutMs,
        signal,
      });
    } catch (err) {
      if (err instanceof TiaBridgeError) throw err;
      const hint = err.code === 'ECONNREFUSED' || err.code === 'ECONNRESET'
        ? `The local bridge at 127.0.0.1:${port} stopped or restarted while handling this request. Check ${path.join(dataDir, 'logs', 'bridge.log')}; inspect the project again before repeating a modifying action.`
        : '';
      throw new TiaBridgeError(`Bridge request failed: ${err.message}`, 'BRIDGE_UNAVAILABLE', { hint, cause: err });
    }
    if (!response || response.ok !== true) throw formatBridgeFailure(response?.error || { message: 'Bridge returned an unknown response.' });
    return response.data;
  }

  return {
    port,
    dataDir,
    configPath,
    health,
    ensureBridge,
    call(payload, opts = {}) {
      // TIA Portal Openness is a single-threaded, stateful API and the bridge
      // accepts one request at a time. Serialize all tool calls so concurrent
      // model/tool activity cannot interleave project mutations.
      const run = tail.then(() => callNow(payload, opts), () => callNow(payload, opts));
      tail = run.then(() => undefined, () => undefined);
      return run;
    },
    get startedByUs() { return startedByUs; },
  };
}
