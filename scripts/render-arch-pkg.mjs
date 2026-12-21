import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';

function sha256(data) {
  return createHash('sha256').update(data).digest('hex');
}

function archiveChecksum(sums, filename) {
  const entries = sums.split(/\r?\n/).filter(line => line.trim().split(/\s+/).at(-1) === filename);
  if (entries.length === 0) throw new Error(`Missing checksum for ${filename}.`);
  if (entries.length > 1) throw new Error(`Duplicate checksum for ${filename}.`);

  const match = /^([0-9a-f]{64})  \S+$/.exec(entries[0]);
  if (!match) throw new Error(`Invalid SHA-256 entry for ${filename}.`);
  return match[1];
}

export function renderPkgbuild({ version, pkgrel = '1', template, sums, desktop, icon }) {
  if (!/^\d+\.\d+\.\d+$/.test(version)) {
    throw new Error(`Invalid stable version "${version}". Expected X.Y.Z.`);
  }
  if (!/^[1-9]\d*$/.test(pkgrel)) {
    throw new Error(`Invalid pkgrel "${pkgrel}". Expected a positive integer.`);
  }

  const release = `OrchardScreen-v${version}-linux`;
  const result = template
    .replaceAll('@PKGVER@', version)
    .replaceAll('@PKGREL@', pkgrel)
    .replaceAll('@SHA256_DESKTOP@', sha256(desktop))
    .replaceAll('@SHA256_ICON@', sha256(icon))
    .replaceAll('@SHA256_X64@', archiveChecksum(sums, `${release}-x64.tar.gz`))
    .replaceAll('@SHA256_ARM64@', archiveChecksum(sums, `${release}-arm64.tar.gz`));

  const leftover = /@[A-Z0-9_]+@/.exec(result);
  if (leftover) throw new Error(`Unresolved PKGBUILD placeholder: ${leftover[0]}.`);
  return result;
}

export function main(argv) {
  const { values } = parseArgs({
    args: argv,
    options: {
      version: { type: 'string' },
      sums: { type: 'string' },
      'out-dir': { type: 'string' },
      pkgrel: { type: 'string' },
      template: { type: 'string' },
      desktop: { type: 'string' },
      icon: { type: 'string' },
    },
  });
  for (const name of ['version', 'sums', 'out-dir']) {
    if (!values[name]) throw new Error(`Missing required argument --${name}.`);
  }

  const desktop = readFileSync(values.desktop ?? new URL('../packaging/arch/orchardscreen.desktop', import.meta.url));
  const pkgbuild = renderPkgbuild({
    version: values.version,
    pkgrel: values.pkgrel,
    sums: readFileSync(values.sums, 'utf8'),
    template: readFileSync(values.template ?? new URL('../packaging/arch/PKGBUILD.in', import.meta.url), 'utf8'),
    icon: readFileSync(values.icon ?? new URL('../docs/images/OrchardScreen-512.png', import.meta.url)),
    desktop,
  });

  const outDir = values['out-dir'];
  mkdirSync(outDir, { recursive: true });
  writeFileSync(join(outDir, 'PKGBUILD'), pkgbuild);
  writeFileSync(join(outDir, 'orchardscreen.desktop'), desktop);
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main(process.argv.slice(2));
}
