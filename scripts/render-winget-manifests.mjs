import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';

const identifier = 'shenxianovo.OrchardScreen';
const repo = 'https://github.com/shenxianovo/OrchardScreen';
const schemaVersion = '1.10.0';

function installerChecksum(sums, filename) {
  const entries = sums.split(/\r?\n/).filter(line => line.trim().split(/\s+/).at(-1) === filename);
  if (entries.length === 0) throw new Error(`Missing checksum for ${filename}.`);
  if (entries.length > 1) throw new Error(`Duplicate checksum for ${filename}.`);

  const match = /^([0-9a-f]{64})  \S+$/.exec(entries[0]);
  if (!match) throw new Error(`Invalid SHA-256 entry for ${filename}.`);
  return match[1].toUpperCase();
}

function productCode(iss) {
  const entries = iss.split(/\r?\n/).filter(line => /^\s*AppId\s*=/i.test(line));
  if (entries.length !== 1) throw new Error('Expected exactly one AppId in the Inno Setup script.');
  const match = /^\s*AppId\s*=\s*\{(\{[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\})\s*$/i.exec(entries[0]);
  if (!match) throw new Error('Invalid Inno Setup AppId. Expected {{GUID}.');
  return `${match[1]}_is1`;
}

export function renderManifests({ version, sums, iss, releaseDate }) {
  if (!/^\d+\.\d+\.\d+$/.test(version) || version.length > 128) {
    throw new Error(`Invalid stable version "${version}". Expected X.Y.Z.`);
  }
  if (releaseDate !== undefined && (!/^\d{4}-\d{2}-\d{2}$/.test(releaseDate) ||
      !Number.isFinite(Date.parse(releaseDate)) || new Date(releaseDate).toISOString().slice(0, 10) !== releaseDate)) {
    throw new Error(`Invalid release date "${releaseDate}". Expected YYYY-MM-DD.`);
  }

  function manifest(type, fields) {
    return `# yaml-language-server: $schema=https://aka.ms/winget-manifest.${type}.${schemaVersion}.schema.json
PackageIdentifier: ${identifier}
PackageVersion: ${version}
${fields}
ManifestType: ${type}
ManifestVersion: ${schemaVersion}
`;
  }

  const installers = ['x64', 'arm64'].map(arch => {
    const filename = `OrchardScreen-v${version}-win-${arch}-setup.exe`;
    return `  - Architecture: ${arch}
    InstallerUrl: ${repo}/releases/download/v${version}/${filename}
    InstallerSha256: ${installerChecksum(sums, filename)}`;
  });

  const code = productCode(iss);

  return {
    [`${identifier}.yaml`]: manifest('version', 'DefaultLocale: en-US'),
    [`${identifier}.locale.en-US.yaml`]: manifest('defaultLocale', `PackageLocale: en-US
Publisher: shenxianovo
PublisherUrl: https://github.com/shenxianovo
PublisherSupportUrl: ${repo}/issues
PrivacyUrl: ${repo}#security
PackageName: OrchardScreen
PackageUrl: ${repo}
License: MIT
LicenseUrl: ${repo}/blob/main/LICENSE
Copyright: © 2026 shenxianovo
ShortDescription: Open-source Windows and Linux client for macOS Screen Sharing.
Description: Connect directly to a Mac with Screen Sharing enabled over a local network or Tailscale. OrchardScreen supports High-Performance mode, clipboard sync and file transfers to the Mac.
ReleaseNotesUrl: ${repo}/releases/tag/v${version}
Tags:
  - macos
  - screen-sharing
  - vnc
  - remote-desktop
  - rfb`),
    [`${identifier}.installer.yaml`]: manifest('installer', `MinimumOSVersion: 10.0.19041.0
InstallerType: inno
Scope: user
UpgradeBehavior: install
ProductCode: '${code}'${releaseDate ? `\nReleaseDate: '${releaseDate}'` : ''}
AppsAndFeaturesEntries:
  - DisplayName: OrchardScreen
    Publisher: shenxianovo
    ProductCode: '${code}'
Installers:
${installers.join('\n')}`),
  };
}

export function main(argv) {
  const { values } = parseArgs({
    args: argv,
    options: {
      version: { type: 'string' },
      sums: { type: 'string' },
      'out-dir': { type: 'string' },
      iss: { type: 'string' },
      'release-date': { type: 'string' },
    },
  });
  for (const name of ['version', 'sums', 'out-dir']) {
    if (!values[name]) throw new Error(`Missing required argument --${name}.`);
  }

  const manifests = renderManifests({
    version: values.version,
    sums: readFileSync(values.sums, 'utf8'),
    iss: readFileSync(values.iss ?? new URL('../packaging/windows/OrchardScreen.iss', import.meta.url), 'utf8'),
    releaseDate: values['release-date'],
  });

  const outDir = values['out-dir'];
  mkdirSync(outDir, { recursive: true });
  for (const [filename, manifest] of Object.entries(manifests)) {
    writeFileSync(join(outDir, filename), manifest);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main(process.argv.slice(2));
}
