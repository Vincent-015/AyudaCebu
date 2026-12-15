'use strict';
// Starts the ORIGINAL Express server and the C# server side by side with deterministic ids and a frozen clock,
// seeds the same data into both through the API, writes their URLs to pair.json and keeps running.
// Usage: node serve-pair.cjs "<original AYUDA 2.0 folder>"
const crypto = require('node:crypto');
const { mkdtempSync, writeFileSync } = require('node:fs');
const { tmpdir } = require('node:os');
const { join, resolve } = require('node:path');

let counter = 0;
crypto.randomUUID = () => `00000000-0000-4000-8000-${(++counter).toString(16).padStart(12, '0')}`;
process.env.AYUDA_TEST_DETERMINISTIC_IDS = '1';
const original = resolve(process.argv[2]);
const { createApp: createOriginal } = require(join(original, 'server/app.cjs'));
const { createApp: createPort } = require(join(__dirname, '../node-compat/server/app.cjs'));

const PASSWORD = 'Visual-password-1!';
const PNG = 'data:image/png;base64,iVBORw0KGgo=';
const T0 = Date.UTC(2026, 10, 27, 1, 0, 0);

async function serve(create, name, port) {
  let now = T0;
  const backend = await create({
    databasePath: join(mkdtempSync(join(tmpdir(), `ayuda-visual-${name}-`)), 'visual.sqlite'),
    clock: () => now, appOrigin: `http://localhost:${port}`, port, otpSecret: 'v'.repeat(64),
    admin: { name: 'DSWS Administrator', email: 'admin@example.com', password: PASSWORD },
    mailer: { configured: true, async sendRecoveryCode() {} }, logger: { error() {} },
  });
  const server = backend.app.listen(port, '127.0.0.1');
  await new Promise(done => server.once('listening', done));
  // The browser must use the configured APP_ORIGIN, or the server rightly rejects its POSTs as cross-origin.
  return { backend, base: `http://localhost:${port}`, tick() { now += 60000; } };
}

async function seed(target) {
  const jars = {};
  async function api(who, path, body) {
    const response = await fetch(target.base + path, {
      method: body ? 'POST' : 'GET',
      headers: { 'Content-Type': 'application/json', ...(jars[who] ? { Cookie: jars[who] } : {}) },
      body: body ? JSON.stringify(body) : undefined,
    });
    const cookie = response.headers.get('set-cookie');
    if (cookie) jars[who] = cookie.split(';')[0];
    const data = await response.json();
    target.tick();
    if (!response.ok) throw new Error(`${path}: ${response.status} ${JSON.stringify(data)}`);
    return data;
  }
  const login = who => api(who, '/api/auth/login', { email: `${who}@example.com`, password: PASSWORD });
  await login('admin');
  const official = (await api('anon', '/api/auth/register', { role: 'BARANGAY_OFFICIAL', name: 'Maria Santos', email: 'official@example.com', password: PASSWORD, barangay: 'Apas', contact: '09171234567' })).user;
  await api('anon', '/api/auth/register', { role: 'BARANGAY_OFFICIAL', name: 'Pedro Reyes', email: 'pending-official@example.com', password: PASSWORD, barangay: 'Tisa', contact: '09179876543' });
  await api('admin', `/api/accounts/${official.id}/approve`, {});
  await api('admin', '/api/accounts/officials', { name: 'Ana Lim', email: 'lahug@example.com', password: PASSWORD, barangay: 'Lahug', contact: '09170001111' });
  const household = (await api('anon', '/api/auth/register', { role: 'HOUSEHOLD', name: 'Juan Dela Cruz', email: 'household@example.com', password: PASSWORD, barangay: 'Apas', contact: '09171112222', residencyProof: PNG })).user;
  await api('anon', '/api/auth/register', { role: 'HOUSEHOLD', name: 'Rosa Bautista', email: 'pending@example.com', password: PASSWORD, barangay: 'Apas', contact: '09173334444', residencyProof: PNG });
  await api('anon', '/api/auth/register', { role: 'DONOR', name: 'Cebu Relief Foundation', email: 'donor@example.com', password: PASSWORD });
  await login('official');
  await api('official', `/api/accounts/${household.id}/approve`, {});
  await login('household');
  await login('donor');
  const photo = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==';
  const food = (await api('household', '/api/requests', { category: 'Food', disaster: 'Typhoon', urgency: 'Urgent', description: 'Our family of five needs rice and canned goods after the typhoon.', contact: '09171112222', location: 'Near Apas Barangay Hall', photos: [photo] })).request;
  const water = (await api('household', '/api/requests', { category: 'Water', disaster: 'Flood', urgency: 'Medium', description: 'Drinking water for one week.', contact: '09171112222', location: '10.336000, 123.903000', gps: '10.336000, 123.903000' })).request;
  const medical = (await api('household', '/api/requests', { category: 'Medical', disaster: 'Fire', urgency: 'Low', description: 'First-aid supplies for minor burns.', contact: '09171112222' })).request;
  const shelter = (await api('household', '/api/requests', { category: 'Shelter', disaster: 'Earthquake', urgency: 'Urgent', description: 'Tarpaulins and tents for temporary shelter.', contact: '09171112222' })).request;
  await api('household', '/api/requests', { category: 'Utility', disaster: 'Other', urgency: 'Low', description: 'Portable lamps during the power outage.', contact: '09171112222' });
  await api('official', `/api/requests/${food.id}/approve`, {});
  await api('official', `/api/requests/${medical.id}/reject`, { reason: 'Please submit a clearer photo of the injury.' });
  await api('official', `/api/requests/${shelter.id}/approve`, {});
  await api('donor', '/api/donations', { requestId: food.id, type: 'Items', amount: '10 food packs' });
  await api('donor', '/api/donations', { requestId: water.id, type: 'Other', amount: '20 gallons of water' });
  const shelterPledge = (await api('donor', '/api/donations', { requestId: shelter.id, type: 'Shelter', amount: '3 tents' })).donation;
  await api('official', `/api/requests/${shelter.id}/fulfill`, {});
  const general = (await api('donor', '/api/donations', { type: 'Food', amount: '50 rice packs', barangay: 'Apas' })).donation;
  await api('donor', '/api/donations', { type: 'Water', amount: '100 water bottles', barangay: 'Lahug' });
  await api('official', `/api/donations/${general.id}/approve`, {});
  await api('household', `/api/requests/${food.id}/messages`, { message: 'Thank you! When can we pick up the food packs?' });
  await api('official', `/api/requests/${food.id}/messages`, { message: 'Tomorrow at 9 AM at the barangay hall.' });
  await api('donor', `/api/donations/${shelterPledge.id}/messages`, { message: 'The tents are ready for delivery.' });
  await api('official', `/api/donations/${shelterPledge.id}/messages`, { message: 'Received, salamat!' });
  return { food: food.id, water: water.id, general: general.id };
}

(async () => {
  const node = await serve(createOriginal, 'node', 4101);
  const nodeIds = await seed(node);
  counter = 0; // the C# process has its own sequence; reset ours so ids printed below line up
  const cs = await serve(createPort, 'cs', 4102);
  const csIds = await seed(cs);
  const pair = { node: node.base, cs: cs.base, password: PASSWORD, browserTime: T0 + 80 * 3600000, ids: nodeIds, csIds };
  writeFileSync(join(__dirname, 'pair.json'), JSON.stringify(pair, null, 2));
  console.log('READY', JSON.stringify(pair));
  const stop = async () => { await node.backend.close(); await cs.backend.close(); process.exit(0); };
  process.on('SIGTERM', stop);
  process.on('SIGINT', stop);
})().catch(error => { console.error(error); process.exit(1); });
