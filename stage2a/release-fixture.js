const http = require('node:http');
const fs = require('node:fs');
const [portFile, archiveFile, sumsFile] = process.argv.slice(2);
const archive = fs.readFileSync(archiveFile);
const sums = fs.readFileSync(sumsFile);
const hits = [];
const server = http.createServer((req, res) => {
    const url = new URL(req.url, 'http://127.0.0.1');
    hits.push(url.pathname);
    const [, mode, file] = url.pathname.split('/');
    const base = 'http://127.0.0.1:' + server.address().port + '/' + mode;
    const pack = { name: 'TabletDisplay-VirtualCamera-win-x64.zip', browser_download_url: base + '/archive' };
    const checksum = { name: 'SHA256SUMS.txt', browser_download_url: base + '/sums' };
    if (mode === 'hits') return res.end(JSON.stringify(hits));
    if (file === 'releases') {
        const stable = { tag_name: "v0.3.0", draft: false, prerelease: false, assets: [pack, checksum] };
        const draft = { tag_name: "v0.3.2", draft: true, prerelease: false, assets: [pack, checksum] };
        const preview = { tag_name: "v0.3.1", draft: false, prerelease: true, assets: [pack, checksum] };
        if (mode === 'http-error') { res.writeHead(503); return res.end(); }
        if (mode === 'preview-tag') return res.end(JSON.stringify(['v0.3.1-rc.1', 'v0.3.1-beta', undefined].map(tag_name => ({ ...stable, tag_name }))));
        if (mode === 'missing-asset') stable.assets = [pack];
        if (mode === 'foreign') pack.browser_download_url = 'http://127.0.0.1:1/archive';
        return res.end(JSON.stringify(mode === 'no-release' ? [draft, preview, {draft:false,prerelease:false,assets:[]}] : [stable]));
    }
    if (file === 'sums') return res.end(mode === 'missing-line' ? 'unrelated' : sums);
    if (file === 'archive') {
        if (mode === 'redirect') {
            res.writeHead(302, { Location: base + '/bytes' });
            return res.end();
        }
        if (mode === 'tampered') return res.end(Buffer.concat([archive, Buffer.from('x')]));
        return res.end(archive);
    }
    if (file === 'bytes') return res.end(archive);
    res.writeHead(404);
    res.end();
});
server.listen(0, '127.0.0.1', () => fs.writeFileSync(portFile, String(server.address().port)));
