const http = require('node:http');
const fs = require('node:fs');
const crypto = require('node:crypto');

const [, , portFile, executable] = process.argv;
const bytes = fs.readFileSync(executable);
const sha256 = data => crypto.createHash('sha256').update(data).digest('hex');
const digest = sha256(bytes);
const invalidSigned = Buffer.from(bytes);
const optionalHeader = invalidSigned.readUInt32LE(0x3c) + 24;
const certificateTable = optionalHeader + (invalidSigned.readUInt16LE(optionalHeader) === 0x10b ? 128 : 144);
invalidSigned.writeUInt32LE(invalidSigned.length, certificateTable);
invalidSigned.writeUInt32LE(8, certificateTable + 4);
const packageName = 'TabletDisplay-Setup-win-x64.exe';
const hits = new Map();

const server = http.createServer((request, response) => {
    const [scenario, route, file] = request.url.split('/').slice(1);
    if (request.url === '/api/diagnostics/upload') {
        const chunks = [];
        request.on('data', data => chunks.push(data));
        return request.on('end', () => {
            const body = Buffer.concat(chunks).toString('utf8');
            hits.set('diagnostic-body', body);
            hits.set('diagnostic-uploads', (hits.get('diagnostic-uploads') || 0) + 1);
            const {note} = JSON.parse(body);
            if (note === '限流') response.writeHead(429, {'Retry-After': '17'});
            else if (note === '禁用') response.writeHead(503);
            else response.writeHead(201);
            response.end(JSON.stringify({ok: true, schemaVersion: 1, code: 'SE-7K4M9Q'}));
        });
    }
    if (scenario === 'stats') return response.end(JSON.stringify(Object.fromEntries(hits)));
    hits.set(request.url, (hits.get(request.url) || 0) + 1);
    const base = 'http://127.0.0.1:' + server.address().port + '/' + scenario;
    if (scenario.startsWith('primary-')) {
        if (route === 'latest.json') {
            if (scenario === 'primary-fallback') {
                response.writeHead(503);
                return response.end();
            }
            if (scenario === 'primary-fallback-json') return response.end('{');
            const version = scenario === 'primary-invalid-version' ? 'v9.9.9-beta.1' : 'v0.4.3';
            const asset = scenario === 'primary-invalid' ? '../' + packageName : packageName;
            const sha256 = scenario === 'primary-invalid-hash' ? 'bad-hash'
                : scenario === 'primary-hash-mismatch' ? '0'.repeat(64) : digest.toUpperCase();
            return response.end(JSON.stringify({
                schemaVersion: 1, version, publishedAt: '2026-12-15T00:00:00Z', notes: 'Primary release notes',
                windows: {asset, sha256},
                android: {versionName: '12.13', versionCode: 326, asset: 'TabletDisplay-Android-12.13.apk', sha256: 'a'.repeat(64)}
            }));
        }
        if (route === 'v0.4.3') {
            if (file === packageName) return response.end(bytes);
            if (file === 'SHA256SUMS.txt') return response.end(digest + '  ' + packageName + '\n');
        }
    }
    if (route === 'beta.json') {
        response.setHeader('Content-Type', 'application/json');
        return response.end(JSON.stringify({
            schemaVersion: 1, version: scenario === 'beta-current' ? 'v0.4.2-beta.1' : 'v0.4.3-beta.1',
            publishedAt: '2026-12-04T00:00:00Z', notes: 'Beta test'
        }));
    }
    if (route === 'catalog') {
        const asset = (name, path) => ({ name, browser_download_url: base + '/' + path });
        const row = (tag, flags = {}) => ({
            tag_name: tag,
            draft: false,
            prerelease: false,
            published_at: '2026-11-28T10:00:00Z',
            body: '<b>Update notes</b>\ncontact@example.com token=hidden https://example.com/private',
            assets: [
                scenario === 'wrong-arch' ? asset('TabletDisplay-Setup-win-arm64.exe', 'package') :
                    scenario === 'wrong-source' ? {name: packageName, browser_download_url: 'http://example.invalid/setup.exe'} :
                        asset(packageName, 'package'),
                ...(scenario === 'missing-list' ? [] : [asset('SHA256SUMS.txt', 'sums')]),
                asset('TabletDisplay-Android-v12.11.apk', 'android')
            ],
            ...flags
        });
        let catalog = [
            row('v8.0.0', {draft: true}),
            row('v0.4.2-beta.1', {prerelease: true}),
            row('v9.0.0-beta.2'),
            row('v0.4.3'),
            row('0.4.0')
        ];
        if (scenario === '503' || scenario === '404') {
            response.writeHead(Number(scenario));
            return response.end();
        }
        if (scenario === 'current') catalog = [row('v0.4.0'), row('0.2.9')];
        if (scenario === 'only-test') catalog = catalog.slice(0, 3);
        if (scenario === 'empty') catalog = [];
        if (scenario === 'wrong-version') catalog = [row('v0.4.4')];
        if (scenario === 'timeout') return;
        const send = () => response.end(JSON.stringify(catalog));
        return scenario === 'slow' ? setTimeout(send, 1400) : send();
    }
    if (route === 'sums') {
        const name = scenario === 'missing-line' ? 'other.exe' : packageName;
        return response.end('\ufeff' + (scenario === 'bad-signature' ? sha256(invalidSigned) : digest) + '  ' + name + '\r\n');
    }
    if (route === 'package') {
        if (scenario === 'bad-signature') return response.end(invalidSigned);
        if (scenario === 'redirect') {
            response.writeHead(302, { Location: base + '/download' });
            return response.end();
        }
        if (scenario === 'bad-redirect') {
            response.writeHead(302, { Location: 'http://example.invalid/file' });
            return response.end();
        }
        if (scenario === 'tamper') {
            const changed = Buffer.from(bytes);
            changed[0] ^= 0xff;
            return response.end(changed);
        }
        return response.end(bytes);
    }
    if (route === 'download') return response.end(bytes);
    response.writeHead(404);
    response.end();
});
server.listen(0, '127.0.0.1', () => fs.writeFileSync(portFile, String(server.address().port)));
