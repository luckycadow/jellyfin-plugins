// Copyright (C) 2026 Eric Cadow
// SPDX-License-Identifier: GPL-3.0-or-later

import { readFile } from 'node:fs/promises';

/**
 * Minimal parser for Jellyfin plugin build.yaml files supporting
 * quoted/unquoted scalars (with escapes and trailing comments),
 * literal (|) and folded (>) block scalars, and string lists.
 */
export function parseBuildYaml(content) {
    const result = {};
    const lines = content.replace(/\r\n/g, '\n').split('\n');
    let i = 0;

    while (i < lines.length) {
        const line = lines[i];
        if (!line.trim() || line.trimStart().startsWith('#')) {
            i++;
            continue;
        }

        const match = /^([A-Za-z0-9_]+):\s*(.*)$/.exec(line);
        if (!match) {
            throw new Error(`Unsupported line in build.yaml (line ${i + 1}): ${line}`);
        }

        const [, key, rawTail] = match;
        const rawValue = stripTrailingComment(rawTail).trim();

        if (/^[|>][+-]?$/.test(rawValue)) {
            const style = rawValue[0];
            i++;
            const blockLines = [];
            let indent = null;
            while (i < lines.length) {
                const current = lines[i];
                if (current.trim() === '') {
                    blockLines.push('');
                    i++;
                    continue;
                }
                const leadingSpaces = /^ +/.exec(current)?.[0].length ?? 0;
                if (leadingSpaces === 0) break;
                if (indent === null) indent = leadingSpaces;
                blockLines.push(current.slice(Math.min(indent, leadingSpaces)));
                i++;
            }
            result[key] = style === '>' ? foldBlockLines(blockLines) : blockLines.join('\n').trim();
            continue;
        }

        if (rawValue === '') {
            i++;
            const list = [];
            while (i < lines.length) {
                if (!lines[i].trim() || lines[i].trimStart().startsWith('#')) {
                    i++;
                    continue;
                }
                const itemMatch = /^\s*-\s+(.*)$/.exec(lines[i]);
                if (!itemMatch) break;
                list.push(unquote(stripTrailingComment(itemMatch[1]).trim()));
                i++;
            }
            result[key] = list;
            continue;
        }

        result[key] = unquote(rawValue);
        i++;
    }

    return result;
}

function foldBlockLines(blockLines) {
    const paragraphs = [];
    let current = [];

    for (const line of blockLines) {
        if (line.trim() === '') {
            if (current.length > 0) {
                paragraphs.push(current.join(' '));
                current = [];
            }
        } else {
            current.push(line.trim());
        }
    }
    if (current.length > 0) {
        paragraphs.push(current.join(' '));
    }

    return paragraphs.join('\n').trim();
}

function stripTrailingComment(value) {
    let inSingle = false;
    let inDouble = false;
    for (let i = 0; i < value.length; i++) {
        const ch = value[i];
        if (inDouble) {
            if (ch === '\\' && i + 1 < value.length) {
                i++;
            } else if (ch === '"') {
                inDouble = false;
            }
        } else if (inSingle) {
            if (ch === "'" && value[i + 1] === "'") {
                i++;
            } else if (ch === "'") {
                inSingle = false;
            }
        } else {
            if (ch === '"') {
                inDouble = true;
            } else if (ch === "'") {
                inSingle = true;
            } else if (ch === '#' && (i === 0 || /\s/.test(value[i - 1]))) {
                return value.slice(0, i);
            }
        }
    }
    return value;
}

function unquote(value) {
    if (value.startsWith('"') && value.endsWith('"') && value.length >= 2) {
        return value.slice(1, -1).replace(/\\(["\\nt])/g, (_, esc) => {
            if (esc === 'n') return '\n';
            if (esc === 't') return '\t';
            return esc;
        });
    }
    if (value.startsWith("'") && value.endsWith("'") && value.length >= 2) {
        return value.slice(1, -1).replace(/''/g, "'");
    }
    return value;
}

export async function loadBuildYaml(filePath) {
    const content = await readFile(filePath, 'utf8');
    return parseBuildYaml(content);
}
