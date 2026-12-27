#!/usr/bin/env node
// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import { readFile, writeFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { loadBuildYaml } from './build-yaml.mjs';

export function compareVersions(a, b) {
    const parse = value => {
        if (!/^\d+(?:\.\d+){0,3}$/.test(String(value))) {
            throw new Error(`Invalid version format: ${value}`);
        }
        const parts = String(value).split('.').map(n => Number.parseInt(n, 10));
        while (parts.length < 4) parts.push(0);
        return parts;
    };

    const left = parse(a);
    const right = parse(b);
    for (let i = 0; i < 4; i++) {
        if (left[i] !== right[i]) return left[i] - right[i];
    }
    return 0;
}

export function upsertManifestVersion(manifest, metadata, releaseInfo) {
    if (!Array.isArray(manifest)) {
        throw new Error('manifest.json must be a JSON array');
    }

    const versionEntry = {
        version: releaseInfo.version || metadata.version,
        changelog: releaseInfo.changelog ?? metadata.changelog ?? '',
        targetAbi: releaseInfo.targetAbi || metadata.targetAbi,
        sourceUrl: releaseInfo.sourceUrl,
        checksum: releaseInfo.checksum.toLowerCase(),
        timestamp: releaseInfo.timestamp
    };

    if (!/^[0-9a-f]{32}$/.test(versionEntry.checksum)) {
        throw new Error(`Invalid MD5 checksum: ${releaseInfo.checksum}`);
    }
    if (!versionEntry.sourceUrl || !versionEntry.sourceUrl.startsWith('https://')) {
        throw new Error(`Invalid sourceUrl: ${versionEntry.sourceUrl}`);
    }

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

function parseArgs(argv) {
    const args = {};
    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        if (!arg.startsWith('--')) continue;
        const key = arg.slice(2);
        const value = argv[i + 1];
        if (value === undefined || value.startsWith('--')) {
            throw new Error(`Missing value for --${key}`);
        }
        args[key] = value;
        i++;
    }
    return args;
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

    const manifest = JSON.parse(await readFile(manifestPath, 'utf8'));
    const metadata = await loadBuildYaml(buildYamlPath);
    const updated = upsertManifestVersion(manifest, metadata, {
        version: args.version || metadata.version,
        targetAbi: args['target-abi'] || metadata.targetAbi,
        sourceUrl: args['source-url'],
        checksum: args.checksum.trim(),
        timestamp: args.timestamp || new Date().toISOString().replace(/\.\d{3}Z$/, 'Z'),
        changelog: args.changelog
    });

    await writeFile(manifestPath, JSON.stringify(updated, null, 2) + '\n', 'utf8');
    console.log(`Updated ${manifestPath} for ${metadata.name} ${args.version || metadata.version}`);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    await main();
}
