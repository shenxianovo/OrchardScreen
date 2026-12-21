import assert from 'node:assert/strict';
import { mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { main, renderManifests } from './render-winget-manifests.mjs';

const id = 'shenxianovo.OrchardScreen';
const repo = 'https://github.com/shenxianovo/OrchardScreen';
const x64 = 'a1'.repeat(32);
const arm64 = 'b2'.repeat(32);
const x64Line = `${x64}  OrchardScreen-v1.2.3-win-x64-setup.exe`;
const arm64Line = `${arm64}  OrchardScreen-v1.2.3-win-arm64-setup.exe`;
const inputs = {
  version: '1.2.3',
  sums: `${x64Line}\n${arm64Line}\n`,
  iss: readFileSync(new URL('../packaging/windows/OrchardScreen.iss', import.meta.url), 'utf8'),
};

test('renders three WinGet manifests from the repository installer and mixed release checksums', () => {
  const dir = mkdtempSync(join(tmpdir(), 'orchard-winget-'));
  try {
    const sums = join(dir, 'SHA256SUMS.txt');
    const out = join(dir, 'manifests');
    writeFileSync(sums, [
      `${arm64}  OrchardScreen-v1.2.3-win-x64.zip`,
      arm64Line,
      x64Line.replace('1.2.3', '1.2.30'),
      `${x64}  OrchardScreen-v1.2.3-linux-arm64.tar.gz`,
      x64Line,
    ].join('\r\n'));
    const args = ['--version', inputs.version, '--sums', sums, '--out-dir', out];
    main(args);

    const files = {
      version: `${id}.yaml`,
      defaultLocale: `${id}.locale.en-US.yaml`,
      installer: `${id}.installer.yaml`,
    };
    assert.deepEqual(readdirSync(out).sort(), Object.values(files).sort());
    for (const [type, filename] of Object.entries(files)) {
      const yaml = readFileSync(join(out, filename), 'utf8');
      assert.ok(yaml.startsWith(`# yaml-language-server: $schema=https://aka.ms/winget-manifest.${type}.1.10.0.schema.json\n`));
      assert.ok(yaml.includes(`PackageIdentifier: ${id}\nPackageVersion: 1.2.3\n`));
      assert.ok(yaml.endsWith(`ManifestType: ${type}\nManifestVersion: 1.10.0\n`));
    }
    assert.match(readFileSync(join(out, files.version), 'utf8'), /^DefaultLocale: en-US$/m);
    const locale = readFileSync(join(out, files.defaultLocale), 'utf8');
    assert.match(locale, /^PackageLocale: en-US$/m);
    assert.ok(locale.includes(`PrivacyUrl: ${repo}#security\n`));
    assert.ok(locale.includes(`ReleaseNotesUrl: ${repo}/releases/tag/v1.2.3\n`));

    const installer = readFileSync(join(out, files.installer), 'utf8');
    assert.doesNotMatch(installer, /ReleaseDate/);
    assert.ok(installer.includes(`MinimumOSVersion: 10.0.19041.0
InstallerType: inno
Scope: user
UpgradeBehavior: install
ProductCode: '{F771E9F2-4A91-42A6-B542-41972A78B182}_is1'
AppsAndFeaturesEntries:
  - DisplayName: OrchardScreen
    Publisher: shenxianovo
    ProductCode: '{F771E9F2-4A91-42A6-B542-41972A78B182}_is1'
Installers:`));
    for (const [arch, hash] of Object.entries({ x64, arm64 })) {
      assert.ok(installer.includes(`  - Architecture: ${arch}
    InstallerUrl: ${repo}/releases/download/v1.2.3/OrchardScreen-v1.2.3-win-${arch}-setup.exe
    InstallerSha256: ${hash.toUpperCase()}\n`));
    }

    const iss = join(dir, 'custom.iss');
    const guid = '12345678-1234-1234-1234-123456789ABC';
    writeFileSync(iss, `[Setup]\r\nAppId={{${guid}}\r\n`);
    main([...args, '--iss', iss, '--release-date', '2024-02-29']);
    const custom = readFileSync(join(out, files.installer), 'utf8');
    assert.ok(custom.includes(`ProductCode: '{${guid}}_is1'\n`));
    assert.match(custom, /^ReleaseDate: '2024-02-29'$/m);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('requires version, sums and output directory', () => {
  assert.throws(() => main([]), /--version/);
  assert.throws(() => main(['--version', '1.2.3']), /--sums/);
  assert.throws(() => main(['--version', '1.2.3', '--sums', 'sums']), /--out-dir/);
});

test('accepts only stable versions and valid YYYY-MM-DD dates', () => {
  for (const version of ['1.2.3-rc.1', 'v1.2.3', '1.2', '1.2.3+build', '1x2x3', `1.2.${'3'.repeat(125)}`]) {
    assert.throws(() => renderManifests({ ...inputs, version }), /Invalid stable version/);
  }
  for (const releaseDate of ['', '2026-1-01', '2026/01/01', '2026-02-29', '2026-13-01']) {
    assert.throws(() => renderManifests({ ...inputs, releaseDate }), /Invalid release date/);
  }
});

test('requires one lowercase SHA-256 per exact installer filename', () => {
  const render = sums => renderManifests({ ...inputs, sums });
  assert.throws(() => render(arm64Line), /Missing checksum.*win-x64/);
  assert.throws(() => render(x64Line), /Missing checksum.*win-arm64/);
  assert.throws(() => render(inputs.sums + x64Line), /Duplicate checksum.*win-x64/);
  assert.throws(() => render(inputs.sums + arm64Line), /Duplicate checksum.*win-arm64/);
  assert.throws(() => render(inputs.sums.replace('1.2.3', '1x2x3')), /Missing checksum.*win-x64/);
  assert.throws(() => render(inputs.sums.replace('.exe', '.exe.sig')), /Missing checksum.*win-x64/);
  assert.throws(() => render(inputs.sums.replace('  ', ' ')), /Invalid SHA-256.*win-x64/);
  for (const digest of [arm64.toUpperCase(), arm64.slice(1), arm64 + 'a', 'z'.repeat(64)]) {
    assert.throws(() => render(inputs.sums.replace(arm64, digest)), /Invalid SHA-256.*win-arm64/);
  }
});

test('requires a single escaped GUID as the Inno Setup AppId', () => {
  for (const iss of ['[Setup]', ';AppId={{F771E9F2-4A91-42A6-B542-41972A78B182}', 'AppId={{bad}',
    inputs.iss.replace('AppId={{', 'AppId={'), inputs.iss + inputs.iss]) {
    assert.throws(() => renderManifests({ ...inputs, iss }), /AppId/);
  }
});
