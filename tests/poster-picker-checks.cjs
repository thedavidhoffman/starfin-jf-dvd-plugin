// Isolated controller checks; no Jellyfin server or image downloads required.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const html = fs.readFileSync(require('node:path').join(__dirname,
    '../src/Starfin.Dvd.Plugin/Configuration/configPage.html'), 'utf8');
const source = html.slice(html.indexOf('        function createIdentifyController()'),
    html.indexOf('        var identifyController ='));

class Element {
    constructor() {
        this.children = []; this.open = false; this.isConnected = true;
        this.classList = { add() {}, remove() {} };
    }
    append(...children) { this.children.push(...children); }
    appendChild(child) { this.children.push(child); return child; }
    replaceChildren() { this.children = []; }
    addEventListener(name, handler) { (this.listeners ??= {})[name] = handler; }
    showModal() { this.open = true; }
    close() { this.open = false; }
    focus() {}
    querySelector() { return null; }
    querySelectorAll() { return []; }
}

async function savedPosterCannotCloseReplacementDialog() {
    const elements = {};
    let releaseRefresh, refreshStarted;
    const started = new Promise(resolve => { refreshStarted = resolve; });
    const context = {
        AbortController,
        active: true, epoch: 1,
        el: id => elements[id] ??= new Element(),
        node: (_, __, textContent) => Object.assign(new Element(), { textContent }),
        button: (label, click) => Object.assign(new Element(), { label, click }),
        text: (id, value) => { context.el(id).textContent = value; },
        document: { createElement: () => new Element() },
        URL: { revokeObjectURL() {} },
        ApiClient: { getUrl: path => path, accessToken: () => '' },
        fetch: async () => ({ ok: false }),
        errorMessage: error => error.message,
        api: async (_, route) => route.endsWith('/Apply') ? {} : {
            results: [{ candidateId: 'poster', providerName: 'Test', previewPath: 'preview', width: 1000, height: 1500 },
                { candidateId: 'unknown', providerName: 'Test', previewPath: 'preview' }]
        },
        refreshCatalog: () => { refreshStarted(); return new Promise(resolve => { releaseRefresh = resolve; }); }
    };
    vm.createContext(context);
    vm.runInContext(source + '\nvar picker = createIdentifyController();', context);
    await context.picker.posters('library', { id: 'disc', name: 'Title' });
    assert.equal(elements.metadataResults.children[0].children[1].textContent, '1000 \u00d7 1500');
    const unknown = elements.metadataResults.children[1];
    const image = unknown.children[0], caption = unknown.children[1];
    assert.equal(caption.hidden, true, 'Missing dimensions stay hidden until the image loads');
    image.naturalWidth = 0; image.naturalHeight = 0; image.onload();
    assert.equal(caption.hidden, true, 'An undecodable image does not show zero dimensions');
    image.naturalWidth = 1200; image.naturalHeight = 1800; image.onload();
    assert.equal(caption.textContent, '1200 \u00d7 1800');
    assert.equal(caption.hidden, false);
    image.isConnected = false; image.naturalWidth = 900; image.onload();
    assert.equal(caption.textContent, '1200 \u00d7 1800', 'Detached page images cannot update captions');
    assert.equal(elements.metadataResults.children[0].children[0].onload, undefined,
        'Provider dimensions take precedence over preview dimensions');
    assert.equal(elements.metadataResults.children[0].children[0].alt, 'Poster option for Title');
    const saving = elements.metadataResults.children[0].children[2].click();
    await started;
    // pagehide disposes the old controller state; pageshow reuses its DOM.
    context.active = false; context.epoch++;
    context.picker.dispose();
    context.active = true;
    await context.picker.posters('library', { id: 'other', name: 'Other title' });
    image.isConnected = true; image.onload();
    assert.equal(caption.textContent, '1200 \u00d7 1800', 'Old dialog image callbacks are ignored');
    releaseRefresh();
    await saving;
    assert.equal(elements.metadataDialog.open, true, 'Old save must not close the replacement picker');
    assert.equal(elements.metadataDisc.textContent, 'Other title');
    assert.equal(elements.metadataClose.disabled, false);
}

async function abandonedPreviewRequestsAreCancelled() {
    const elements = {}, requests = [];
    const context = {
        AbortController, active: true, epoch: 1,
        el: id => elements[id] ??= new Element(),
        node: () => new Element(),
        button: (label, click) => Object.assign(new Element(), { label, click }),
        text: (id, value) => { context.el(id).textContent = value; },
        document: { createElement: () => new Element() },
        URL: { revokeObjectURL() {}, createObjectURL() { throw Error('Cancelled preview was published'); } },
        ApiClient: { getUrl: path => path, accessToken: () => '' },
        // Hold response bodies to exercise cancellation after headers arrive.
        fetch: async (_, { signal }) => ({ ok: true, blob: () => new Promise(resolve => requests.push({ signal, resolve })) }),
        errorMessage: error => error.message,
        api: async () => ({ results: Array.from({ length: 13 }, (_, i) => ({ candidateId: String(i), previewPath: 'preview' })) })
    };
    vm.createContext(context);
    vm.runInContext(source + '\nvar picker = createIdentifyController();', context);
    await context.picker.posters('library', { id: 'disc', name: 'Title' });
    await new Promise(setImmediate);
    assert.equal(requests.length, 12);
    elements.metadataResults.children.at(-1).children[2].click();
    await new Promise(setImmediate);
    assert.ok(requests.slice(0, 12).every(r => r.signal.aborted), 'Next page cancels preceding downloads');
    assert.equal(requests[12].signal.aborted, false, 'New page has a fresh signal');
    elements.metadataClose.listeners.click();
    assert.equal(requests[12].signal.aborted, true, 'Closing cancels current-page downloads');
    requests.forEach(r => r.resolve({}));
    await Promise.resolve();
    await context.picker.posters('library', { id: 'disc', name: 'Title' });
    await new Promise(setImmediate);
    assert.ok(requests.slice(13).every(r => !r.signal.aborted), 'Reopening starts fresh requests');
    context.picker.dispose();
    assert.ok(requests.every(r => r.signal.aborted), 'Page disposal cancels downloads too');
    requests.slice(13).forEach(r => r.resolve({}));
    await Promise.resolve();
}

Promise.resolve().then(savedPosterCannotCloseReplacementDialog).then(abandonedPreviewRequestsAreCancelled).then(() => {
    console.log('PASS poster dimensions, dialog lifetime and preview request cancellation');
}).catch(error => { console.error(error); process.exitCode = 1; });
