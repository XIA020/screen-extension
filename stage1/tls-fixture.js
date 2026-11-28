const fs = require('node:fs');
const https = require('node:https');
const path = require('node:path');
const directory = process.argv[2];
const file = name => path.join(directory, name);
let connections = 0;
const server = https.createServer({
    key: fs.readFileSync(file('fixture-a.key')),
    cert: fs.readFileSync(file('fixture-a.pem')),
    minVersion: 'TLSv1.2', maxVersion: 'TLSv1.2'
}, (request, response) => {
    request.resume();
    request.on('end', () => {
        const fixtureStatus = Number(fs.readFileSync(file('status'), 'ascii'));
        const code = fixtureStatus === 290 ? 200 : fixtureStatus;
        const body = code !== 200 ? {} : request.method === 'POST' ?
            {ok:true, session_id:fixtureStatus === 290 ? 43 : 42, mode:'both', active_mode:'both'} :
            {ok:true, live_audio_source_switch_config:true, sessions:[]};
        const json = JSON.stringify(body);
        response.writeHead(code, {'Content-Type':'application/json', 'Content-Length':Buffer.byteLength(json)});
        response.end(json);
    });
});
server.on('secureConnection', () => fs.writeFileSync(file('connections'), String(++connections)));
server.listen(0, '127.0.0.1', () => process.stdout.write(String(server.address().port) + '\n'));
