const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const source = fs.readFileSync(process.argv[2] || require('node:path').join(__dirname,'../ControlPanel.html'), 'utf8');
const start = source.indexOf("const releaseDetails = byId('release-details');");
const stop = source.indexOf('readAudioMode();', start);
assert.ok(start > 0 && stop > start);
const responseReader = source.slice(source.indexOf('const responsePaths'), source.indexOf('const endpoint ='));
const json = (data, status = 200) => new Response(JSON.stringify(data), {
    status, headers: {'Content-Type': 'application/json; charset=utf-8'}
});
const elements = new Map();
const element = id => {
    if (!elements.has(id)) {
        elements.set(id, {
            textContent: '', value: '', open: false, hidden: false, disabled: false,
            children: [],
            replaceChildren(...children) { this.children = children; },
            append(...children) { this.children.push(...children); },
            setAttribute() {},
            removeAttribute(name) { delete this[name]; },
            showModal() { this.open = true; },
            close() { this.open = false; this.onClose?.(); },
            addEventListener(event, action) { this[event === 'close' ? 'onClose' : event] = action; }
        });
    }
    return elements.get(id);
};
const idle = {currentVersion: '0.4.0', state: 'offline', message: '当前离线', canApply: false};
const offered = {
    ...idle, state: 'available', message: '有可用的正式更新', canApply: true, remind: true,
    newVersion: '0.4.1', notes: '<strong>Update</strong>', androidHint: '覆盖安装同签名 APK', androidVersion: '12.11'
};

(async () => {
    const requests = [];
    let pending = idle;
    const context = vm.createContext({
        byId: element,
        endpoint: (route, data) => route + '?' + new URLSearchParams(data || {}),
        showStatus: (node, text) => { node.textContent = text || ''; node.hidden = !text; },
        setInterval() {},
        async fetch(url, options) {
            requests.push({url, options});
            const status = pending;
            return json(status);
        }
    });
    vm.runInContext(responseReader, context);
    const previewStart = source.indexOf("const diagnosticDialog =");
    vm.runInContext(source.slice(previewStart, start), context);
    vm.runInContext(source.slice(start, stop), context);
    await new Promise(setImmediate);
    assert.equal(element('release-details').open, false);
    assert.equal(element('release-status').textContent, '当前离线');

    assert.match(source, /<dialog id="release-dialog" aria-labelledby="release-dialog-title">/);
    element('diagnostic-dialog').open = true;
    pending = offered;
    await vm.runInContext('readRelease()', context);
    assert.equal(element('release-dialog').open, false);
    element('diagnostic-dialog').close();
    await vm.runInContext('readRelease()', context);
    assert.equal(element('release-dialog').open, true);
    assert.equal(element('release-dialog-version').textContent, '0.4.0 → 0.4.1');
    assert.equal(element('release-dialog-notes').textContent, offered.notes);
    assert.equal(element('release-details').open, true);
    assert.equal(element('release-offer').hidden, false);
    assert.equal(element('release-notes').textContent, offered.notes);
    assert.match(element('release-android').textContent, /12\.11.*同签名/);
    assert.ok(requests.every(request => !request.options));

    pending = {...offered, remind: false};
    await element('release-defer').click();
    assert.equal(element('release-details').open, false);
    assert.equal(element('release-dialog').open, false);
    assert.equal(element('release-offer').hidden, true);
    assert.equal(requests.at(-1).options.method, 'POST');
    assert.match(requests.at(-1).url, /update\/defer\?version=0\.4\.1/);

    pending = {...offered, state: 'checking', busy: true, canApply: false};
    await element('release-check').click();
    assert.equal(element('release-dialog').open, false);
    pending = offered;
    await vm.runInContext('readRelease()', context);
    assert.equal(element('release-dialog').open, true);
    assert.equal(element('release-details').open, true);
    assert.equal(element('release-offer').hidden, false);

    pending = {...offered, remind: false};
    await element('release-dialog-defer').click();
    assert.equal(element('release-dialog').open, false);
    assert.equal(element('release-details').open, false);
    assert.equal(requests.at(-1).options.method, 'POST');
    assert.match(requests.at(-1).url, /update\/defer\?version=0\.4\.1/);
    pending = offered;
    await element('release-check').click();
    pending = {...offered, remind: false, ignored: true};
    await element('release-dialog-ignore').click();
    assert.equal(element('release-dialog').open, false);
    assert.equal(element('release-details').open, false);
    assert.equal(requests.at(-1).options.method, 'POST');
    assert.match(requests.at(-1).url, /update\/ignore\?version=0\.4\.1/);
    pending = offered;
    await element('release-check').click();
    assert.equal(element('release-dialog').open, true);
    element('release-dialog-close').click();
    await vm.runInContext('readRelease()', context);
    assert.equal(element('release-dialog').open, false);
    pending = {...offered, state: 'downloading', busy: true, canApply: false,
        message: '正在下载', received: 1048576, total: 4194304};
    await element('release-apply').click();
    assert.equal(element('release-dialog').open, true);
    assert.equal(element('release-dialog-progress').hidden, false);
    assert.equal(element('release-dialog-progress').value, 25);
    assert.match(element('release-dialog-status').textContent, /25%.*1\.0 MB \/ 4\.0 MB/);
    assert.equal(element('release-dialog-apply').disabled, true);
    pending.received *= 2;
    await vm.runInContext('readRelease()', context);
    assert.equal(element('release-dialog-progress').value, 50);
    pending = {...pending, state: 'verifying', message: '正在校验'};
    await vm.runInContext('readRelease()', context);
    assert.equal(element('release-dialog-progress').hidden, false);
    assert.equal(element('release-dialog-progress').value, undefined);
    pending = {...offered, state: 'waiting-stream', message: '已校验，等待串流结束后覆盖安装'};
    await vm.runInContext('readRelease()', context);
    assert.equal(element('release-dialog-apply').textContent, '继续安装');
    await element('release-dialog-apply').click();
    assert.match(requests.at(-1).url, /update\/apply\?version=0\.4\.1/);
    assert.equal(element('release-apply').textContent, '继续安装');
    assert.match(element('release-status').textContent, /等待串流结束/);
    console.log('PASS release dialog opens and renders text, tracks download progress, and supports defer, ignore and manual checks');
    pending = {...offered, newVersion: '0.4.1-beta.2', currentVersion: '0.4.1-beta.1', currentChannel: 'beta', offerChannel: 'beta'};
    await element('release-check-beta').click();
    assert.equal(requests.at(-1).options.method, 'POST');
    assert.match(requests.at(-1).url, /update\/check-beta\?/);
    assert.match(element('release-version').textContent, /0\.4\.1-beta\.1.*内测/);
    assert.match(element('release-target').textContent, /0\.4\.1-beta\.2/);
    assert.equal(element('release-dialog-title').textContent, '发现内测新版本');
    console.log('PASS beta check requires a separate button and displays beta channel and version');
    requests.length = 0;
    assert.equal(requests.length, 0);
    const raw = '{"note":"<b>反馈</b>","payload":{}}';
    pending = {preview: {IsValid: true, Json: raw, Utf8ByteCount: Buffer.byteLength(raw)}, ticket: 'once'};
    element('diagnostics-upload').click();
    await new Promise(setImmediate);
    assert.equal(element('diagnostic-dialog').open, true);
    assert.deepEqual(requests.map(request => request.url), ['diagnostics/upload-preview?']);
    assert.equal(element('diagnostic-json').textContent, raw);
    assert.match(element('diagnostic-preview-size').textContent, new RegExp('^' + Buffer.byteLength(raw)));
    element('diagnostic-note').value = '改了';
    element('diagnostic-note').input();
    await element('diagnostic-confirm').click();
    assert.equal(requests.length, 1);
    element('diagnostic-preview').click();
    await new Promise(setImmediate);
    assert.equal(JSON.parse(requests.at(-1).options.body).note, '改了');
    pending = {Success: true, Code: 'SE-7K4M9Q'};
    await element('diagnostic-confirm').click();
    assert.equal(requests.at(-1).url, 'diagnostics/upload?');
    assert.equal(JSON.parse(requests.at(-1).options.body).ticket, 'once');
    assert.match(element('diagnostic-message').textContent, /SE-7K4M9Q.*30 天/);
    assert.equal(element('diagnostic-copy').hidden, false);
    console.log('PASS diagnostic UI shows the exact preview and requires fresh explicit confirmation');
    assert.match(source, /renderOrphanedDisplays\(next\.orphanedDisplays\)/);
    const orphanStart = source.indexOf("const orphanCleanup =");
    const orphanEnd = source.indexOf('async function refresh()', orphanStart);
    vm.runInContext('async function refresh() {}\n' + source.slice(orphanStart, orphanEnd), context);
    vm.runInContext('renderOrphanedDisplays({count:1, displays:["DISPLAY31"], canClean:false})', context);
    assert.equal(element('orphan-displays').hidden, false);
    assert.match(element('orphan-displays-summary').textContent, /DISPLAY31.*受保护/);
    assert.equal(element('orphan-displays-clean').disabled, true);
    vm.runInContext('renderOrphanedDisplays({count:1, displays:["DISPLAY31"], canClean:true})', context);
    pending = {removed: 1, deferred: false};
    await element('orphan-displays-clean').click();
    assert.equal(requests.at(-1).url, 'displays/orphans/cleanup?');
    assert.equal(requests.at(-1).options.method, 'POST');
    assert.match(element('orphan-displays-result').textContent, /已清理 1 个/);
    console.log('PASS orphan UI shows unbound display, protection and cleanup result');
    console.log('PASS UI offline is quiet, offer renders as text, later collapses, manual check reopens, apply shows continuation');

    // Verify Microphone toolbar UI: icon toggle, dropdown arrow, highlight state, remembered default device
    const micStart = source.indexOf("const micInstallWrap = byId('mic-install-wrap');");
    const micStop = source.indexOf("const trackpad = byId('trackpad')", micStart);
    assert.ok(micStart > 0 && micStop > micStart, 'mic UI block present in ControlPanel.html');
    const micElements = new Map();
    const makeMicEl = id => {
        if (!micElements.has(id)) {
            const classes = new Set();
            const attrs = {};
            const el = {
                id, textContent: '', value: '', hidden: false, disabled: false,
                dataset: {}, options: [],
                classList: {
                    toggle(name, force) { if (force) classes.add(name); else classes.delete(name); },
                    contains(name) { return classes.has(name); }
                },
                setAttribute(name, val) { attrs[name] = String(val); },
                getAttribute(name) { return attrs[name]; },
                replaceChildren(...items) { this.options = items; },
                addEventListener(event, fn) { this[event] = fn; }
            };
            micElements.set(id, el);
        }
        return micElements.get(id);
    };
    const micRequests = [];
    let micReply = {accepted: true, message: '等待设备确认', mic: {active: false, waiting: true, hasUsableEndpoint: true, endpoints: [{id: 'steam-mic:1', label: 'Steam Streaming Microphone', usable: true}], selectedEndpointId: 'steam-mic:1', gainDb: 0}};
    const micContext = vm.createContext({
        byId: makeMicEl,
        Option: function(text, value) { return {text, value}; },
        readableDeviceName: n => n,
        state: null,
        endpoint: (route, data) => route + '?' + new URLSearchParams(data || {}),
        showStatus: (node, text) => { node.textContent = text || ''; node.hidden = !text; },
        async fetch(url, options) {
            micRequests.push({url, options});
            return json(micReply);
        }
    });
    vm.runInContext(responseReader, micContext);
    vm.runInContext(source.slice(micStart, micStop), micContext);

    // 1. Not installed -> shows install button, hides mic split toolbar
    micContext.state = {micAddon: {state: 'not-installed', busy: false}, mic: {installed: false}};
    vm.runInContext('updateMicControls(state)', micContext);
    assert.equal(makeMicEl('mic-install-wrap').hidden, false);
    assert.equal(makeMicEl('mic-toolbar').hidden, true);

    // 2. Installed & OFF -> shows mic button + dropdown arrow, NOT highlighted, remembers preferred default device
    const installedIdle = {
        available: true, device: 'MatePad', deviceId: 'dev-1', canMic: true,
        secondary: {available: true, device: 'GT6', deviceId: 'dev-2', canMic: true},
        micAddon: {state: 'installed', busy: false},
        mic: {
            installed: true, active: false, waiting: false, hasUsableEndpoint: true,
            preferredSourceDeviceId: 'dev-2', preferredSlot: 2,
            selectedEndpointId: 'vb-cable-a:2', gainDb: 3,
            endpoints: [
                {id: 'steam-mic:1', label: 'Steam Streaming Microphone', usable: true},
                {id: 'vb-cable-a:2', label: 'VB-Audio Cable A', usable: true}
            ]
        }
    };
    micContext.state = installedIdle;
    vm.runInContext('updateMicControls(state)', micContext);
    assert.equal(makeMicEl('mic-install-wrap').hidden, true);
    assert.equal(makeMicEl('mic-toolbar').hidden, false);
    assert.equal(makeMicEl('mic-toggle-btn').classList.contains('mic-active'), false);
    assert.equal(makeMicEl('mic-toggle-btn').getAttribute('aria-pressed'), 'false');
    assert.equal(makeMicEl('mic-source-select').value, '2:dev-2');
    assert.equal(makeMicEl('mic-endpoint-select').value, 'vb-cable-a:2');

    // 3. Dropdown arrow toggles menu visibility
    makeMicEl('mic-menu').hidden = true;
    makeMicEl('mic-menu-toggle').click();
    assert.equal(makeMicEl('mic-menu').hidden, false);
    assert.equal(makeMicEl('mic-menu-toggle').getAttribute('aria-expanded'), 'true');

    // 4. Click mic icon -> starts session with remembered device & highlights button
    await makeMicEl('mic-toggle-btn').click();
    assert.equal(micRequests.at(-1).options.method, 'POST');
    assert.match(micRequests.at(-1).url, /mic\/session\?.*action=start/);
    assert.match(micRequests.at(-1).url, /screen=2/);
    assert.equal(makeMicEl('mic-toggle-btn').classList.contains('mic-waiting'), true);

    // 5. Active state highlights button green (.mic-active) and clicking again stops immediately
    micContext.state = {...installedIdle, mic: {...installedIdle.mic, active: true, waiting: false}};
    vm.runInContext('updateMicControls(state)', micContext);
    assert.equal(makeMicEl('mic-toggle-btn').classList.contains('mic-active'), true);
    assert.equal(makeMicEl('mic-toggle-label').textContent, '采集中');
    micReply = {ok: true, mic: {...installedIdle.mic, active: false, waiting: false}};
    await makeMicEl('mic-toggle-btn').click();
    assert.match(micRequests.at(-1).url, /mic\/session\?.*action=stop/);
    assert.equal(makeMicEl('mic-toggle-btn').classList.contains('mic-active'), false);
    console.log('PASS mic UI supports icon toggle, dropdown device memory, highlight state, and stop');

    const device = {id:'00000000-0000-0000-0000-000000000001', name:'REDMI K Pad'};
    const warnings = [];
    const secret = 'fixture-secret';
    let reply;
    const devices = vm.createContext({
        byId: element, state: {}, linkRequests: new Map(), pairControls: [{retry() {}}],
        setTimeout, clearTimeout, updateCards() {}, readableDeviceName: name => name,
        document: {createElement: () => ({
            setAttribute() {}, append(...children) { this.children = children; }
        })},
        console: {warn: (...args) => warnings.push(args)},
        endpoint: route => '/' + route + '?key=' + secret,
        showStatus: (node, text) => { node.textContent = text; },
        async fetch() { if (reply instanceof Error) throw reply; return reply; }
    });
    vm.runInContext(responseReader + source.slice(source.indexOf("const scanButton ="),
        source.indexOf('function updateCards()')), devices);
    const fresh = '控制台会话已失效，请关闭旧页面并从系统托盘重新打开控制面板';
    const incomplete = '控制台未返回完整的连接结果，请先查看设备连接状态，再重试';
    // Verify simplified layout: single upload feedback button, merged scan button, dedicated plugins tab
    assert.ok(!source.includes('id="diagnostics-download"'), 'local diagnostic download button removed');
    assert.ok(!source.includes('id="feedback-preview"'), 'separate feedback preview button removed');
    assert.ok(source.includes('id="diagnostics-upload"'), 'single diagnostic upload button kept');
    assert.ok(!source.includes('id="scan-usb"'), 'separate USB scan button merged');
    assert.ok(source.includes('data-tab="plugins"') && source.includes('id="plugins"'), 'plugins tab present');
    assert.ok(source.includes('id="plugin-mic"') && source.includes('id="plugin-camera"'), 'mic and camera plugins grouped under plugins tab');
    console.log('PASS simplified UI keeps single feedback upload, merged scan button, and dedicated plugins tab');

    reply = new Response(null, {status:200});
    await element('scan-devices').onclick();
    assert.match(element('scan-status').textContent, /TD_PANEL_EMPTY/);
    console.log('PASS merged scan empty response reports TD_PANEL_EMPTY');
    const failureCases = [
        ...[403, 500, 400, 204, 200].map(status =>
            ['empty ' + status, new Response(null, {status}), status === 403 ? fresh : incomplete, 'empty']),
        ['structured 403', json({code:'session_expired', error:fresh}, 403), fresh, 'http'],
        ['structured 500', json({error:'控制台处理请求时出错，请重试。'}, 500), '控制台处理请求时出错，请重试。', 'http'],
        ['structured 409', json({message:'设备没有确认连接邀请。'}, 409), '设备没有确认连接邀请。', 'http'],
        ['structured 503', json({error:'暂时无法访问设备所在网络。'}, 503), '暂时无法访问设备所在网络。', 'http'],
        ['truncated JSON', new Response('{"slot":', {headers:{'Content-Type':'application/json'}}), incomplete, 'parse'],
        ['HTML', new Response('<html>Oops</html>', {headers:{'Content-Type':'text/html'}}), incomplete, 'content-type'],
        ['whitespace', new Response('  '), incomplete, 'empty'],
        ['wrong content type', new Response('{"slot":1}'), incomplete, 'content-type'],
        ['non-object JSON', json([1]), incomplete, 'shape'],
        ['missing connection slot', json({}), incomplete, 'shape'],
        ['network rejection', new TypeError('Failed to fetch ' + secret),
            '无法连接控制台，请检查「屏幕扩展」控制台是否仍在运行。', 'network']
    ];
    for (const [name, response, message, stage] of failureCases) {
        reply = json({devices:[device]});
        await element('scan-devices').onclick();
        const [label, connect] = element('discovered-list').children[0].children;
        assert.equal(label.textContent, device.name);
        reply = response;
        await connect.onclick();
        assert.equal(element('scan-status').textContent, message + ' [v__BUILD_VERSION__ TD_PANEL_' + stage.toUpperCase().replaceAll('-', '_') + ']', name);
        assert.doesNotMatch(message, /Unexpected end of JSON input|Failed to execute/);
        assert.equal(element('discovered-list').children[0].children[0].textContent, device.name);
        const entry = warnings.at(-1)[1];
        assert.equal(entry.path, '/devices/connect');
        assert.equal(entry.stage, stage);
        assert.equal(entry.status, response.status || 0);
        assert.equal(typeof entry.length, 'number');
        console.log('PASS connection response ' + name);
    }
    assert.ok(!JSON.stringify(warnings).includes(secret));
    reply = json({slot:1});
    await element('discovered-list').children[0].children[1].onclick();
    assert.match(element('scan-status').textContent, /正在连接「REDMI K Pad」/);
    assert.equal(devices.linkRequests.get(1).id, device.id);
    console.log('PASS valid 200 connection reaches the pending state');
    reply = new Response(null, {status:204});
    assert.equal(await vm.runInContext("fetchPanel('/touch').then(r => readPanelJson(r, '失败', {emptyStatus:204}))", devices), null);
    console.log('PASS control endpoint accepts an empty 204');
})().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
