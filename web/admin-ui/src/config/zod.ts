/**
 * Zod, configured for the served UI. Import `z` from here, not from the package (Oxlint enforces it).
 * Zod would otherwise try `new Function` to build faster validators; `script-src 'self'` forbids that, and the browser
 * reports the attempt although zod catches it. The setting must apply before the first schema is created, in whichever
 * chunk that is, which this import guarantees.
 */
import { z } from 'zod';

z.config({ jitless: true });

export { z };
