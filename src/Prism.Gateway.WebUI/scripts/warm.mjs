// Runs before `npm test`. Right after `npm ci`, a machine that scans new files on their first read (real-time antivirus) can take
// minutes to open the test toolchain's files, longer than the 60 s Vitest allows a worker to start, and the run fails with
// "Timeout waiting for worker to respond". This reads every installed file once, so that cost is paid here and not in the workers.
// A marker in node_modules, which `npm ci` deletes, makes it a no-op until the next install.
import { createHash } from 'node:crypto';
import { open, readFile, readdir, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const modules = path.join(root, 'node_modules');
const marker = path.join(modules, '.prism-warm');
const lockHash = createHash('sha256').update(await readFile(path.join(root, 'package-lock.json'))).digest('hex');

if ((await readFile(marker, 'utf8').catch(() => '')) === lockHash) process.exit(0);

const started = performance.now();
const files = [];
async function walk(dir) {
  for (const entry of await readdir(dir, { withFileTypes: true }).catch(() => [])) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) await walk(full);
    else if (entry.isFile()) files.push(full);
  }
}
await walk(modules);

// Opening a file is what triggers the scan; a small read is enough and keeps memory flat.
const buffer = Buffer.alloc(4096);
let next = 0;
async function worker() {
  for (let i = next++; i < files.length; i = next++) {
    const handle = await open(files[i], 'r').catch(() => null);
    if (handle) {
      await handle.read(buffer, 0, buffer.length, 0).catch(() => undefined);
      await handle.close();
    }
  }
}
await Promise.all(Array.from({ length: 16 }, worker));

await writeFile(marker, lockHash, 'utf8');
const seconds = (performance.now() - started) / 1000;
if (seconds > 5) console.log(`Read ${files.length} installed files in ${seconds.toFixed(0)} s (the first read after an install).`);
