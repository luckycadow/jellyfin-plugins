#!/usr/bin/env node
// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import { writeFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { loadBuildYaml } from './build-yaml.mjs';

export function extractChangelogEntry(changelog, version) {
    if (!/^\d+(?:\.\d+){3}$/.test(version)) {
        throw new Error(`Invalid four-part version: ${version}`);
    }

    const lines = String(changelog).replace(/\r\n/g, '\n').split('\n');
    const entry = [];
    let collecting = false;
    for (const line of lines) {
        const header = /^(\d+(?:\.\d+){3}):\s*(.*)$/.exec(line);
        if (header) {
            if (collecting) break;
            if (header[1] === version) {
                collecting = true;
                entry.push(header[2]);
            }
        } else if (collecting) {
            if (!line.trim()) {
                entry.push('');
            } else if (/^\s/.test(line)) {
                entry.push(line.trim());
            } else {
                throw new Error(`Unsupported changelog line after ${version}: ${line}`);
            }
        }
    }

    const result = entry.join('\n').trim();
    if (!collecting || !result) {
        throw new Error(`No changelog entry found for ${version}`);
    }
    return result;
}

export function buildReleaseNotes(metadata, version, repository) {
    if (!/^[\w.-]+\/[\w.-]+$/.test(repository)) {
        throw new Error(`Invalid GitHub repository: ${repository}`);
    }
    const changelog = extractChangelogEntry(metadata.changelog, version);
    const manifestUrl = `https://raw.githubusercontent.com/${repository}/main/manifest.json`;
    return `## Changes\n\n${changelog}\n\n## Install\n\nAdd the following repository URL in Jellyfin under **Dashboard → Plugins → Repositories**, then install **${metadata.name}** from the catalog and restart Jellyfin:\n\n\`\`\`text\n${manifestUrl}\n\`\`\`\n\nIf you used a pre-public build with a different plugin ID, remove the old plugin and its configuration before installing, then configure the plugin and Live TV again.\n`;
}

function parseArgs(argv) {
    const args = {};
    for (let i = 0; i < argv.length; i += 2) {
        const key = argv[i];
        const value = argv[i + 1];
        if (!key?.startsWith('--') || value === undefined) {
            throw new Error(`Invalid arguments near ${key ?? '<end>'}`);
        }
        args[key.slice(2)] = value;
    }
    return args;
}

async function main() {
    const args = parseArgs(process.argv.slice(2));
    if (!args['build-yaml'] || !args.output || !args.repository || !args.version) {
        throw new Error('Usage: release-notes.mjs --build-yaml <path> --version <version> --repository <owner/repo> --output <path>');
    }
    const metadata = await loadBuildYaml(args['build-yaml']);
    const notes = buildReleaseNotes(metadata, args.version, args.repository);
    await writeFile(args.output, notes, 'utf8');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    await main();
}
