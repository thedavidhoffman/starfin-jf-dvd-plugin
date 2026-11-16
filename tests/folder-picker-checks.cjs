// Exercise the real page script with a small DOM and Jellyfin API/dialog boundary double.
const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
class Element {
    constructor() { this.children = []; this.events = {}; this.style = {}; this.disabled = false; }
    addEventListener(name, fn) { (this.events[name] ||= []).push(fn); }
    append(...items) { items.forEach(x => { x.parent = this; this.children.push(x); }); }
    appendChild(item) { this.append(item); }
    replaceChildren() { this.children = []; }
    remove() { this.parent.children = this.parent.children.filter(x => x !== this); }
    async fire(name) { for (const fn of this.events[name] || []) await fn({ preventDefault() {} }); }
}
const nodes = new Map();
const node = id => { if (!nodes.has(id)) nodes.set(id, new Element()); return nodes.get(id); };
const page = new Element(); page.querySelector = id => node(id.slice(1));
const dialogs = [], requests = [];
let catalog = { libraries: [] }, initial = () => Promise.resolve({ Path: 'C:\\' });
const idle = { state: 'idle', running: false };
const context = {
    document: { querySelector: () => page, createElement: () => new Element() },
    window: { confirm: () => true }, setTimeout: () => 1, clearTimeout() {},
    Dashboard: { DirectoryBrowser: class {
        constructor() { dialogs.push(this); }
        show(options) { this.options = options; this.closed = false; }
        close() { this.closed = true; }
    } },
    ApiClient: {
        getUrl: path => '/jellyfin/' + path,
        getJSON: () => initial(), getDrives: async () => [{ Path: 'C:\\' }],
        ajax: async options => {
            requests.push(options);
            if (options.type === 'PUT') {
                catalog.libraries = JSON.parse(options.data).map((lib, i) => ({ ...lib, id: 'saved-' + i, name: 'Library', enabled: true, discs: [] }));
                return [];
            }
            if (options.url.endsWith('/Libraries')) return { catalog, dataPath: 'data', scan: idle };
            if (options.url.endsWith('/Scan')) return { ...idle, state: 'running', running: true, jobId: 'job' };
            throw new Error('Unexpected request: ' + options.url);
        }
    }
};
const html = fs.readFileSync('src/Starfin.Dvd.Plugin/Configuration/configPage.html', 'utf8');
const script = [...html.matchAll(/<script[^>]*>([\s\S]*?)<\/script>/g)][1][1];
vm.runInNewContext(script, context);
const settle = () => new Promise(resolve => setImmediate(resolve));
const rows = () => node('libraryRows').children;
const action = (row, text) => row.children.find(x => x.textContent === text);
(async () => {
    await page.fire('pageshow');
    assert.equal(node('libraryAdd').disabled, false);
    await node('libraryAdd').fire('click'); await settle();
    assert.equal(rows().length, 0, 'Opening picker does not create a blank row');
    assert.equal(dialogs[0].options.includeFiles, false);
    assert.equal(dialogs[0].options.validateWriteable, false);
    dialogs[0].close(); assert.equal(rows().length, 0, 'Cancel adds nothing');
    await node('libraryAdd').fire('click'); await settle();
    dialogs[1].options.callback('C:\\Doctor Who');
    assert.equal(rows().length, 1); assert.equal(dialogs[1].closed, true);
    dialogs[1].options.callback('C:\\Duplicate'); assert.equal(rows().length, 1);
    assert.equal(action(rows()[0], 'Scan').disabled, true, 'Must save before scanning');
    assert.equal(requests.filter(x => x.type === 'PUT').length, 0);
    await action(rows()[0], 'Change').fire('click'); await settle();
    assert.equal(dialogs[2].options.path, 'C:\\Doctor Who');
    dialogs[2].options.callback('D:\\Disney');
    assert.equal(rows()[0].children[0].textContent, 'Disney');
    await node('librarySave').fire('click');
    assert.equal(JSON.parse(requests.find(x => x.type === 'PUT').data)[0].path, 'D:\\Disney');
    assert.equal(action(rows()[0], 'Scan').disabled, false);
    await action(rows()[0], 'Change').fire('click'); await settle();
    const last = dialogs.at(-1);
    await page.fire('pagehide'); assert.equal(last.closed, true);
    last.options.callback('C:\\Stale'); assert.equal(rows()[0].children[1].textContent, 'D:\\Disney');
    await page.fire('pageshow');
    let finish; initial = () => new Promise(resolve => { finish = resolve; });
    await node('libraryAdd').fire('click');
    const count = dialogs.length; await page.fire('pagehide'); finish({ Path: 'C:\\' }); await settle();
    assert.equal(dialogs.length, count, 'Late initial-path response cannot open a dialog');
    initial = () => Promise.resolve({ Path: 'C:\\' });
    await page.fire('pageshow'); await action(rows()[0], 'Scan').fire('click');
    assert.equal(node('libraryAdd').disabled, true, 'Scan prevents edits');
    assert(requests.every(x => x.url.startsWith('/jellyfin/')));
    assert(!html.includes('id="folderBrowser"'));
    console.log('Folder picker checks passed: add, cancel, change, save, scan, duplicate/stale callbacks, page exit and base paths.');
})().catch(error => { console.error(error); process.exitCode = 1; });
