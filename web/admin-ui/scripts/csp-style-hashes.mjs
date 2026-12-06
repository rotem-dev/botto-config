// Prints the CSP hash of the style element Sonner adds to the page when it loads. The image build runs this, so the
// hash in `style-src` always belongs to the installed version. Fails when Sonner no longer looks as expected.
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { runInNewContext } from 'node:vm';

const source = readFileSync(fileURLToPath(new URL('../node_modules/sonner/dist/index.mjs', import.meta.url)), 'utf8');
const calls = [...source.matchAll(/^__insertCSS\(("(?:[^"\\\n]|\\.)*")\);?$/gm)];
if (calls.length !== 1) throw new Error(`Expected one style insertion in Sonner, found ${calls.length}. Check style-src (nginx/headers.conf.template).`);
const css = runInNewContext(calls[0][1]);
const hash = (text) => `sha256-${createHash('sha256').update(text, 'utf8').digest('base64')}`;
// Sonner appends the element first and fills it afterwards, and the browser checks both: the empty element too.
console.log(`${hash('')} ${hash(css)}`);
