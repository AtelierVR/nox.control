'use strict';

/**
 * The configuration the control server writes for itself: `config.json` of the Nox data
 * folder (`Nox.CCK.Utils.Config`). It is the fallback when no MCP client file declares a
 * `nox` server, and the preferred source of the token even when one does, because the
 * server regenerates it and the copy in a client file goes stale.
 *
 * Keys read here (the `settings.control.*` ones):
 *   _token       bearer token of the HTTP endpoint
 *   port         listening port (50000 by default)
 *   listen_host  host used in the endpoint (localhost by default)
 */

const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const DEFAULT_PORT = 50000;
const DEFAULT_HOST = 'localhost';

/** Nox data folder: %APPDATA%\.nox on Windows, ~/.config/nox elsewhere. */
function folder() {
    if (process.env.NOX_CONTROL_CONFIG) 
        return path.dirname(process.env.NOX_CONTROL_CONFIG);

    if (process.platform === 'win32')
        return path.join(process.env.APPDATA 
            || path.join(os.homedir(), 'AppData', 'Roaming'), '.nox');

    return path.join(
        process.env.XDG_CONFIG_HOME 
        || path.join(os.homedir(), '.config'), 
        'nox'
    );
}

/** Path of the configuration file, overridable with NOX_CONTROL_CONFIG. */
function file() {
    return process.env.NOX_CONTROL_CONFIG 
    || path.join(folder(), 'config.json');
}

function read() {
    try {
        return JSON.parse(
            fs.readFileSync(file(), 'utf8')
                .replace(/^\uFEFF/, '')
        );
    } catch {
        return null;
    }
}

/** One `settings.control.*` value, nested (`settings.control.port`) or flat. */
function value(json, key) {
    if (!json) return undefined;

    const nested = json.settings 
        && json.settings.control 
        && json.settings.control[key];
    return nested !== undefined 
        ? nested 
        : json['settings.control.' + key];
}

/** Host usable in a URL: a wildcard bind means "every interface", so dial localhost. */
function host(json) {
    const configured = value(json, 'listen_host');
    if (!configured || ['*', '+', '0.0.0.0', '::', '[::]'].includes(configured)) 
        return DEFAULT_HOST;
    return configured;
}

/**
 * Endpoint and token of the running server, or `null` when the file is missing or has
 * no token yet (the server creates it on first start).
 */
function endpoint() {
    const json = read();
    if (!json) 
        return null;

    const token = value(json, '_token');
    if (!token) 
        return null;

    const port = Number(value(json, 'port')) 
        || DEFAULT_PORT;

    return {
        url: `http://${host(json)}:${port}/mcp`,
        token,
        source: file(),
    };
}

module.exports = { 
    folder, 
    file, 
    read, 
    value, 
    endpoint
};
