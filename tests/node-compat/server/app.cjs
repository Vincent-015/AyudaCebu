'use strict';
// Test adapter with the same createApp(options) contract as the original server/app.cjs, backed by the
// compiled ASP.NET Core server. The original test files run unmodified against it:
//  - options.clock, options.mailer and options.geocoding.fetch are served to the C# process over a local
//    control endpoint (enabled only by AYUDA_TEST_HOOKS=1);
//  - backend.db is a node:sqlite handle on the same database file the C# server uses.
const { spawn } = require('node:child_process');
const { EventEmitter } = require('node:events');
const { mkdtempSync, rmSync } = require('node:fs');
const http = require('node:http');
const { tmpdir } = require('node:os');
const { join, resolve } = require('node:path');
const { randomBytes } = require('node:crypto');
const { DatabaseSync } = require('node:sqlite');
const { serverDll, baseEnvironment } = require('./locate.cjs');

const DEFAULT_REVERSE_URL = 'https://nominatim.openstreetmap.org/reverse';

function readBody(req) {
  return new Promise((done, fail) => {
    const chunks = [];
    req.on('data', chunk => chunks.push(chunk));
    req.on('end', () => done(Buffer.concat(chunks).toString('utf8')));
    req.on('error', fail);
  });
}

async function createApp(options = {}) {
  const temp = mkdtempSync(join(tmpdir(), 'ayuda-cs-'));
  const memory = !options.databasePath || options.databasePath === ':memory:';
  const databasePath = memory ? join(temp, 'memory.sqlite') : resolve(options.databasePath);
  const geocoding = options.geocoding || {};
  const mailer = options.mailer || { configured: false };

  const control = http.createServer(async (req, res) => {
    try {
      if (req.url === '/clock') {
        res.end(String((options.clock || Date.now)()));
      } else if (req.url === '/mail') {
        const message = JSON.parse(await readBody(req));
        try { await mailer.sendRecoveryCode(message); res.end('ok'); }
        catch { res.statusCode = 500; res.end(); }
      } else if (req.url.startsWith('/geocode')) {
        const target = new URL(geocoding.reverseUrl || DEFAULT_REVERSE_URL);
        target.search = new URL(req.url, 'http://control').search;
        const controller = new AbortController();
        res.on('close', () => { if (!res.writableFinished) controller.abort(); });
        let response;
        try {
          response = await geocoding.fetch(target, {
            headers: { Accept: req.headers.accept, 'Accept-Language': req.headers['accept-language'], 'User-Agent': req.headers['user-agent'] },
            signal: controller.signal,
            redirect: 'error'
          });
        } catch { req.socket.destroy(); return; }
        const text = typeof response.text === 'function' ? await response.text() : JSON.stringify(await response.json());
        res.writeHead(response.status, { 'Content-Type': 'application/json' });
        res.end(text);
      } else { res.statusCode = 404; res.end(); }
    } catch { req.socket.destroy(); }
  });
  control.listen(0, '127.0.0.1');
  await new Promise(done => control.once('listening', done));
  const controlUrl = `http://127.0.0.1:${control.address().port}`;

  const env = baseEnvironment({
    HOST: '127.0.0.1',
    PORT: String(options.port ?? 0), // test infrastructure: a fixed port when the caller needs a matching APP_ORIGIN
    APP_ORIGIN: options.appOrigin || 'http://localhost:3000',
    COOKIE_SECURE: options.secureCookies ? 'true' : 'false',
    DATABASE_PATH: databasePath,
    OTP_SECRET: options.otpSecret || randomBytes(32).toString('hex'),
    AYUDA_TEST_MAILER_URL: `${controlUrl}/mail`,
    AYUDA_TEST_MAILER_CONFIGURED: mailer.configured ? '1' : '0',
  });
  if (options.clock) env.AYUDA_TEST_CLOCK_URL = `${controlUrl}/clock`;
  if (options.admin) {
    if (options.admin.name !== undefined) env.ADMIN_NAME = options.admin.name;
    if (options.admin.email !== undefined) env.ADMIN_EMAIL = options.admin.email;
    if (options.admin.password !== undefined) env.ADMIN_PASSWORD = options.admin.password;
  }
  if (geocoding.fetch) {
    const configured = new URL(geocoding.reverseUrl || DEFAULT_REVERSE_URL);
    env.GEOCODING_REVERSE_URL = `${controlUrl}/geocode${configured.search}`;
  } else if (geocoding.reverseUrl) env.GEOCODING_REVERSE_URL = geocoding.reverseUrl;
  if (geocoding.userAgent) env.GEOCODING_USER_AGENT = geocoding.userAgent;
  if (geocoding.clock) env.AYUDA_TEST_GEOCODING_APP_CLOCK = '1'; // the tests pass the app clock as the geocoder clock
  if (geocoding.timeoutMs !== undefined) env.AYUDA_TEST_GEOCODING_TIMEOUT_MS = String(geocoding.timeoutMs);

  const child = spawn('dotnet', [serverDll()], { env, stdio: ['ignore', 'pipe', 'pipe'] });
  let stdout = '', stderr = '';
  const exited = new Promise(done => child.once('exit', code => done(code)));
  const port = await new Promise((done, fail) => {
    child.stdout.on('data', chunk => {
      stdout += chunk;
      const match = /AYUDA_TEST_LISTENING (\d+)/.exec(stdout);
      if (match) done(Number(match[1]));
    });
    child.stderr.on('data', chunk => { stderr += chunk; });
    exited.then(() => fail(new Error(stderr.trim().split('\n').filter(line => !/^Email delivery is not configured|^No DSWS administrator/.test(line)).pop() || 'The server exited')));
  }).catch(async error => { control.close(); if (memory) rmSync(temp, { recursive: true, force: true }); throw error; });

  const db = new DatabaseSync(databasePath);
  db.exec('PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;');
  let closed = false;
  return {
    db,
    app: {
      listen() {
        const server = new EventEmitter();
        server.address = () => ({ address: '127.0.0.1', family: 'IPv4', port });
        server.close = callback => { if (callback) setImmediate(callback); return server; };
        server.closeAllConnections = () => {};
        server.closeIdleConnections = () => {};
        setImmediate(() => server.emit('listening'));
        return server;
      }
    },
    async close() {
      if (closed) return;
      closed = true;
      child.kill('SIGTERM');
      await exited;
      db.close();
      await new Promise(done => control.close(done));
      control.closeAllConnections?.();
      if (memory) rmSync(temp, { recursive: true, force: true });
    }
  };
}

module.exports = { createApp };
