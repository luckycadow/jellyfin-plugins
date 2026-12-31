// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { isShippedPluginPath, validatePluginVersionChange } from './check-version-bump.mjs';

function makeBuildYaml(version, changelog) {
    return [
        'name: "Uzzu-TV"',
        'guid: "0fefac4e-f8fa-4970-99db-7532f1ca99c0"',
        `version: "${version}"`,
        'targetAbi: "12.0.0.0"',
        'project: "UzzuJellyfinPlugin/UzzuJellyfinPlugin.csproj"',
        'changelog: |',
        ...changelog.split('\n').map(line => `  ${line}`)
    ].join('\n');
}

function makeProjectXml(version, { assemblyVersion = version, fileVersion = version } = {}) {
    return `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <Version>${version}</Version>
    <AssemblyVersion>${assemblyVersion}</AssemblyVersion>
    <FileVersion>${fileVersion}</FileVersion>
  </PropertyGroup>
</Project>`;
}

test('isShippedPluginPath ignores tests and markdown files', () => {
    assert.equal(isShippedPluginPath('uzzu-tv', 'plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuClient.cs'), true);
    assert.equal(isShippedPluginPath('uzzu-tv', 'plugins/uzzu-tv/build.yaml'), true);
    assert.equal(isShippedPluginPath('uzzu-tv', 'plugins/uzzu-tv/README.md'), false);
    assert.equal(isShippedPluginPath('uzzu-tv', 'plugins/uzzu-tv/tests/UzzuJellyfinPlugin.Tests/UzzuClientTests.cs'), false);
    assert.equal(isShippedPluginPath('uzzu-tv', 'scripts/release.py'), false);
});

test('allows non-shipping edits without a version bump', () => {
    const result = validatePluginVersionChange({
        slug: 'uzzu-tv',
        changedFiles: [
            'plugins/uzzu-tv/README.md',
            'plugins/uzzu-tv/tests/UzzuJellyfinPlugin.Tests/UzzuClientTests.cs',
            '.github/workflows/ci.yml'
        ],
        headBuildYamlText: makeBuildYaml('0.1.2.0', '0.1.2.0: Previous release'),
        baseBuildYamlText: makeBuildYaml('0.1.2.0', '0.1.2.0: Previous release'),
        headProjectXml: makeProjectXml('0.1.2.0'),
        projectPath: 'plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuJellyfinPlugin.csproj'
    });
    assert.equal(result.status, 'unchanged');
});

test('rejects shipped file edits when version is unchanged or lowered', () => {
    for (const headVersion of ['0.1.2.0', '0.1.1.0']) {
        assert.throws(
            () => validatePluginVersionChange({
                slug: 'uzzu-tv',
                changedFiles: ['plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuClient.cs'],
                headBuildYamlText: makeBuildYaml(headVersion, `${headVersion}: Note`),
                baseBuildYamlText: makeBuildYaml('0.1.2.0', '0.1.2.0: Previous release'),
                headProjectXml: makeProjectXml(headVersion),
                projectPath: 'plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuJellyfinPlugin.csproj'
            }),
            /without incrementing build\.yaml version/
        );
    }
});

test('rejects shipped edits with mismatched csproj version or missing changelog entry', () => {
    assert.throws(
        () => validatePluginVersionChange({
            slug: 'uzzu-tv',
            changedFiles: ['plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuClient.cs', 'plugins/uzzu-tv/build.yaml'],
            headBuildYamlText: makeBuildYaml('0.1.3.0', '0.1.3.0: Fix redirect'),
            baseBuildYamlText: makeBuildYaml('0.1.2.0', '0.1.2.0: Previous release'),
            headProjectXml: makeProjectXml('0.1.3.0', { fileVersion: '0.1.2.0' }),
            projectPath: 'plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuJellyfinPlugin.csproj'
        }),
        /<FileVersion> is 0\.1\.2\.0, expected 0\.1\.3\.0/
    );

    assert.throws(
        () => validatePluginVersionChange({
            slug: 'uzzu-tv',
            changedFiles: ['plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuClient.cs', 'plugins/uzzu-tv/build.yaml'],
            headBuildYamlText: makeBuildYaml('0.1.3.0', '0.1.2.0: Forgot to add 0.1.3.0'),
            baseBuildYamlText: makeBuildYaml('0.1.2.0', '0.1.2.0: Previous release'),
            headProjectXml: makeProjectXml('0.1.3.0'),
            projectPath: 'plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuJellyfinPlugin.csproj'
        }),
        /No changelog entry found for 0\.1\.3\.0/
    );
});

test('accepts shipped edits when version, csproj, and changelog all advance', () => {
    const result = validatePluginVersionChange({
        slug: 'uzzu-tv',
        changedFiles: [
            'plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuClient.cs',
            'plugins/uzzu-tv/build.yaml',
            'plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuJellyfinPlugin.csproj'
        ],
        headBuildYamlText: makeBuildYaml('0.1.3.0', '0.1.3.0: Fix redirect\n0.1.2.0: Previous release'),
        baseBuildYamlText: makeBuildYaml('0.1.2.0', '0.1.2.0: Previous release'),
        headProjectXml: makeProjectXml('0.1.3.0'),
        projectPath: 'plugins/uzzu-tv/UzzuJellyfinPlugin/UzzuJellyfinPlugin.csproj'
    });
    assert.deepEqual(result, { slug: 'uzzu-tv', status: 'bumped', version: '0.1.3.0' });
});

test('accepts a brand-new plugin when csproj and changelog match initial version', () => {
    const result = validatePluginVersionChange({
        slug: 'new-plugin',
        changedFiles: ['plugins/new-plugin/build.yaml'],
        headBuildYamlText: makeBuildYaml('0.1.0.0', '0.1.0.0: Initial release'),
        baseBuildYamlText: null,
        headProjectXml: makeProjectXml('0.1.0.0'),
        projectPath: 'plugins/new-plugin/NewPlugin/NewPlugin.csproj'
    });
    assert.deepEqual(result, { slug: 'new-plugin', status: 'bumped', version: '0.1.0.0' });
});
