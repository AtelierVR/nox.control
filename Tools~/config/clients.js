'use strict';

/**
 * Every place a client can keep its MCP server list, in the order they are tried: the
 * workspace first (a project pin wins over a global one), then the globals of each
 * client. Mirrors `McpClients.All()` of nox.control, with the Windows and Linux paths.
 *
 * A file is only a candidate: `find()` keeps the ones that really exist and that
 * declare an HTTP server, so a client that keeps an unrelated list is skipped.
 */

const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

/** Home folder of the user. */
function home() {
    return process.env.USERPROFILE
        || os.homedir();
}

/** Roaming application data: %APPDATA% on Windows, ~/.config everywhere else. */
function appData() {
    return process.env.APPDATA
        || path.join(home(), '.config');
}

/**
 * Candidate files, most specific first.
 * `urlKey` is the JSON key the client reads the endpoint from; Claude Desktop only
 * speaks stdio, so it has no file here.
 */
function all(workspace = process.cwd()) {
    return [
        {
            id: 'workspace',
            name: 'this workspace',
            file: path.join(workspace, '.vscode', 'mcp.json'),
        },
        {
            id: 'vscode',
            name: 'VS Code',
            file: path.join(appData(), 'Code', 'User', 'mcp.json'),
        },
        {
            id: 'vscode-insiders',
            name: 'VS Code Insiders',
            file: path.join(appData(), 'Code - Insiders', 'User', 'mcp.json'),
        },
        {
            id: 'cursor',
            name: 'Cursor',
            file: path.join(home(), '.cursor', 'mcp.json'),
        },
        {
            id: 'windsurf',
            name: 'Windsurf',
            file: path.join(home(), '.codeium', 'windsurf', 'mcp_config.json'),
        },
        {
            id: 'gemini',
            name: 'Gemini CLI',
            file: path.join(home(), '.gemini', 'settings.json'),
        },
        {
            id: 'claude-code',
            name: 'Claude Code',
            file: path.join(home(), '.claude.json'),
        },
        {
            id: 'cline',
            name: 'Cline',
            file: path.join(appData(), 'Code', 'User', 'globalStorage', 'saoudrizwan.claude-dev', 'settings', 'cline_mcp_settings.json'),
        },
    ];
}

function readJson(file) {
    try {
        return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
    } catch {
        return null;
    }
}

/** The servers block of a client file: VS Code uses `servers`, the others `mcpServers`. */
function servers(json) {
    if (!json || typeof json !== 'object') return {};
    return json.servers || json.mcpServers || {};
}

/** Endpoint of one server entry, whatever key its client reads it from. */
function endpointOf(cfg) {
    if (!cfg || cfg.command)
        return null; // stdio entry: no endpoint to reuse

    const url = cfg.url || cfg.httpUrl || cfg.serverUrl;
    if (!url || !/^https?:\/\//i.test(url))
        return null;

    const auth = (cfg.headers && (cfg.headers.Authorization || cfg.headers.authorization)) || '';

    return { url, token: auth.replace(/^Bearer\s+/i, '') };
}

/**
 * First declared endpoint, preferring the `nox` server over any other one.
 * `explicit` is a file given with `--config`.
 * Returns `{ name, url, token, source }` or `null`.
 */
function find(explicit) {
    const targets = explicit
        ? [{ id: 'explicit', name: 'config file', file: path.resolve(explicit) }]
        : all();

    let fallback = null;

    for (const target of targets) {
        const entries = servers(readJson(target.file));

        for (const [name, cfg] of Object.entries(entries)) {
            const endpoint = endpointOf(cfg);
            if (!endpoint) continue;

            const found = {
                ...endpoint,
                name,
                client: target.name,
                source: target.file
            };
            if (/^nox$/i.test(name))
                return found;
            fallback = fallback || found;
        }
    }

    return fallback;
}

module.exports = { all, find, endpointOf, servers, readJson };
