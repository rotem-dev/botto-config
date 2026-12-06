// Validates every openapi/examples/*.json file against its schema in openapi/v1.yaml.
import { readFile, readdir } from 'node:fs/promises';
import Ajv2020 from 'ajv/dist/2020.js';
import addFormats from 'ajv-formats';
import { parse } from 'yaml';

const root = new URL('../../../openapi/', import.meta.url);

/** Which component schema describes each example. A new example must be added here, or the check fails. */
const schemaByExample = {
  'administrator.json': 'Me',
  'applications.json': 'ApplicationList',
  'change-set-created.json': 'ChangeSetResult',
  'conflict-409.json': 'Problem',
  'consumer-snapshot.json': 'Snapshot',
  'forbidden-403.json': 'Problem',
  'history-administrator.json': 'HistoryPage',
  'history-partial.json': 'HistoryPage',
  'key-definitions.json': 'DefinitionList',
  'name-collision-422.json': 'Problem',
  'pair-editor.json': 'Me',
  'registry-409.json': 'Problem',
  'registry-422.json': 'Problem',
  'registry-change.json': 'RegistryChange',
  'registry-service-account.json': 'RegistryServiceAccount',
  'registry-tenant.json': 'RegistryTenant',
  'rollback-commit.json': 'RollbackResult',
  'rollback-ineligible-422.json': 'Problem',
  'rollback-preview.json': 'RollbackResult',
  'settings-administrator.json': 'SettingList',
  'settings-pair-editor.json': 'SettingList',
  'settings-shared-editor.json': 'SettingList',
  'shared-editor.json': 'Me',
  'shared-grants.json': 'GrantList',
  'sync-status.json': 'SyncStatus',
  'tenants.json': 'TenantList',
  'validation-422.json': 'Problem',
};

const contract = parse(await readFile(new URL('v1.yaml', root), 'utf8'));
const ajv = new Ajv2020({ strict: false, allErrors: true });
addFormats(ajv);
ajv.addSchema({ $id: 'contract', components: contract.components });

const files = (await readdir(new URL('examples/', root))).filter((f) => f.endsWith('.json')).sort();
let failures = 0;
for (const file of files) {
  const name = schemaByExample[file];
  if (!name) {
    console.error(`${file}: no schema is mapped in scripts/check-examples.mjs`);
    failures++;
    continue;
  }
  const validate = ajv.getSchema(`contract#/components/schemas/${name}`);
  if (!validate) throw new Error(`Schema ${name} is not in the contract.`);
  const data = JSON.parse(await readFile(new URL(`examples/${file}`, root), 'utf8'));
  if (!validate(data)) {
    console.error(`${file} does not match ${name}:\n${ajv.errorsText(validate.errors, { separator: '\n' })}`);
    failures++;
  }
}
for (const file of Object.keys(schemaByExample)) {
  if (!files.includes(file)) {
    console.error(`${file}: mapped but missing from openapi/examples`);
    failures++;
  }
}
if (failures > 0) process.exit(1);
console.log(`${files.length} examples match their schemas.`);
