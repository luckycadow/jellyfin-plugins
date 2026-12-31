// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import { execFileSync } from 'node:child_process';
import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { assertFourPartVersion, parseArgs, parseBuildYaml, requireMetadata } from './build-yaml.mjs';
import { extractChangelogEntry } from './release-notes.mjs';
import { compareVersions } from './update-manifest.mjs';

export function isShippedPluginPath(slug, repoRelativePath) {
    const prefix = `plugins/${slug}/`;
    if (!repoRelativePath.startsWith(prefix)) {
        return false;
    }

    const inside = repoRelativePath.slice(prefix.length);
    if (inside.startsWith('tests/') || inside.toLowerCase().endsWith('.md')) {
        return false;
    }

    return true;
}

export function validateProjectVersions(projectXml, version, projectPath = 'project') {
    for (const property of ['Version', 'AssemblyVersion', 'FileVersion']) {
        const pattern = new RegExp(`<${property}>([^<]+)</${property}>`);
        const match = projectXml.match(pattern);
        if (!match) {
            throw new Error(`${projectPath} is missing <${property}>`);
        }

        if (match[1].trim() !== version) {
            throw new Error(`${projectPath} <${property}> is ${match[1].trim()}, expected ${version} to match build.yaml`);
        }
    }
}

export function validatePluginVersionChange({
    slug,
    changedFiles,
    headBuildYamlText,
    baseBuildYamlText,
    headProjectXml,
    projectPath
}) {
    const shippedChanges = changedFiles.filter(filePath => isShippedPluginPath(slug, filePath));
    if (shippedChanges.length === 0) {
        return { slug, status: 'unchanged' };
    }

    const headMeta = parseBuildYaml(headBuildYamlText);
    requireMetadata(headMeta, ['version', 'project', 'changelog']);
    assertFourPartVersion(headMeta.version, `plugins/${slug}/build.yaml version`);

    if (baseBuildYamlText !== null && baseBuildYamlText !== undefined) {
        const baseMeta = parseBuildYaml(baseBuildYamlText);
        requireMetadata(baseMeta, ['version']);
        assertFourPartVersion(baseMeta.version, `base plugins/${slug}/build.yaml version`);

        if (compareVersions(headMeta.version, baseMeta.version) <= 0) {
            throw new Error(
                `Plugin "${slug}" changed shipped files (${shippedChanges.join(', ')}) without incrementing build.yaml version `
                + `(head: ${headMeta.version}, base: ${baseMeta.version}).`
            );
        }
    }

    validateProjectVersions(headProjectXml, headMeta.version, projectPath);
    extractChangelogEntry(headMeta.changelog, headMeta.version);

    return { slug, status: 'bumped', version: headMeta.version };
}

function runGit(repoRoot, args, { allowFailure = false } = {}) {
    try {
        return execFileSync('git', ['-C', repoRoot, ...args], {
            encoding: 'utf8',
            stdio: ['ignore', 'pipe', 'pipe']
        });
    } catch (error) {
        if (allowFailure) {
            return null;
        }

        const stderr = error.stderr ? String(error.stderr).trim() : error.message;
        throw new Error(`git ${args.join(' ')} failed: ${stderr}`);
    }
}

export function checkRepoVersionBumps(repoRoot, baseRef) {
    const diffOutput = runGit(repoRoot, ['diff', '--name-only', `${baseRef}...HEAD`]);
    const changedFiles = diffOutput
        .split(/\r?\n/)
        .map(line => line.trim())
        .filter(Boolean);

    const pluginsDir = path.join(repoRoot, 'plugins');
    const slugs = readdirSync(pluginsDir, { withFileTypes: true })
        .filter(entry => entry.isDirectory())
        .map(entry => entry.name)
        .sort();

    const results = [];
    for (const slug of slugs) {
        const buildYamlRel = `plugins/${slug}/build.yaml`;
        const buildYamlAbs = path.join(repoRoot, buildYamlRel);
        let headBuildYamlText;
        try {
            headBuildYamlText = readFileSync(buildYamlAbs, 'utf8');
        } catch {
            continue;
        }

        const headMeta = parseBuildYaml(headBuildYamlText);
        const projectRel = headMeta.project
            ? path.posix.join('plugins', slug, headMeta.project.replace(/\\/g, '/'))
            : `plugins/${slug}/build.yaml`;
        const projectAbs = path.join(repoRoot, projectRel);
        const headProjectXml = headMeta.project ? readFileSync(projectAbs, 'utf8') : '';
        const baseBuildYamlText = runGit(repoRoot, ['show', `${baseRef}:${buildYamlRel}`], { allowFailure: true });

        results.push(validatePluginVersionChange({
            slug,
            changedFiles,
            headBuildYamlText,
            baseBuildYamlText,
            headProjectXml,
            projectPath: projectRel
        }));
    }

    return results;
}

function main() {
    const args = parseArgs(process.argv.slice(2));
    if (!args.base) {
        throw new Error('Usage: node scripts/check-version-bump.mjs --base <git-ref>');
    }

    const results = checkRepoVersionBumps(process.cwd(), args.base);
    for (const result of results) {
        if (result.status === 'bumped') {
            console.log(`Verified version bump for ${result.slug}: ${result.version}`);
        } else {
            console.log(`No shipped file changes for ${result.slug}; version bump not required.`);
        }
    }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    try {
        main();
    } catch (error) {
        console.error(error.message);
        process.exit(1);
    }
}
