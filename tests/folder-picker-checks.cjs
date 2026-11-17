// Exercise the real page script with a small DOM and Jellyfin API/dialog boundary double.
const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
class Element {
    constructor(tag='div') { this.tag=tag; this.children = []; this.events = {}; this.style = {}; this.disabled = false; this.dataset={}; this.attributes={}; this.value=''; this.checked=false; this.className=''; this.classList={add:(name)=>{this.className+=' '+name;},toggle:(name,on)=>{const classes=new Set(this.className.split(' ').filter(Boolean));if(on)classes.add(name);else classes.delete(name);this.className=[...classes].join(' ');}}; }
    addEventListener(name, fn) { (this.events[name] ||= []).push(fn); }
    append(...items) { items.forEach(x => { x.parent = this; this.children.push(x); }); }
    appendChild(item) { this.append(item); }
    replaceChildren() { this.children = []; }
    close() { this.open = false; }
    showModal() { this.open=true; }
    setAttribute(name,value){this.attributes[name]=value;}
    removeAttribute(name){delete this.attributes[name];}
    focus(){context.document.activeElement=this;}
    querySelectorAll(selector){const result=[];for(const child of this.children){if(selector==='button'&&child.tag==='button'||selector==='details'&&child.tag==='details'||selector==='details[open]'&&child.tag==='details'&&child.open||selector==='[data-focus-key]'&&child.dataset.focusKey||selector==='[data-has-poster]'&&child.dataset.hasPoster)result.push(child);result.push(...child.querySelectorAll(selector));}return result;}
    remove() { this.parent.children = this.parent.children.filter(x => x !== this); }
    async fire(name) { for (const fn of this.events[name] || []) await fn({ preventDefault() {} }); }
}
const nodes = new Map();
const node = id => { if (!nodes.has(id)) nodes.set(id, new Element()); return nodes.get(id); };
const page = new Element(); page.querySelector = id => node(id.slice(1));
const dialogs = [], requests = [];
let catalog = { libraries: [] }, metadata = {}, initial = () => Promise.resolve({ Path: 'C:\\' });
const idle = { state: 'idle', running: false };
const context = {
    document: { querySelector: () => page, createElement: tag => new Element(tag), activeElement:null },
    AbortController, URL, fetch:async()=>({ok:false}),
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
            if (options.url.endsWith('/Libraries')) return { catalog, metadata, dataPath: 'data', scan: idle };
            if (options.url.endsWith('/Metadata')) return {queryName:'Grouped title',queryYear:2000};
            if (options.url.endsWith('/Scan')) return { ...idle, state: 'running', running: true, jobId: 'job' };
            throw new Error('Unexpected request: ' + options.url);
        }
    }
};
const html = fs.readFileSync('src/Starfin.Dvd.Plugin/Configuration/configPage.html', 'utf8');
const script = [...html.matchAll(/<script[^>]*>([\s\S]*?)<\/script>/g)].map(match => match[1]).find(script => script.includes('function chooseFolder('));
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
    assert.equal(node('libraryScan').disabled, true, 'Must save before scanning');
    assert.equal(node('libraryFoldersDialog').open,true,'Selected folder opens save dialog');
    assert.equal(requests.filter(x => x.type === 'PUT').length, 0);
    await action(rows()[0], 'Change').fire('click'); await settle();
    assert.equal(dialogs[2].options.path, 'C:\\Doctor Who');
    dialogs[2].options.callback('D:\\Disney');
    assert.equal(rows()[0].children[0].textContent, 'Disney');
    await node('librarySave').fire('click');
    assert.equal(JSON.parse(requests.find(x => x.type === 'PUT').data)[0].path, 'D:\\Disney');
    assert.equal(node('libraryScan').disabled, false);
    assert.equal(node('libraryFoldersDialog').open,false,'Saving closes folder dialog');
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
    await page.fire('pageshow'); await node('libraryScan').fire('click');
    assert.equal(node('libraryAdd').disabled, true, 'Scan prevents edits');
    assert(requests.every(x => x.url.startsWith('/jellyfin/')));
    assert(!html.includes('id="folderBrowser"'));
    await page.fire('pagehide');
    catalog={libraries:[]};await page.fire('pageshow');
    assert.equal(node('libraryEmpty').hidden,false,'No-library empty state');
    assert.equal(node('libraryWorkspace').hidden,true,'Empty state hides workspace');
    catalog={libraries:[{id:'one',name:'DVD ISO',enabled:true,path:'X:\\DVD ISO',discs:[
      {id:'d1',metadataId:'group',name:'Disc 1',discNumber:1,state:'ready',relativePath:'Title/Disc 1.iso'},
      {id:'d2',metadataId:'group',name:'Disc 2 side 2',discNumber:2,sideNumber:2,state:'ready',relativePath:'Title/Disc 2/Side 2.iso'},
      {id:'d3',metadataId:'group',name:'Disc 2 side 1',discNumber:2,sideNumber:1,state:'ready',relativePath:'Title/Disc 2/Side 1.iso'},
      {id:'u1',metadataId:'unmatched',name:'Unknown',state:'ready',relativePath:'Unknown.iso'},
      {id:'old',metadataId:'old',name:'Removed',state:'missing',relativePath:'Removed.iso'}]}]};
    metadata={group:{name:'Grouped title',year:2000,status:'matched'},unmatched:{name:'Unknown',status:'unmatched'}};
    await node('libraryRefresh').fire('click');
    assert.equal(node('libraryResults').children.length,2,'One card per shared identity; missing hidden');
    await node('libraryResults').children[0].fire('click');
    const inspector=node('libraryInspector');
    assert.equal(inspector.querySelectorAll('button').length,1,'One Identify action for whole title');
    const details=inspector.querySelectorAll('details');
    assert.equal(details.length,3,'All grouped ISO files listed');
    assert(details[1].children[0].textContent.startsWith('Disc 2, Side 1'),'Disc then side ordering');
    details[1].open=true;
    await node('libraryRefresh').fire('click');
    assert.equal(inspector.querySelectorAll('details')[1].open,true,'Refresh retains expanded details');
    await inspector.querySelectorAll('button')[0].fire('click');await settle();
    assert.equal(node('metadataDialog').open,true,'Shared Identify opens existing dialog');
    assert(requests.some(x=>x.url.includes('/Discs/d1/Metadata')),'Identify uses a representative disc');
    await node('metadataClose').fire('click');
    node('libraryUnmatched').checked=true;await node('libraryUnmatched').fire('change');
    assert.equal(node('libraryResults').children.length,1,'Unmatched filter');
    assert.equal(inspector.hidden,true,'Filtered selection clears inspector');
    node('librarySearch').value='no such title';await node('librarySearch').fire('input');
    assert.equal(node('libraryResults').children.length,0);assert.equal(node('libraryNoTitles').hidden,false);
    node('librarySearch').value='';node('libraryUnmatched').checked=false;await node('librarySearch').fire('input');
    catalog.libraries[0].discs=catalog.libraries[0].discs.filter(d=>d.metadataId!=='unmatched');
    await node('libraryRefresh').fire('click');assert.equal(node('libraryResults').children.length,1,'Refresh replaces removed titles');
    await page.fire('pagehide');
    console.log('PASS: folder add/change/cancel/save, scan guards, stale/duplicate callbacks, empty state, grouped cards, single Identify, disc/side ordering, selection/details preservation, search/filter, removal refresh, cleanup and base paths.');
})().catch(error => { console.error(error); process.exitCode = 1; });
