// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import { loadBuildYaml } from './build-yaml.mjs';
import { buildReleaseNotes, extractChangelogEntry } from './release-notes.mjs';

test('extractChangelogEntry selects only the requested version', () => {
    const changelog = '1.2.0.0: Current release\n1.1.0.0: Older release\n  with a continuation\n1.0.0.0: Original release';
    assert.equal(extractChangelogEntry(changelog, '1.2.0.0'), 'Current release');
    assert.equal(extractChangelogEntry(changelog, '1.1.0.0'), 'Older release\nwith a continuation');
    assert.throws(() => extractChangelogEntry(changelog, '9.9.9.9'), /No changelog entry/);
});

test('extractChangelogEntry accepts unindented bullets and continuations until next version header', () => {
    const changelog = '0.2.0.0: Next release\n- Added thing\nContinuation line\n0.1.0.0: Initial release';
    assert.equal(extractChangelogEntry(changelog, '0.2.0.0'), 'Next release\n- Added thing\nContinuation line');
});

test('buildReleaseNotes includes the release changelog and repository installation footer', async () => {
    const metadata = await loadBuildYaml(new URL('../plugins/uzzu-tv/build.yaml', import.meta.url));
    const notes = buildReleaseNotes(metadata, metadata.version, 'luckycadow/jellyfin-plugins');
    assert.match(notes, /## Changes/);
    const expectedEntry = extractChangelogEntry(metadata.changelog, metadata.version);
    assert.ok(notes.includes(`## Changes\n\n${expectedEntry}\n\n## Install`));
    assert.match(notes, /raw\.githubusercontent\.com\/luckycadow\/jellyfin-plugins\/main\/manifest\.json/);
    assert.match(notes, /pre-public build/);
    assert.doesNotMatch(notes, /## Changes[\s\S]*1\.1\.0\.0:/);
});

test('build.yaml and project versions agree', async () => {
    const metadata = await loadBuildYaml(new URL('../plugins/uzzu-tv/build.yaml', import.meta.url));
    const project = await readFile(new URL('../plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuJellyfinPlugin.csproj', import.meta.url), 'utf8');
    for (const property of ['Version', 'AssemblyVersion', 'FileVersion']) {
        assert.ok(project.includes(`<${property}>${metadata.version}</${property}>`), `${property} differs from build.yaml`);
    }
});
