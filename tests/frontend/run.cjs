'use strict';
// The original front-end tests (verbatim in ./tests) load ../script.js and ../report-pdf.js.
// Copy the served files from wwwroot next to them, install jsPDF once, then run node --test.
const { copyFileSync, existsSync } = require('node:fs');
const { join } = require('node:path');
const { spawnSync } = require('node:child_process');
const wwwroot = join(__dirname, '../../src/Ayuda.Web/wwwroot');
for (const file of ['script.js', 'report-pdf.js']) copyFileSync(join(wwwroot, file), join(__dirname, file));
if (!existsSync(join(__dirname, 'node_modules/jspdf'))) {
  const install = spawnSync(process.platform === 'win32' ? 'npm.cmd' : 'npm', ['install', '--no-audit', '--no-fund'], { cwd: __dirname, stdio: 'inherit', shell: process.platform === 'win32' });
  if (install.status !== 0) process.exit(install.status || 1);
}
const result = spawnSync(process.execPath, ['--test', 'tests/donor-consolidation.test.cjs', 'tests/report.test.cjs'], { cwd: __dirname, stdio: 'inherit' });
process.exit(result.status ?? 1);
