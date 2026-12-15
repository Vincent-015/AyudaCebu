'use strict';
// A/B contract check: runs one scripted session against the ORIGINAL Express server and against the C#
// server, with the same frozen clock, then compares every response: status code, headers and body bytes.
// Random values (UUIDs, session tokens, opaque barangay ids) are normalised by order of first appearance.
//
// Usage: node tests/contract/contract.cjs "<path to the original AYUDA 2.0 project>"
const assert = require('node:assert/strict');
const { createHash, randomBytes } = require('node:crypto');
const { mkdtempSync, rmSync } = require('node:fs');
const { tmpdir } = require('node:os');
const { join, resolve } = require('node:path');

const originalRoot = resolve(process.argv[2] || process.env.AYUDA_ORIGINAL || '../AYUDA 2.0');
const { createApp: createOriginal } = require(join(originalRoot, 'server/app.cjs'));
const { createApp: createPort } = require(join(__dirname, '../node-compat/server/app.cjs'));

const ORIGIN = 'http://localhost:3000';
const SECRET = 'contract-secret-0123456789abcdef0123456789abcdef';
const PASSWORD = 'Contract-password-1!';
const PNG = 'data:image/png;base64,iVBORw0KGgo=';
const PHOTO = 'data:image/jpeg;base64,/9j/4AAQSkZJRg==';

async function start(create, label) {
  let now = Date.UTC(2026, 8, 22, 1, 0, 0);
  const mail = [];
  const directory = mkdtempSync(join(tmpdir(), `ayuda-contract-${label}-`));
  const backend = await create({
    databasePath: join(directory, 'contract.sqlite'),
    clock: () => now,
    appOrigin: ORIGIN,
    otpSecret: SECRET,
    admin: { name: 'Contract Admin', email: 'admin@example.com', password: PASSWORD },
    mailer: { configured: true, async sendRecoveryCode(message) { mail.push(message); } },
    geocoding: { fetch: async url => new Response(JSON.stringify({ display_name: `  Address for ${url.searchParams.get('lat')}  ` }), { headers: { 'Content-Type': 'application/json' } }) },
    logger: { error() {} },
  });
  const server = backend.app.listen(0, '127.0.0.1');
  await new Promise(done => server.once('listening', done));
  const base = `http://127.0.0.1:${server.address().port}`;
  return {
    base, mail, backend,
    advance(ms) { now += ms; },
    async stop() {
      await new Promise(done => { server.close(() => done()); server.closeAllConnections?.(); });
      await backend.close();
      rmSync(directory, { recursive: true, force: true });
    },
  };
}

async function call(server, jar, step) {
  const headers = { ...(step.headers || {}) };
  const cookie = [...jar].map(([name, value]) => `${name}=${value}`).join('; ');
  if (cookie && !step.noCookies) headers.Cookie = cookie;
  if (step.body !== undefined && !Object.keys(headers).some(key => key.toLowerCase() === 'content-type')) headers['Content-Type'] = 'application/json';
  const response = await fetch(server.base + step.path, {
    method: step.method || 'GET', headers, redirect: 'manual',
    body: step.body === undefined ? undefined : typeof step.body === 'string' || Buffer.isBuffer(step.body) ? step.body : JSON.stringify(step.body),
  });
  const bytes = Buffer.from(await response.arrayBuffer());
  for (const setCookie of response.headers.getSetCookie()) {
    const pair = setCookie.split(';')[0];
    const name = pair.slice(0, pair.indexOf('='));
    const value = pair.slice(pair.indexOf('=') + 1);
    if (!value) jar.delete(name); else jar.set(name, value);
  }
  let json = null;
  try { json = JSON.parse(bytes.toString('utf8')); } catch { }
  return { status: response.status, headers: [...response.headers].concat(response.headers.getSetCookie().map(value => ['set-cookie', value])), bytes, json };
}

// The session: the same steps for both servers. Each step may read ids from earlier responses of the same server.
function steps(ids) {
  const id = name => ids[name];
  const big = 'x'.repeat(5 * 1024 * 1024 + 10);
  return [
    // Static assets and routing
    { path: '/' }, { path: '/index.html', method: 'HEAD' }, { path: '/script.js', method: 'HEAD' }, { path: '/styles.css', method: 'HEAD' },
    { path: '/auth.css' }, { path: '/report-pdf.js' }, { path: '/report-worker.js' }, { path: '/main-logo-circle.png', method: 'HEAD' },
    { path: '/hero-ayuda.png', method: 'HEAD' }, { path: '/banner.png', method: 'HEAD' }, { path: '/final-icon.png', method: 'HEAD' },
    { path: '/cebu-skyline.png' }, { path: '/auth-cebu-waterfront.png', method: 'HEAD' },
    { path: '/vendor/jspdf.umd.min.js', method: 'HEAD' }, { path: '/vendor/jspdf.plugin.autotable.min.js', method: 'HEAD' },
    { path: '/vendor/leaflet/leaflet.js', method: 'HEAD' }, { path: '/vendor/leaflet/leaflet.css' },
    { path: '/SCRIPT.JS', method: 'HEAD' }, { path: '/script.js/', method: 'HEAD' }, { path: '/?a=1', method: 'HEAD' },
    { path: '/report-worker.js', headers: { Range: 'bytes=0-9' } }, { path: '/report-worker.js', headers: { Range: 'bytes=-5' } },
    { path: '/report-worker.js', headers: { Range: 'bytes=99999-' } }, { path: '/report-worker.js', headers: { Range: 'bytes=0-1,5-6' } },
    { path: '/report-worker.js', headers: { 'If-Match': '"nope"' } }, { path: '/report-worker.js', headers: { 'If-Modified-Since': 'Wed, 01 Jan 2031 00:00:00 GMT' } },
    { path: '/report-worker.js', headers: { 'If-None-Match': 'W/"405-1a0cea17190"' }, fileEtag: true },
    { path: '/.env' }, { path: '/server/app.cjs' }, { path: '/data/ayuda.sqlite' }, { path: '/package.json' }, { path: '/vendor/../script.js' },
    { path: '/script%2Ejs' }, { path: '/vendor/leaflet/images/marker-icon.png' }, { path: '/script.js', method: 'POST', body: {} },
    { path: '/script.js', method: 'OPTIONS' }, { path: '/nope' },
    // API pipeline
    { path: '/api/auth/session' }, { path: '/api/auth/session/' }, { path: '/API/AUTH/SESSION' }, { path: '/api/auth/session', method: 'HEAD' },
    { path: '/api/auth/session', headers: { 'If-None-Match': 'W/"d-O3i+ap2cff5bxhPRN8PyzcjObvA"' } },
    { path: '/api/auth/session', method: 'OPTIONS' }, { path: '/api/auth/session', method: 'PUT', body: {} }, { path: '/api' }, { path: '/api/nope' },
    { path: '/api/auth/session', headers: { 'X-Ayuda-Tab': 'short' } }, { path: '/api/auth/session', headers: { 'X-Ayuda-Tab': '' } },
    { path: '/api/auth/logout', method: 'POST', body: {}, headers: { Origin: 'https://evil.example' } },
    { path: '/api/auth/logout', method: 'POST', body: {}, headers: { 'Sec-Fetch-Site': 'cross-site' } },
    { path: '/api/auth/logout', method: 'POST', body: '{}', headers: { 'Content-Type': 'text/plain' } },
    { path: '/api/auth/logout', method: 'POST', body: '{"a":', }, { path: '/api/auth/logout', method: 'POST', body: '"text"' },
    { path: '/api/auth/logout', method: 'POST', body: '[]' }, { path: '/api/auth/logout', method: 'POST', body: '' },
    { path: '/api/auth/logout', method: 'POST', body: '{}', headers: { 'Content-Type': 'application/json; charset=utf-8' } },
    { path: '/api/auth/logout', method: 'POST', body: big },
    { path: '/api/auth/logout', method: 'POST', body: '{}', headers: { 'Content-Type': 'application/json; charset=latin1' } },
    { path: '/api/notifications' }, { path: '/api/requests' }, { path: '/api/accounts' },
    // Registration and login
    { path: '/api/auth/register', method: 'POST', body: { role: 'DONOR', name: 'Dona Ñiño ₱ <b>&', email: ' Donor@Example.com ', password: PASSWORD }, save: r => ({ donor: r.json.user.id }) },
    { path: '/api/auth/register', method: 'POST', body: { role: 'DONOR', name: 'Dup', email: 'donor@example.com', password: PASSWORD } },
    { path: '/api/auth/register', method: 'POST', body: { role: 'HOUSEHOLD', name: 'Juan Dela Cruz', email: 'household@example.com', password: PASSWORD, barangay: 'Apas', contact: '+639171234567', residencyProof: PNG }, save: r => ({ household: r.json.user.id }) },
    { path: '/api/auth/register', method: 'POST', body: { role: 'HOUSEHOLD', name: 'Maria', email: 'household2@example.com', password: PASSWORD, barangay: 'Apas', contact: '09171234567', residencyProof: PNG }, save: r => ({ household2: r.json.user.id }) },
    { path: '/api/auth/register', method: 'POST', body: { role: 'BARANGAY_OFFICIAL', name: 'Kap Apas', email: 'official@example.com', password: PASSWORD, barangay: 'Apas', contact: '09171234567' }, save: r => ({ official: r.json.user.id }) },
    { path: '/api/auth/register', method: 'POST', body: { role: 'ADMIN', name: 'x', email: 'x@example.com', password: PASSWORD } },
    { path: '/api/auth/register', method: 'POST', body: { role: 'DONOR', name: 'Donor', email: 'x@example.org', password: PASSWORD } },
    { path: '/api/auth/register', method: 'POST', body: { role: 'DONOR', name: 'Donor', email: 'a-b@gmail.com', password: PASSWORD } },
    { path: '/api/auth/register', method: 'POST', body: { role: 'HOUSEHOLD', name: 'Juan', email: 'h@example.com', password: PASSWORD, barangay: 'Apas', contact: '12345' } },
    { path: '/api/auth/register', method: 'POST', body: { role: 'HOUSEHOLD', name: 'Juan', email: 'h@example.com', password: PASSWORD, barangay: 'Apas', contact: '09171234567', residencyProof: 'data:image/png;base64,AAAA' } },
    { path: '/api/auth/login', method: 'POST', body: { email: 'nobody@example.com', password: PASSWORD } },
    { path: '/api/auth/login', method: 'POST', body: { email: 'official@example.com', password: PASSWORD } },
    { path: '/api/auth/login', method: 'POST', body: { email: 'donor@example.com', password: 'wrong-password' } },
    { path: '/api/auth/login', method: 'POST', body: { email: 'bad', password: PASSWORD } },
    { path: '/api/auth/login', method: 'POST', body: { email: 'admin@example.com', password: PASSWORD }, tab: 'admin' },
    { path: '/api/accounts', tab: 'admin' },
    { path: () => `/api/accounts/${id('official')}/approve`, method: 'POST', body: {}, tab: 'admin' },
    { path: () => `/api/accounts/${id('official')}/approve`, method: 'POST', body: {}, tab: 'admin' },
    { path: '/api/accounts/officials', method: 'POST', body: { name: 'Kap Lahug', email: 'lahug@example.com', password: PASSWORD, barangay: 'Lahug', contact: '09170000000' }, tab: 'admin' },
    { path: '/api/auth/login', method: 'POST', body: { email: 'official@example.com', password: PASSWORD }, tab: 'official' },
    { path: '/api/auth/login', method: 'POST', body: { email: 'household@example.com', password: PASSWORD }, tab: 'household' },
    { path: '/api/auth/login', method: 'POST', body: { email: 'household2@example.com', password: PASSWORD }, tab: 'household2' },
    { path: '/api/auth/login', method: 'POST', body: { email: 'donor@example.com', password: PASSWORD }, tab: 'donor' },
    { path: '/api/auth/session', tab: 'donor' }, { path: '/api/accounts', tab: 'official' }, { path: '/api/accounts', tab: 'household' },
    { path: '/api/requests', method: 'POST', body: { category: 'Food', disaster: 'Typhoon', urgency: 'Urgent', description: 'Need food', contact: '09171234567', photos: [PHOTO] }, tab: 'household' },
    { path: () => `/api/accounts/${id('household')}/residency-proof`, tab: 'official' },
    { path: () => `/api/accounts/${id('household')}/residency-proof`, tab: 'donor' },
    { path: () => `/api/accounts/${id('household2')}/residency-proof`, method: 'POST', body: { residencyProof: PNG }, tab: 'household2' },
    { path: () => `/api/accounts/${id('household')}/residency-proof`, method: 'POST', body: { residencyProof: PNG }, tab: 'household2' },
    { path: () => `/api/accounts/${id('household2')}/reject`, method: 'POST', body: { reason: '  ' }, tab: 'official' },
    { path: () => `/api/accounts/${id('household2')}/reject`, method: 'POST', body: { reason: 'Not a resident' }, tab: 'official' },
    { path: () => `/api/accounts/${id('household')}/approve`, method: 'POST', body: {}, tab: 'official' },
    { path: '/api/auth/session', tab: 'household2' },
    { path: '/api/auth/login', method: 'POST', body: { email: 'household2@example.com', password: PASSWORD } },
    // Requests
    { path: '/api/requests', method: 'POST', body: { category: 'Toys', disaster: 'Typhoon', urgency: 'Urgent', description: 'x', contact: '09171234567' }, tab: 'household' },
    { path: '/api/requests', method: 'POST', body: { category: 'Food', disaster: 'Meteor', urgency: 'Urgent', description: 'x', contact: '09171234567' }, tab: 'household' },
    { path: '/api/requests', method: 'POST', body: { category: 'Food', disaster: 'Fire', urgency: 'High', description: 'x', contact: '09171234567' }, tab: 'household' },
    { path: '/api/requests', method: 'POST', body: { category: 'Food', disaster: 'Fire', urgency: 'Low', description: '', contact: '09171234567' }, tab: 'household' },
    { path: '/api/requests', method: 'POST', body: { category: 'Food', disaster: 'Fire', urgency: 'Low', description: 'x', contact: '09171234567', photos: ['a', 'b'] }, tab: 'household' },
    { path: '/api/requests', method: 'POST', body: { category: ' Food ', disaster: 'Typhoon', urgency: 'Urgent', description: '  Rice and water needed — ñ “quotes” \u2028 ', contact: '09171234567', location: '  10.3, 123.9  ', gps: '10.300000, 123.900000', gpsAccuracy: 12.5, gpsCapturedAt: '2026-09-22T01:00:00.000Z', photos: [PHOTO] }, tab: 'household', save: r => ({ request1: r.json.request.id }) },
    { path: '/api/requests', method: 'POST', body: { category: 'Water', disaster: 'Flood', urgency: 'Low', description: 'Water please', contact: '09171234567', gpsAccuracy: 1e21 }, tab: 'household', save: r => ({ request2: r.json.request.id }) },
    { path: '/api/requests', method: 'POST', body: { category: 'Medical', disaster: 'Fire', urgency: 'Medium', description: 'Medicine', contact: '09171234567', gpsAccuracy: 0.0000001 }, tab: 'household', save: r => ({ request3: r.json.request.id }) },
    { path: '/api/requests', tab: 'household' }, { path: '/api/requests', tab: 'official' }, { path: '/api/requests', tab: 'donor' }, { path: '/api/requests', tab: 'admin' },
    { path: () => `/api/requests/${id('request1')}/edit`, method: 'POST', body: { category: 'Food', disaster: 'Typhoon', urgency: 'Medium', description: 'Edited', contact: '09171234567' }, tab: 'household' },
    { path: () => `/api/requests/${id('request1')}/edit`, method: 'POST', body: {}, tab: 'official' },
    { path: '/api/requests/REQ-missing/edit', method: 'POST', body: {}, tab: 'household' },
    { path: () => `/api/requests/${id('request1')}/messages`, tab: 'household' },
    // Pledges and general donations
    { path: '/api/donations/eligible-barangays', tab: 'donor' }, { path: '/api/donations/eligible-barangays', tab: 'household' },
    { path: '/api/donations', method: 'POST', body: () => ({ type: 'Items', amount: '-5 packs', requestId: id('request1') }), tab: 'donor' },
    { path: () => '/api/donations', method: 'POST', body: () => ({ type: 'Items', amount: '10 food packs', requestId: id('request1') }), tab: 'donor', save: r => ({ pledge1: r.json.donation.id }) },
    { path: () => '/api/donations', method: 'POST', body: () => ({ type: 'Items', amount: 'again', requestId: id('request1') }), tab: 'donor' },
    { path: '/api/donations', method: 'POST', body: { type: 'Food', amount: '5 packs', barangay: 'Atlantis' }, tab: 'donor' },
    { path: '/api/donations', method: 'POST', body: { type: 'Food', amount: '5 packs', barangay: 'Tisa' }, tab: 'donor' },
    { path: '/api/donations', method: 'POST', body: { type: 'Water', amount: '20 gallons ₱500', barangay: 'Apas' }, tab: 'donor', save: r => ({ general1: r.json.donation.id }) },
    { path: '/api/donations', method: 'POST', body: { type: 'Food', amount: '7 boxes', barangay: 'Apas' }, tab: 'donor', save: r => ({ general2: r.json.donation.id }) },
    { path: () => `/api/donations/${id('general1')}/edit`, method: 'POST', body: { type: 'Water', amount: '25 gallons', barangay: 'Lahug' }, tab: 'donor' },
    { path: () => `/api/donations/${id('general1')}/edit`, method: 'POST', body: { type: 'Water', amount: '25 gallons', barangay: 'Tisa' }, tab: 'donor' },
    { path: () => `/api/donations/${id('pledge1')}/edit`, method: 'POST', body: { type: 'Water', amount: '25', barangay: 'Apas' }, tab: 'donor' },
    { path: () => `/api/donations/${id('general1')}/messages`, method: 'POST', body: { message: '  Hello barangay  ' }, tab: 'donor' },
    { path: () => `/api/donations/${id('general1')}/messages`, tab: 'official' },
    { path: () => `/api/donations/${id('general1')}/messages`, method: 'POST', body: { message: 'Thanks!' }, tab: 'official' },
    { path: () => `/api/donations/${id('general1')}/messages`, tab: 'household' },
    { path: () => `/api/donations/${id('general1')}/edit`, method: 'POST', body: { type: 'Water', amount: '25 gallons', barangay: 'Apas' }, tab: 'donor' },
    { path: () => `/api/donations/${id('general1')}/reject`, method: 'POST', body: {}, tab: 'official' },
    { path: () => `/api/donations/${id('general1')}/approve`, method: 'POST', body: {}, tab: 'official' },
    { path: () => `/api/donations/${id('general2')}/reject`, method: 'POST', body: { reason: 'Duplicate' }, tab: 'official' },
    { path: () => `/api/donations/${id('general1')}/approve`, method: 'POST', body: {}, tab: 'official' },
    { path: '/api/donations', tab: 'donor' }, { path: '/api/donations', tab: 'official' }, { path: '/api/donations', tab: 'household' }, { path: '/api/donations', tab: 'admin' },
    // Review, chat and fulfilment
    { path: () => `/api/requests/${id('request1')}/approve`, method: 'POST', body: {}, tab: 'household' },
    { path: () => `/api/requests/${id('request1')}/approve`, method: 'POST', body: {}, tab: 'official' },
    { path: () => `/api/requests/${id('request1')}/approve`, method: 'POST', body: {}, tab: 'official' },
    { path: () => `/api/requests/${id('request2')}/reject`, method: 'POST', body: { reason: '' }, tab: 'official' },
    { path: () => `/api/requests/${id('request2')}/reject`, method: 'POST', body: { reason: 'Duplicate request' }, tab: 'official' },
    { path: () => `/api/requests/${id('request3')}/approve`, method: 'POST', body: {}, tab: 'official' },
    { path: () => `/api/requests/${id('request1')}/messages`, method: 'POST', body: { message: 'x'.repeat(2001) }, tab: 'household' },
    { path: () => `/api/requests/${id('request1')}/messages`, method: 'POST', body: { message: 'When is pickup?' }, tab: 'household' },
    { path: () => `/api/requests/${id('request1')}/messages`, method: 'POST', body: { message: 'Tomorrow 9 AM.' }, tab: 'official' },
    { path: () => `/api/requests/${id('request1')}/messages`, tab: 'household' }, { path: () => `/api/requests/${id('request1')}/messages`, tab: 'donor' },
    { path: () => `/api/requests/${id('request2')}/messages`, tab: 'household' },
    { path: () => `/api/donations/${id('pledge1')}/messages`, method: 'POST', body: { message: 'Dropping off today' }, tab: 'donor' },
    { path: () => `/api/requests/${id('request3')}/fulfill`, method: 'POST', body: {}, tab: 'official' },
    { path: () => `/api/requests/${id('request1')}/fulfill`, method: 'POST', body: {}, tab: 'official' },
    { path: () => `/api/donations/${id('pledge1')}/cancel`, method: 'POST', body: {}, tab: 'donor' },
    { path: () => '/api/donations', method: 'POST', body: () => ({ type: 'Medical', amount: '3 kits', requestId: id('request3') }), tab: 'donor', save: r => ({ pledge2: r.json.donation.id }) },
    { path: () => `/api/donations/${id('pledge2')}/cancel`, method: 'POST', body: {}, tab: 'donor' },
    { path: () => '/api/donations', method: 'POST', body: () => ({ type: 'Shelter', amount: '1 tent', requestId: id('request3') }), tab: 'donor' },
    { advance: 49 * 3600000 },
    { path: '/api/auth/session', tab: 'donor' },
    ...['admin', 'official', 'household', 'donor'].map(name => ({ path: '/api/auth/login', method: 'POST', body: { email: `${name}@example.com`, password: PASSWORD }, tab: name })),
    { path: '/api/requests', tab: 'official' }, { path: '/api/donations', tab: 'donor' },
    { path: '/api/notifications', tab: 'household' }, { path: '/api/notifications', tab: 'official' }, { path: '/api/notifications', tab: 'donor' }, { path: '/api/notifications', tab: 'admin' },
    { path: '/api/notifications/NTF-missing/read', method: 'POST', body: {}, tab: 'donor' },
    { path: '/api/notifications/read-all', method: 'POST', body: {}, tab: 'donor' },
    { path: '/api/notifications', tab: 'donor' },
    // Location
    { path: '/api/location/reverse', method: 'POST', body: { latitude: '10', longitude: 123 }, tab: 'household' },
    { path: '/api/location/reverse', method: 'POST', body: { latitude: 10.3, longitude: 123.9 }, tab: 'household' },
    { path: '/api/location/reverse', method: 'POST', body: { latitude: 10.3, longitude: 123.9 }, tab: 'household' },
    { path: '/api/location/reverse', method: 'POST', body: { latitude: 10.31, longitude: 123.9 }, tab: 'household' },
    { path: '/api/location/reverse', method: 'POST', body: { latitude: 10.3, longitude: 123.9 }, tab: 'donor' },
    // Passwords and recovery
    { path: '/api/auth/change-password', method: 'POST', body: { currentPassword: 'nope-nope', newPassword: 'Another-pass-1!' }, tab: 'donor' },
    { path: '/api/auth/change-password', method: 'POST', body: { currentPassword: PASSWORD, newPassword: 'short' }, tab: 'donor' },
    { path: '/api/auth/change-password', method: 'POST', body: { currentPassword: PASSWORD, newPassword: 'Another-pass-1!' }, tab: 'donor' },
    { path: '/api/auth/forgot-password', method: 'POST', body: { email: 'not-an-email' } },
    { path: '/api/auth/forgot-password', method: 'POST', body: { email: 'donor@example.com' } },
    { path: '/api/auth/forgot-password', method: 'POST', body: { email: 'donor@example.com' } },
    { path: '/api/auth/forgot-password', method: 'POST', body: { email: 'missing@example.com' } },
    { wait: true },
    { path: '/api/auth/reset-password', method: 'POST', body: { email: 'donor@example.com', code: '12345', password: PASSWORD } },
    { path: '/api/auth/reset-password', method: 'POST', body: { email: 'donor@example.com', code: '000000', password: 'short' } },
    { path: '/api/auth/reset-password', method: 'POST', body: { email: 'donor@example.com', code: 'MAIL', password: PASSWORD }, tab: 'donor' },
    { path: '/api/auth/session', tab: 'donor' },
    { path: '/api/auth/logout', method: 'POST', body: {}, tab: 'admin' },
    { path: '/api/auth/session', tab: 'admin' },
  ];
}

const TAB = name => createHash('sha256').update(name).digest('hex').slice(0, 32);

async function runSession(server) {
  const ids = {};
  const jar = new Map();
  const transcript = [];
  for (const step of steps(ids)) {
    if (step.advance) { server.advance(step.advance); continue; }
    if (step.wait) { for (let i = 0; i < 100 && server.mail.length < 1; i++) await new Promise(done => setTimeout(done, 20)); continue; }
    const resolved = { ...step, path: typeof step.path === 'function' ? step.path() : step.path, body: typeof step.body === 'function' ? step.body() : step.body };
    if (resolved.body && typeof resolved.body === 'object' && !Buffer.isBuffer(resolved.body)) {
      resolved.body = JSON.parse(JSON.stringify(resolved.body).replace(/"MAIL"/, JSON.stringify(server.mail.at(-1)?.code || '')));
    }
    if (step.tab) resolved.headers = { ...(step.headers || {}), 'X-Ayuda-Tab': TAB(step.tab) };
    const response = await call(server, jar, resolved);
    if (step.save) { try { Object.assign(ids, step.save(response)); } catch { throw new Error(`Step failed: ${resolved.path} -> ${response.status} ${response.bytes.toString().slice(0, 200)}`); } }
    transcript.push({ label: `${resolved.method || 'GET'} ${resolved.path}${step.tab ? ` [${step.tab}]` : ''}`, ...response });
    server.advance(1000);
  }
  return transcript;
}

function normaliser() {
  const map = new Map();
  const counters = {};
  const token = (kind, value) => {
    if (!map.has(value)) { counters[kind] = (counters[kind] || 0) + 1; map.set(value, `<${kind}${counters[kind]}>`); }
    return map.get(value);
  };
  return text => text
    .replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/g, value => token('uuid', value))
    .replace(/brg_[0-9a-f]{32}/g, value => token('brg', value))
    .replace(/(ayudaSession(?:_[0-9a-f]{32})?=)[0-9a-f]{64}/g, (_, name) => `${name}<token>`)
    .replace(/Expires=[^;]+GMT(?=; HttpOnly)(?<!1970 00:00:00 GMT)/g, 'Expires=<wall clock>');
}

const VOLATILE = new Set(['date', 'connection', 'keep-alive', 'transfer-encoding']);

function etagFor(bytes) {
  if (!bytes.length) return 'W/"0-2jmj7l5rSw0yVb/vlWAYkK/YBwk"';
  return `W/"${bytes.length.toString(16)}-${createHash('sha1').update(bytes).digest('base64').slice(0, 27)}"`;
}

(async () => {
  const original = await start(createOriginal, 'node');
  const port = await start(createPort, 'cs');
  let a, b;
  try {
    a = await runSession(original);
    b = await runSession(port);
  } finally {
    await original.stop();
    await port.stop();
  }
  const normA = normaliser(), normB = normaliser();
  const differences = [];
  let identicalBytes = 0;
  const transportOnly = new Set();
  for (let i = 0; i < a.length; i++) {
    const x = a[i], y = b[i];
    const problems = [];
    if (x.status !== y.status) problems.push(`status ${x.status} vs ${y.status}`);
    const bodyX = normA(x.bytes.toString('latin1')), bodyY = normB(y.bytes.toString('latin1'));
    if (bodyX !== bodyY) problems.push(`body differs:\n      node: ${bodyX.slice(0, 300)}\n      c#:   ${bodyY.slice(0, 300)}`);
    else if (Buffer.compare(x.bytes, y.bytes) === 0) identicalBytes++;
    const headers = list => {
      const out = new Map();
      for (const [name, value] of list) {
        if (VOLATILE.has(name)) continue;
        if (name === 'set-cookie' && out.has('set-cookie')) continue; // fetch reports cookies twice (joined + getSetCookie)
        out.set(name, value);
      }
      return out;
    };
    const hx = headers(x.headers), hy = headers(y.headers);
    for (const name of new Set([...hx.keys(), ...hy.keys()])) {
      let vx = hx.get(name), vy = hy.get(name);
      if (name === 'etag' && vx !== vy) {
        // Same normalised body but different ids: each ETag must match the etag package formula for its own body.
        const ownX = vx === etagFor(x.bytes) || /^W\/"[0-9a-f]+-[0-9a-f]+"$/.test(vx || '');
        const ownY = vy === etagFor(y.bytes) || /^W\/"[0-9a-f]+-[0-9a-f]+"$/.test(vy || '');
        if (bodyX === bodyY && ownX && ownY) continue;
      }
      if (vx !== undefined) vx = normA(vx);
      if (vy !== undefined) vy = normB(vy);
      if (vx !== vy) problems.push(`header ${name}: ${JSON.stringify(vx)} vs ${JSON.stringify(vy)}`);
    }
    for (const name of ['connection', 'keep-alive']) {
      if (x.headers.some(([n]) => n === name) !== y.headers.some(([n]) => n === name)) transportOnly.add(name);
    }
    if (process.env.CONTRACT_DUMP && x.label.includes(process.env.CONTRACT_DUMP)) console.log(`--- ${x.label}\n node ${x.status} ${bodyX.slice(0, 700)}\n c#   ${y.status} ${bodyY.slice(0, 700)}\n headers node ${JSON.stringify([...hx])}\n headers c#   ${JSON.stringify([...hy])}`);
    if (problems.length) differences.push(`${i + 1}. ${x.label}\n    ${problems.join('\n    ')}`);
  }
  console.log(`Compared ${a.length} responses: ${a.length - differences.length} identical after id normalisation (${identicalBytes} byte-for-byte), ${differences.length} different.`);
  if (transportOnly.size) console.log(`Transport-level headers present only on one side (ignored): ${[...transportOnly].join(', ')}`);
  for (const difference of differences) console.log(difference);
  process.exitCode = differences.length ? 1 : 0;
})().catch(error => { console.error(error); process.exitCode = 2; });
