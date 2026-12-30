#!/usr/bin/env node
// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import { readFile, writeFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { assertFourPartVersion, loadBuildYaml, parseArgs, requireMetadata } from './build-yaml.mjs';

export function compareVersions(a, b) {
    const left = assertFourPartVersion(a).split('.').map(Number);
    const right = assertFourPartVersion(b).split('.').map(Number);
    for (let i = 0; i < 4; i++) {
        if (left[i] !== right[i]) return left[i] - right[i];
    }
    return 0;
}

export function upsertManifestVersion(manifest, metadata, releaseInfo) {
    if (!Array.isArray(manifest)) {
        throw new Error('manifest.json must be a JSON array');
    }
    requireMetadata(metadata);
    if (!releaseInfo || typeof releaseInfo !== 'object') {
        throw new Error('releaseInfo must be an object');
    }

    const version = assertFourPartVersion(releaseInfo.version ?? metadata.version, 'version');
    const targetAbi = assertFourPartVersion(releaseInfo.targetAbi ?? metadata.targetAbi, 'targetAbi');
    const rawChecksum = releaseInfo.checksum;
    if (typeof rawChecksum !== 'string' || !/^[0-9a-f]{32}$/i.test(rawChecksum)) {
        throw new Error(`Invalid MD5 checksum: ${rawChecksum}`);
    }
    if (typeof releaseInfo.sourceUrl !== 'string' || !releaseInfo.sourceUrl.startsWith('https://')) {
        throw new Error(`Invalid sourceUrl: ${releaseInfo.sourceUrl}`);
    }
    if (
        typeof releaseInfo.timestamp !== 'string' ||
        releaseInfo.timestamp.trim() === '' ||
        Number.isNaN(Date.parse(releaseInfo.timestamp))
    ) {
        throw new Error(`Invalid timestamp: ${releaseInfo.timestamp}`);
    }

    const versionEntry = {
        version,
        changelog: releaseInfo.changelog ?? metadata.changelog ?? '',
        targetAbi,
        sourceUrl: releaseInfo.sourceUrl,
        checksum: rawChecksum.toLowerCase(),
        timestamp: releaseInfo.timestamp
    };

    const updated = structuredClone(manifest);
    let plugin = updated.find(entry => entry.guid?.toLowerCase() === metadata.guid.toLowerCase());

    if (!plugin) {
        plugin = {
            guid: metadata.guid,
            name: metadata.name,
            description: metadata.description,
            overview: metadata.overview,
            owner: metadata.owner,
            category: metadata.category,
            versions: []
        };
        updated.push(plugin);
    } else {
        plugin.name = metadata.name;
        plugin.description = metadata.description;
        plugin.overview = metadata.overview;
        plugin.owner = metadata.owner;
        plugin.category = metadata.category;
        plugin.versions = Array.isArray(plugin.versions) ? plugin.versions : [];
    }

    const existingIdx = plugin.versions.findIndex(v => v.version === versionEntry.version);
    if (existingIdx >= 0) {
        plugin.versions[existingIdx] = versionEntry;
    } else {
        plugin.versions.push(versionEntry);
    }

    plugin.versions.sort((a, b) => compareVersions(b.version, a.version));

    return updated;
}

async function main() {
    const args = parseArgs(process.argv.slice(2));
    const manifestPath = args.manifest || 'manifest.json';
    const buildYamlPath = args['build-yaml'];

    if (!buildYamlPath || !args['source-url'] || !args.checksum) {
        console.error(
            'Usage: update-manifest.mjs --build-yaml <path> --source-url <url> --checksum <md5> [--manifest manifest.json] [--version <ver>] [--timestamp <iso>] [--changelog <text>]'
        );
        process.exit(1);
    }

    const originalRaw = await readFile(manifestPath, 'utf8');
    const manifest = JSON.parse(originalRaw);
    const metadata = await loadBuildYaml(buildYamlPath);
    const targetVersion = args.version || metadata.version;
    const updated = upsertManifestVersion(manifest, metadata, {
        version: targetVersion,
        targetAbi: args['target-abi'] || metadata.targetAbi,
        sourceUrl: args['source-url'],
        checksum: args.checksum.trim(),
        timestamp: args.timestamp || new Date().toISOString().replace(/\.\d{3}Z$/, 'Z'),
        changelog: args.changelog
    });

    const updatedRaw = JSON.stringify(updated, null, 2) + '\n';
    if (updatedRaw === originalRaw) {
        console.log(`Manifest ${manifestPath} already matches ${metadata.name} ${targetVersion}; no changes written.`);
        return;
    }

    await writeFile(manifestPath, updatedRaw, 'utf8');
    console.log(`Updated ${manifestPath} for ${metadata.name} ${targetVersion}`);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    await main();
}
