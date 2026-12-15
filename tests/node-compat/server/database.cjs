'use strict';
// Test adapter: openDatabase() runs the C# schema/migration code (Ayuda.Data.Database.Open) on the file,
// then returns a node:sqlite handle so the original assertions can inspect the result.
const { spawnSync } = require('node:child_process');
const { resolve } = require('node:path');
const { DatabaseSync } = require('node:sqlite');
const { serverDll, baseEnvironment } = require('./locate.cjs');

function openDatabase(filename) {
  const file = resolve(filename);
  const result = spawnSync('dotnet', [serverDll()], { env: baseEnvironment({ AYUDA_TEST_MIGRATE_ONLY: file }), encoding: 'utf8' });
  if (result.status !== 0) throw new Error((result.stderr || result.stdout || 'Migration failed').trim());
  const db = new DatabaseSync(file);
  db.exec('PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;');
  return db;
}

module.exports = { openDatabase };
