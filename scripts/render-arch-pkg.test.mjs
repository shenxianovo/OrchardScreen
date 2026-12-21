import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { main, renderPkgbuild } from './render-arch-pkg.mjs';

const x64 = 'a1'.repeat(32);
const arm64 = 'b2'.repeat(32);
const x64Line = `${x64}  OrchardScreen-v1.2.3-linux-x64.tar.gz`;
const arm64Line = `${arm64}  OrchardScreen-v1.2.3-linux-arm64.tar.gz`;
const inputs = {
  version: '1.2.3',
  sums: `${x64Line}\n${arm64Line}\n`,
  template: readFileSync(new URL('../packaging/arch/PKGBUILD.in', import.meta.url), 'utf8'),
  desktop: readFileSync(new URL('../packaging/arch/orchardscreen.desktop', import.meta.url)),
  icon: readFileSync(new URL('../docs/images/OrchardScreen-512.png', import.meta.url)),
};

test('renders the repository recipe and copies the desktop file byte for byte', () => {
  const dir = mkdtempSync(join(tmpdir(), 'orchard-arch-'));
  try {
    const sums = join(dir, 'SHA256SUMS.txt');
    const out = join(dir, 'recipe');
    writeFileSync(sums, [
      `${arm64}  OrchardScreen-v1.2.3-win-x64.zip`,
      arm64Line,
      x64Line.replace('1.2.3', '1.2.30'),
      x64Line,
    ].join('\r\n'));
    main(['--version', inputs.version, '--sums', sums, '--out-dir', out]);

    const result = readFileSync(join(out, 'PKGBUILD'), 'utf8');
    const desktop = createHash('sha256').update(inputs.desktop).digest('hex');
    const icon = createHash('sha256').update(inputs.icon).digest('hex');
    assert.match(result, /^pkgname=orchardscreen-bin\npkgver=1\.2\.3\npkgrel=1$/m);
    assert.ok(result.includes(`sha256sums=('${desktop}'\n            '${icon}')`));
    assert.ok(result.includes(`sha256sums_x86_64=('${x64}')`));
    assert.ok(result.includes(`sha256sums_aarch64=('${arm64}')`));
    assert.doesNotMatch(result, /@[A-Z0-9_]+@/);
    assert.deepEqual(readFileSync(join(out, 'orchardscreen.desktop')), inputs.desktop);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('requires version, sums and output directory', () => {
  assert.throws(() => main([]), /--version/);
  assert.throws(() => main(['--version', '1.2.3']), /--sums/);
  assert.throws(() => main(['--version', '1.2.3', '--sums', 'sums']), /--out-dir/);
});

test('accepts stable versions and positive package releases only', () => {
  assert.match(renderPkgbuild({ ...inputs, pkgrel: '12' }), /^pkgrel=12$/m);
  for (const version of ['1.2.3-rc.1', 'v1.2.3', '1.2', '1.2.3+build', '1x2x3']) {
    assert.throws(() => renderPkgbuild({ ...inputs, version }), /Invalid stable version/);
  }
  for (const pkgrel of ['', '0', '01', '-1', '1.5', '2a']) {
    assert.throws(() => renderPkgbuild({ ...inputs, pkgrel }), /Invalid pkgrel/);
  }
});

test('requires exactly one lowercase SHA-256 for each exact release filename', () => {
  const render = sums => renderPkgbuild({ ...inputs, sums });
  assert.throws(() => render(arm64Line), /Missing checksum.*linux-x64/);
  assert.throws(() => render(x64Line), /Missing checksum.*linux-arm64/);
  assert.throws(() => render(inputs.sums + x64Line), /Duplicate checksum.*linux-x64/);
  assert.throws(() => render(inputs.sums + arm64Line), /Duplicate checksum.*linux-arm64/);
  assert.throws(() => render(inputs.sums.replace('1.2.3', '1x2x3')), /Missing checksum.*linux-x64/);
  assert.throws(() => render(inputs.sums.replace('tar.gz', 'tar.gz.sig')), /Missing checksum.*linux-x64/);
  for (const digest of [x64.toUpperCase(), x64.slice(1), x64 + 'a', 'z'.repeat(64)]) {
    assert.throws(() => render(inputs.sums.replace(x64, digest)), /Invalid SHA-256.*linux-x64/);
  }
});

test('rejects unresolved placeholders', () => {
  assert.throws(() => renderPkgbuild({ ...inputs, template: '@PKGVER@ @OTHER_1@' }), /@OTHER_1@/);
});
