// Creates the git-ignored public/config.json from the checked-in example when it is missing (local dev only).
import { copyFileSync, existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const target = fileURLToPath(new URL('../public/config.json', import.meta.url));
if (!existsSync(target)) {
  copyFileSync(fileURLToPath(new URL('../public/config.example.json', import.meta.url)), target);
  console.log('Created public/config.json from config.example.json.');
}
