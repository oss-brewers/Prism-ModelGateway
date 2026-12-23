// Checks the licences of the packages that ship in the built console (production dependencies and theirs), and writes their notices.
//   node scripts/licences.mjs           check, and write THIRD-PARTY-NOTICES.txt
//   node scripts/licences.mjs --check   check, and fail when THIRD-PARTY-NOTICES.txt is not current
// The packages come from package-lock.json: every entry not marked dev-only is bundled. Development tools (Vite, TypeScript, Vitest and
// the rest) are not shipped, so their licences are not part of the bundle.
import { readFile, readdir, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const allowed = new Set(['MIT', 'Apache-2.0', 'BSD-2-Clause', 'BSD-3-Clause', 'ISC', '0BSD']);
const noticesPath = path.join(root, 'THIRD-PARTY-NOTICES.txt');
const check = process.argv.includes('--check');

/** An SPDX expression is allowed when every alternative of an OR, or every part of an AND, is. */
function isAllowed(expression) {
  const text = expression.replace(/[()]/g, ' ').trim();
  if (/\sOR\s/.test(text)) return text.split(/\s+OR\s+/).some((part) => isAllowed(part));
  return text.split(/\s+AND\s+/).every((part) => allowed.has(part.trim()));
}

function licenceOf(manifest) {
  if (typeof manifest.license === 'string') return manifest.license;
  if (manifest.license && typeof manifest.license.type === 'string') return manifest.license.type;
  if (Array.isArray(manifest.licenses)) return manifest.licenses.map((l) => l.type ?? l).join(' OR ');
  return 'UNKNOWN';
}

async function licenceText(dir) {
  const files = await readdir(dir).catch(() => []);
  const file = files.find((f) => /^(licen[cs]e|copying)(\.(md|txt))?$/i.test(f)) ?? files.find((f) => /^licen[cs]e/i.test(f));
  return file ? (await readFile(path.join(dir, file), 'utf8')).trim() : null;
}

const lock = JSON.parse(await readFile(path.join(root, 'package-lock.json'), 'utf8'));
const shipped = Object.entries(lock.packages ?? {}).filter(([key, entry]) => key.startsWith('node_modules/') && !entry.dev && !entry.devOptional);

const problems = [];
const sections = [];
for (const [key, entry] of shipped.sort(([a], [b]) => a.localeCompare(b))) {
  const dir = path.join(root, key);
  let manifest;
  try {
    manifest = JSON.parse(await readFile(path.join(dir, 'package.json'), 'utf8'));
  } catch {
    problems.push(`${key}: not installed; run npm ci first`);
    continue;
  }
  const name = manifest.name ?? key.slice('node_modules/'.length);
  const licence = licenceOf(manifest);
  if (!isAllowed(licence)) problems.push(`${name} ${manifest.version}: licence ${licence} is not allowed`);
  const text = await licenceText(dir);
  if (!text) problems.push(`${name} ${manifest.version}: no licence file to reproduce`);
  sections.push(`${name} ${manifest.version} (${licence})\n${manifest.homepage ?? entry.resolved ?? ''}\n\n${text ?? ''}`.trimEnd());
}

if (problems.length > 0) {
  console.error(`Licence check failed:\n  ${problems.join('\n  ')}`);
  process.exit(1);
}

const notices =
  [
    'Prism Gateway console: third-party notices',
    '',
    'The built console (dist/) bundles the following packages. Each is reproduced with its licence.',
    '',
    ...sections.map((s) => `${'='.repeat(78)}\n${s}\n`),
  ].join('\n') + '\n';

if (check) {
  const committed = await readFile(noticesPath, 'utf8').catch(() => '');
  if (committed.replace(/\r\n/g, '\n') !== notices) {
    console.error('THIRD-PARTY-NOTICES.txt is not current. Run `npm run licences` and commit the result.');
    process.exit(1);
  }
  console.log(`Licences allowed and notices current: ${sections.length} bundled packages.`);
} else {
  await writeFile(noticesPath, notices, 'utf8');
  console.log(`Licences allowed: ${sections.length} bundled packages. Wrote THIRD-PARTY-NOTICES.txt.`);
}
