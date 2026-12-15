const assert = require('node:assert/strict');
const { mkdtemp, rm } = require('node:fs/promises');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const test = require('node:test');
const { DatabaseSync } = require('node:sqlite');
const { openDatabase } = require('../server/database.cjs');
const { REQUEST_STATUS_ID, DONATION_STATUS_ID } = require('../server/statuses.cjs');

test('legacy donation barangay names migrate to foreign keys without losing conversations', async t => {
  const directory = await mkdtemp(join(tmpdir(), 'ayuda-donation-barangay-'));
  const databasePath = join(directory, 'legacy.sqlite');
  let db = null;
  t.after(async () => {
    if (db) db.close();
    await rm(directory, { recursive: true, force: true });
  });

  const legacyDb = new DatabaseSync(databasePath);
  legacyDb.exec(`
    CREATE TABLE users (
      id TEXT PRIMARY KEY,
      email TEXT NOT NULL UNIQUE,
      password_hash TEXT NOT NULL,
      profile TEXT NOT NULL
    );
    CREATE TABLE donations (
      id TEXT PRIMARY KEY,
      donor_id TEXT NOT NULL,
      request_id TEXT,
      donor TEXT NOT NULL,
      barangay TEXT NOT NULL,
      type TEXT NOT NULL,
      amount TEXT NOT NULL,
      status TEXT NOT NULL,
      created_at TEXT NOT NULL,
      expires_at TEXT,
      reviewed_by TEXT,
      reviewed_by_id TEXT,
      approved_at TEXT,
      rejected_at TEXT,
      rejection_reason TEXT,
      completed_at TEXT,
      cancelled_at TEXT,
      expired_at TEXT
    );
    CREATE TABLE donation_messages (
      id TEXT PRIMARY KEY,
      donation_id TEXT NOT NULL REFERENCES donations(id) ON DELETE CASCADE,
      sender_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
      sender_name TEXT NOT NULL,
      sender_role TEXT NOT NULL,
      message TEXT NOT NULL,
      created_at TEXT NOT NULL
    );
  `);
  legacyDb.prepare('INSERT INTO users (id, email, password_hash, profile) VALUES (?, ?, ?, ?)')
    .run('donor-1', 'donor@example.com', 'unused', JSON.stringify({ role: 'DONOR', status: 'APPROVED' }));
  legacyDb.prepare(`INSERT INTO donations
    (id, donor_id, donor, barangay, type, amount, status, created_at)
    VALUES (?, ?, ?, ?, ?, ?, ?, ?)`)
    .run('donation-1', 'donor-1', 'Legacy Donor', 'Lahug', 'Food', '10 packs', 'Approved', '2026-09-22T10:00:00.000Z');
  legacyDb.prepare(`INSERT INTO donation_messages
    (id, donation_id, sender_id, sender_name, sender_role, message, created_at)
    VALUES (?, ?, ?, ?, ?, ?, ?)`)
    .run('message-1', 'donation-1', 'donor-1', 'Legacy Donor', 'DONOR', 'Hello', '2026-09-22T10:01:00.000Z');
  legacyDb.close();

  db = openDatabase(databasePath);
  const donation = db.prepare(`SELECT donations.barangay_id, barangays.name AS barangay
    FROM donations JOIN barangays ON barangays.id = donations.barangay_id
    WHERE donations.id = ?`).get('donation-1');
  assert.equal(donation.barangay, 'Lahug');
  assert.match(donation.barangay_id, /^brg_[a-f0-9]{32}$/);
  assert.equal(db.prepare('SELECT status_id FROM donations WHERE id = ?').get('donation-1').status_id, DONATION_STATUS_ID.Approved);
  assert.equal(db.prepare("SELECT name FROM pragma_table_info('donations') WHERE name = 'status'").get(), undefined);
  assert.equal(db.prepare('SELECT COUNT(*) AS count FROM donation_messages WHERE donation_id = ?').get('donation-1').count, 1);
  assert.equal(db.prepare("SELECT name FROM pragma_table_info('donations') WHERE name = 'barangay'").get(), undefined);
  assert.ok(db.prepare("SELECT name FROM pragma_table_info('donations') WHERE name = 'barangay_id'").get());
  assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(), []);
});

test('readable barangay IDs migrate to opaque IDs and update donation foreign keys', async t => {
  const directory = await mkdtemp(join(tmpdir(), 'ayuda-opaque-barangay-'));
  const databasePath = join(directory, 'current.sqlite');
  let db = openDatabase(databasePath);
  t.after(async () => {
    if (db) db.close();
    await rm(directory, { recursive: true, force: true });
  });

  db.prepare('INSERT INTO users (id, email, password_hash, profile) VALUES (?, ?, ?, ?)')
    .run('donor-1', 'donor@example.com', 'unused', JSON.stringify({ role: 'DONOR', status: 'APPROVED' }));
  db.exec('PRAGMA foreign_keys = OFF;');
  db.prepare('UPDATE barangays SET id = ? WHERE name = ?').run('BRG-BANILAD', 'Banilad');
  db.exec('PRAGMA foreign_keys = ON;');
  db.prepare(`INSERT INTO donations
    (id, donor_id, donor, barangay_id, type, amount, status_id, created_at)
    VALUES (?, ?, ?, ?, ?, ?, ?, ?)`)
    .run('donation-1', 'donor-1', 'Test Donor', 'BRG-BANILAD', 'Food', '10 packs', DONATION_STATUS_ID.Approved, '2026-09-22T10:00:00.000Z');
  db.close();
  db = null;

  db = openDatabase(databasePath);
  const donation = db.prepare(`SELECT donations.barangay_id, barangays.name AS barangay
    FROM donations JOIN barangays ON barangays.id = donations.barangay_id
    WHERE donations.id = ?`).get('donation-1');
  assert.equal(donation.barangay, 'Banilad');
  assert.match(donation.barangay_id, /^brg_[a-f0-9]{32}$/);
  assert.notEqual(donation.barangay_id, 'BRG-BANILAD');
  assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(), []);
});

test('legacy request barangay names migrate to foreign keys and preserve dependent records', async t => {
  const directory = await mkdtemp(join(tmpdir(), 'ayuda-request-barangay-'));
  const databasePath = join(directory, 'legacy.sqlite');
  let db = null;
  t.after(async () => {
    if (db) db.close();
    await rm(directory, { recursive: true, force: true });
  });

  const legacyDb = new DatabaseSync(databasePath);
  legacyDb.exec(`
    CREATE TABLE users (
      id TEXT PRIMARY KEY,
      email TEXT NOT NULL UNIQUE,
      password_hash TEXT NOT NULL,
      profile TEXT NOT NULL
    );
    CREATE TABLE requests (
      id TEXT PRIMARY KEY,
      household_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
      household TEXT NOT NULL,
      barangay TEXT NOT NULL,
      contact TEXT,
      category TEXT NOT NULL,
      disaster TEXT NOT NULL,
      urgency TEXT NOT NULL,
      description TEXT NOT NULL,
      status TEXT NOT NULL,
      location TEXT DEFAULT '',
      gps TEXT DEFAULT '',
      gps_accuracy REAL,
      gps_captured_at TEXT,
      photos TEXT NOT NULL DEFAULT '[]',
      rejection_reason TEXT,
      approved_at TEXT,
      approved_by TEXT,
      reviewed_by TEXT,
      pledged_at TEXT,
      pledged_by TEXT,
      fulfilled_at TEXT,
      fulfilled_by_id TEXT,
      created_at TEXT NOT NULL,
      updated_at TEXT NOT NULL
    );
    CREATE TABLE request_messages (
      id TEXT PRIMARY KEY,
      request_id TEXT NOT NULL REFERENCES requests(id) ON DELETE CASCADE,
      sender_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
      sender_name TEXT NOT NULL,
      sender_role TEXT NOT NULL,
      message TEXT NOT NULL,
      created_at TEXT NOT NULL
    );
    CREATE TABLE donations (
      id TEXT PRIMARY KEY,
      donor_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
      request_id TEXT REFERENCES requests(id) ON DELETE CASCADE,
      donor TEXT NOT NULL,
      barangay TEXT NOT NULL,
      type TEXT NOT NULL,
      amount TEXT NOT NULL,
      status TEXT NOT NULL,
      created_at TEXT NOT NULL,
      expires_at TEXT,
      reviewed_by TEXT,
      reviewed_by_id TEXT,
      approved_at TEXT,
      rejected_at TEXT,
      rejection_reason TEXT,
      completed_at TEXT,
      cancelled_at TEXT,
      expired_at TEXT
    );
    CREATE TABLE donation_messages (
      id TEXT PRIMARY KEY,
      donation_id TEXT NOT NULL REFERENCES donations(id) ON DELETE CASCADE,
      sender_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
      sender_name TEXT NOT NULL,
      sender_role TEXT NOT NULL,
      message TEXT NOT NULL,
      created_at TEXT NOT NULL
    );
  `);
  const insertUser = legacyDb.prepare('INSERT INTO users (id, email, password_hash, profile) VALUES (?, ?, ?, ?)');
  insertUser.run('household-1', 'household@example.com', 'unused', JSON.stringify({ role: 'HOUSEHOLD', status: 'APPROVED' }));
  insertUser.run('donor-1', 'donor@example.com', 'unused', JSON.stringify({ role: 'DONOR', status: 'APPROVED' }));
  legacyDb.prepare(`INSERT INTO requests
    (id, household_id, household, barangay, category, disaster, urgency, description, status, created_at, updated_at)
    VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`)
    .run('request-1', 'household-1', 'Legacy Household', 'Lahug', 'Food', 'Flood', 'Urgent', 'Need food', 'Approved', '2026-09-22T10:00:00.000Z', '2026-09-22T10:00:00.000Z');
  legacyDb.prepare(`INSERT INTO request_messages
    (id, request_id, sender_id, sender_name, sender_role, message, created_at)
    VALUES (?, ?, ?, ?, ?, ?, ?)`)
    .run('request-message-1', 'request-1', 'household-1', 'Legacy Household', 'HOUSEHOLD', 'Hello', '2026-09-22T10:01:00.000Z');
  legacyDb.prepare(`INSERT INTO donations
    (id, donor_id, request_id, donor, barangay, type, amount, status, created_at)
    VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)`)
    .run('donation-1', 'donor-1', 'request-1', 'Legacy Donor', 'Lahug', 'Food', '10 packs', 'Reserved', '2026-09-22T10:02:00.000Z');
  legacyDb.prepare(`INSERT INTO donation_messages
    (id, donation_id, sender_id, sender_name, sender_role, message, created_at)
    VALUES (?, ?, ?, ?, ?, ?, ?)`)
    .run('donation-message-1', 'donation-1', 'donor-1', 'Legacy Donor', 'DONOR', 'Thank you', '2026-09-22T10:03:00.000Z');
  legacyDb.close();

  db = openDatabase(databasePath);
  const request = db.prepare(`SELECT requests.barangay_id, barangays.name AS barangay
    FROM requests JOIN barangays ON barangays.id = requests.barangay_id
    WHERE requests.id = ?`).get('request-1');
  const donation = db.prepare('SELECT request_id FROM donations WHERE id = ?').get('donation-1');
  assert.equal(request.barangay, 'Lahug');
  assert.match(request.barangay_id, /^brg_[a-f0-9]{32}$/);
  assert.equal(db.prepare('SELECT status_id FROM requests WHERE id = ?').get('request-1').status_id, REQUEST_STATUS_ID.Approved);
  assert.equal(db.prepare('SELECT status_id FROM donations WHERE id = ?').get('donation-1').status_id, DONATION_STATUS_ID.Reserved);
  assert.equal(donation.request_id, 'request-1');
  assert.equal(db.prepare('SELECT COUNT(*) AS count FROM request_messages WHERE request_id = ?').get('request-1').count, 1);
  assert.equal(db.prepare('SELECT COUNT(*) AS count FROM donation_messages WHERE donation_id = ?').get('donation-1').count, 1);
  assert.equal(db.prepare("SELECT name FROM pragma_table_info('requests') WHERE name = 'barangay'").get(), undefined);
  assert.equal(db.prepare("SELECT name FROM pragma_table_info('requests') WHERE name = 'status'").get(), undefined);
  assert.ok(db.prepare("SELECT name FROM pragma_table_info('requests') WHERE name = 'barangay_id'").get());
  assert.ok(db.prepare("SELECT name FROM pragma_table_info('requests') WHERE name = 'status_id'").get());
  assert.deepEqual(db.prepare('PRAGMA foreign_key_check').all(), []);
});
