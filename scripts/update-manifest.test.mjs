// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import { loadBuildYaml, parseArgs, parseBuildYaml } from './build-yaml.mjs';
import { compareVersions, upsertManifestVersion } from './update-manifest.mjs';

const REPO_ROOT = new URL('..', import.meta.url);

test('manifest.json, build.yaml, UzzuPlugin.cs, and config.js share the same non-placeholder GUID', async () => {
    const manifest = JSON.parse(await readFile(new URL('manifest.json', REPO_ROOT), 'utf8'));
    const buildYaml = await loadBuildYaml(new URL('plugins/uzzu-tv/build.yaml', REPO_ROOT));
    const pluginCs = await readFile(new URL('plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuPlugin.cs', REPO_ROOT), 'utf8');
    const configJs = await readFile(new URL('plugins/uzzu-tv/UzzuJellyfinPlugin/Config/config.js', REPO_ROOT), 'utf8');

    assert.equal(Array.isArray(manifest), true);
    const entry = manifest.find(p => p.name === 'Uzzu-TV');
    assert.ok(entry, 'Uzzu-TV entry missing from manifest.json');

    const uuidRegex = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
    assert.match(entry.guid, uuidRegex);
    assert.notEqual(entry.guid.toLowerCase(), 'a1b2c3d4-e5f6-7890-abcd-ef0123456789');

    assert.equal(buildYaml.guid, entry.guid);
    assert.ok(pluginCs.includes(`Guid.Parse("${entry.guid}")`), 'UzzuPlugin.cs GUID mismatch');
    assert.ok(configJs.includes(`pluginId: "${entry.guid}"`), 'config.js pluginId mismatch');
});

test('parseBuildYaml handles folded scalars, literal scalars, escaped quotes, and trailing comments', () => {
    const parsed = parseBuildYaml(`
name: "Example \\"Plugin\\" \\\\ Test" # inline comment
overview: 'It''s a # not-a-comment test' # trailing comment
description: >
  First line of a folded
  description paragraph.

  Second paragraph here.
changelog: |
  1.0.0.0: Initial release
  - Added feature
artifacts:
  - "Example.dll" # artifact comment
`);

    assert.equal(parsed.name, 'Example "Plugin" \\ Test');
    assert.equal(parsed.overview, "It's a # not-a-comment test");
    assert.equal(parsed.description, 'First line of a folded description paragraph.\nSecond paragraph here.');
    assert.equal(parsed.changelog, '1.0.0.0: Initial release\n- Added feature');
    assert.deepEqual(parsed.artifacts, ['Example.dll']);
});

test('parseBuildYaml rejects duplicate top-level keys', () => {
    assert.throws(
        () => parseBuildYaml('name: First\nname: Second\n'),
        /Duplicate key in build\.yaml.*name/
    );
});

test('upsertManifestVersion sorts versions descending numerically and replaces matching versions idempotently', async () => {
    const buildYaml = await loadBuildYaml(new URL('plugins/uzzu-tv/build.yaml', REPO_ROOT));
    const manifest = [{
        guid: buildYaml.guid,
        name: buildYaml.name,
        description: buildYaml.description,
        overview: buildYaml.overview,
        owner: buildYaml.owner,
        category: buildYaml.category,
        versions: []
    }];
    const originalSnapshot = structuredClone(manifest);

    const first = upsertManifestVersion(manifest, buildYaml, {
        version: '1.1.0.0',
        sourceUrl: 'https://github.com/luckycadow/jellyfin-plugins/releases/download/uzzu-tv-v1.1.0.0/uzzu-tv_1.1.0.0.zip',
        checksum: '0123456789ABCDEF0123456789abcdef',
        timestamp: '2026-12-27T18:00:00Z'
    });

    assert.deepEqual(manifest, originalSnapshot, 'upsertManifestVersion must not mutate input manifest');
    assert.equal(first[0].versions.length, 1);
    assert.equal(first[0].versions[0].version, '1.1.0.0');
    assert.equal(first[0].versions[0].targetAbi, '12.0.0.0');
    assert.equal(first[0].versions[0].checksum, '0123456789abcdef0123456789abcdef');

    const second = upsertManifestVersion(first, buildYaml, {
        version: '1.1.0.0',
        sourceUrl: 'https://github.com/luckycadow/jellyfin-plugins/releases/download/uzzu-tv-v1.1.0.0/uzzu-tv_1.1.0.0.zip',
        checksum: 'fedcba9876543210fedcba9876543210',
        timestamp: '2026-12-27T18:05:00Z'
    });

    assert.equal(second[0].versions.length, 1);
    assert.equal(second[0].versions[0].checksum, 'fedcba9876543210fedcba9876543210');

    const third = upsertManifestVersion(second, buildYaml, {
        version: '1.2.0.0',
        sourceUrl: 'https://github.com/luckycadow/jellyfin-plugins/releases/download/uzzu-tv-v1.2.0.0/uzzu-tv_1.2.0.0.zip',
        checksum: 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',
        timestamp: '2026-12-28T00:00:00Z'
    });

    const fourth = upsertManifestVersion(third, buildYaml, {
        version: '1.1.10.0',
        sourceUrl: 'https://github.com/luckycadow/jellyfin-plugins/releases/download/uzzu-tv-v1.1.10.0/uzzu-tv_1.1.10.0.zip',
        checksum: 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb',
        timestamp: '2026-12-28T01:00:00Z'
    });

    const fifth = upsertManifestVersion(fourth, buildYaml, {
        version: '1.1.2.0',
        sourceUrl: 'https://github.com/luckycadow/jellyfin-plugins/releases/download/uzzu-tv-v1.1.2.0/uzzu-tv_1.1.2.0.zip',
        checksum: 'cccccccccccccccccccccccccccccccc',
        timestamp: '2026-12-28T02:00:00Z'
    });

    assert.deepEqual(
        fifth[0].versions.map(v => v.version),
        ['1.2.0.0', '1.1.10.0', '1.1.2.0', '1.1.0.0']
    );
});

test('upsertManifestVersion and compareVersions validate required inputs and metadata', () => {
    const validMeta = {
        guid: '0fefac4e-f8fa-4970-99db-7532f1ca99c0',
        name: 'Example',
        version: '0.1.0.0',
        targetAbi: '12.0.0.0'
    };
    const validRelease = {
        version: '0.1.0.0',
        targetAbi: '12.0.0.0',
        sourceUrl: 'https://github.com/luckycadow/jellyfin-plugins/releases/download/example-v0.1.0.0/example_0.1.0.0.zip',
        checksum: '0123456789abcdef0123456789abcdef',
        timestamp: '2026-12-28T00:00:00Z'
    };

    assert.throws(() => compareVersions('0.1.0', '0.1.0.0'), /Invalid four-part version/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, version: 'banana' }), /Invalid four-part version/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, version: '0.1.0' }), /Invalid four-part version/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, targetAbi: '12.0' }), /Invalid four-part targetAbi/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, timestamp: undefined }), /Invalid timestamp/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, timestamp: 'not-a-date' }), /Invalid timestamp/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, checksum: undefined }), /Invalid MD5 checksum/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, checksum: 12345 }), /Invalid MD5 checksum/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, checksum: 'not-hex' }), /Invalid MD5 checksum/);
    assert.throws(() => upsertManifestVersion([], validMeta, { ...validRelease, sourceUrl: 'http://example.com/a.zip' }), /Invalid sourceUrl/);

    for (const field of ['guid', 'name', 'version', 'targetAbi']) {
        const missing = { ...validMeta };
        delete missing[field];
        assert.throws(() => upsertManifestVersion([], missing, validRelease), new RegExp(`Missing required build\\.yaml field: ${field}`));
    }

    assert.throws(() => parseArgs(['--manifest']), /Missing value for --manifest/);
    assert.deepEqual(parseArgs(['--manifest', 'manifest.json', '--version', '0.1.0.0']), {
        manifest: 'manifest.json',
        version: '0.1.0.0'
    });
});
