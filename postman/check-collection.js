#!/usr/bin/env node
// Offline checks for the Postman collection (no network, no secrets):
//  1. the JSON parses,
//  2. every script (pre-request and test) is valid JavaScript,
//  3. every operation (method + path) of openapi/v1.yaml has at least one request,
//  4. no obvious secret material (JWT-looking strings, non-empty secret variables).
// Usage: node postman/check-collection.js        Exit code 1 on any failure.
'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const root = path.resolve(__dirname, '..');
const collection = JSON.parse(fs.readFileSync(path.join(root, 'postman', 'ConfigurationService.postman_collection.json'), 'utf8'));
const yaml = fs.readFileSync(path.join(root, 'openapi', 'v1.yaml'), 'utf8').split(/\r?\n/);
let failures = 0;
const fail = (m) => { failures++; console.log('FAIL ' + m); };
const ok = (m) => console.log('PASS ' + m);

// --- 2. scripts
let scripts = 0, requests = 0;
const reqs = [];
for (const ev of collection.event || []) {
  scripts++;
  try { new vm.Script('(function(){' + ev.script.exec.join('\n') + '\n})', { filename: 'collection' }); }
  catch (e) { fail('script syntax in the collection (' + ev.listen + '): ' + e.message); }
}
(function walk(items, trail) {
  for (const it of items) {
    const where = trail.concat(it.name).join(' > ');
    if (it.item) walk(it.item, trail.concat(it.name));
    if (it.request) { requests++; reqs.push({ where, method: it.request.method, url: it.request.url }); }
    for (const ev of it.event || []) {
      scripts++;
      try { new vm.Script('(function(){' + ev.script.exec.join('\n') + '\n})', { filename: where }); }
      catch (e) { fail('script syntax in "' + where + '" (' + ev.listen + '): ' + e.message); }
    }
  }
})(collection.item, []);
ok(requests + ' requests, ' + scripts + ' scripts parsed');

// --- 3. openapi coverage
const norm = (p) => p.replace(/\?.*$/, '').replace(/\{\{[^}]+\}\}|\{[^}]+\}/g, '{}').replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, '{}');
const ops = [];
let cur = null, inPaths = false;
for (const line of yaml) {
  if (/^paths:/.test(line)) { inPaths = true; continue; }
  if (inPaths && /^\S/.test(line)) inPaths = false;
  if (!inPaths) continue;
  let m = line.match(/^  (\/\S+):\s*$/);
  if (m) { cur = m[1]; continue; }
  m = line.match(/^    (get|post|put|patch|delete):\s*$/);
  if (m && cur) ops.push(m[1].toUpperCase() + ' ' + norm(cur));
}
const have = new Set(reqs.map((r) => {
  const raw = typeof r.url === 'string' ? r.url : r.url.raw;
  return r.method + ' ' + norm(raw.replace(/^\{\{(baseUrl|opsUrl)\}\}/, ''));
}));
const missing = ops.filter((o) => !have.has(o));
if (ops.length === 0) fail('no operations found in openapi/v1.yaml');
else if (missing.length) missing.forEach((o) => fail('operation not covered by the collection: ' + o));
else ok('all ' + ops.length + ' openapi operations are covered');

// --- 4. secrets
const text = fs.readFileSync(path.join(root, 'postman', 'ConfigurationService.postman_collection.json'), 'utf8');
if (/eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\./.test(text)) fail('a JWT-looking string is in the collection');
else ok('no JWT-looking strings');
for (const v of collection.variable || []) if (v.value) fail('collection variable "' + v.key + '" has a stored value');
for (const f of ['ConfigurationService.local.postman_environment.json']) {
  const env = JSON.parse(fs.readFileSync(path.join(root, 'postman', f), 'utf8'));
  for (const v of env.values) if (v.type === 'secret' && v.value) fail('secret value stored in ' + f + ': ' + v.key);
}
if (failures === 0) ok('no stored secrets in collection variables or the shared environment');

console.log(failures === 0 ? 'RESULT PASS' : 'RESULT FAIL (' + failures + ')');
process.exit(failures === 0 ? 0 : 1);
