'use strict';
// Locates the compiled ASP.NET Core server. Override with AYUDA_DLL.
const path = require('node:path');
const fs = require('node:fs');
function serverDll() {
  if (process.env.AYUDA_DLL) return process.env.AYUDA_DLL;
  for (const configuration of ['Debug', 'Release']) {
    const candidate = path.resolve(__dirname, '../../../src/Ayuda.Web/bin', configuration, 'net10.0/Ayuda.Web.dll');
    if (fs.existsSync(candidate)) return candidate;
  }
  throw new Error('Build src/Ayuda.Web first (dotnet build) or set AYUDA_DLL.');
}
// Start from a clean environment so local secrets or SMTP settings never leak into a test run.
function baseEnvironment(extra) {
  const keep = ['PATH', 'HOME', 'DOTNET_ROOT', 'TMPDIR', 'TEMP', 'TMP', 'SystemRoot', 'USERPROFILE', 'APPDATA', 'LOCALAPPDATA', 'ProgramFiles', 'ProgramData', 'DOTNET_CLI_HOME'];
  const env = {};
  for (const key of keep.concat('AYUDA_TEST_DETERMINISTIC_IDS')) if (process.env[key] !== undefined) env[key] = process.env[key];
  return { ...env, DOTNET_NOLOGO: '1', AYUDA_TEST_HOOKS: '1', ...extra };
}
module.exports = { serverDll, baseEnvironment };
