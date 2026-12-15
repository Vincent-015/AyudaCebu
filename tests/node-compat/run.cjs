'use strict';
// Cross-platform runner: the ORIGINAL backend test files (verbatim in ./tests) against the compiled C# server.
// The four module-level geocoder tests are skipped here because they are ported to xUnit (GeocoderTests.cs).
const { spawnSync } = require('node:child_process');
const { readdirSync } = require('node:fs');
const { join } = require('node:path');
const files = readdirSync(join(__dirname, 'tests')).filter(name => name.endsWith('.test.cjs')).map(name => join('tests', name));
const result = spawnSync(process.execPath, ['--test', '--test-concurrency=4',
  '--test-skip-pattern=address length is bounded|the provider cache expires|closing the geocoder immediately|separate app geocoders share',
  ...files, ...process.argv.slice(2)], { cwd: __dirname, stdio: 'inherit' });
process.exit(result.status ?? 1);
