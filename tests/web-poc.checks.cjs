// Logic checks against the actual generated page script, with a minimal DOM adapter.
// These do not substitute for a visual or browser compatibility test.
const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const html = fs.readFileSync(process.argv[2] || 'artifacts/robots/starfin-dvd-poc.html', 'utf8');
const blocks = [...html.matchAll(/<script([^>]*)>([\s\S]*?)<\/script>/g)];
const elements = new Map();
function element(id) {
  if (!elements.has(id)) elements.set(id, {
    id, innerHTML:'', textContent:'', hidden:false, open:false,
    paused:true, pause(){this.paused=true}, async play(){this.paused=false},
    focus(){}, querySelector(){return {focus(){},tabIndex:0}},
    showModal(){this.open=true}, close(){this.open=false},
  });
  return elements.get(id);
}
element('disc-data').textContent = blocks.find(b => b[1].includes('disc-data'))[2];
element('media-data').textContent = blocks.find(b => b[1].includes('media-data'))[2];
const media = JSON.parse(element('media-data').textContent);
assert.equal(Object.keys(media.images).length,28);
for (const image of Object.values(media.images)) {
  assert(image.startsWith('data:image/jpeg;base64,'));
  const data=Buffer.from(image.split(',')[1],'base64');
  assert.equal(data[0],0xff);assert.equal(data[1],0xd8);
}
assert(media.homeVideo.startsWith('data:video/mp4;base64,'));
assert(!html.includes('__DISC_DATA__') && !html.includes('__MEDIA_DATA__'));
assert(!/<(?:script|link|img|video)[^>]+(?:src|href)=["']https?:/i.test(html));
const listeners={};
const document={getElementById:element,addEventListener:(type,fn)=>listeners[type]=fn};
const context=vm.createContext({document,console,setTimeout:()=>0,clearTimeout(){},navigator:{},Blob,URL});
const code=blocks.find(b=>!b[1].includes('type=')&&!b[1].includes('id='))[2];
new vm.Script(code).runInContext(context);
const run=code=>vm.runInContext(code,context);
const click=async dataset=>listeners.click({target:{closest:()=>({dataset})}});
(async()=>{
  assert.equal(run('request().titleNumber'),6);
  assert.equal((element('content').innerHTML.match(/class="hotspot"/g)||[]).length,5);
  await click({home:'1'});assert(element('content').innerHTML.includes('Choose a part'));
  await click({episode:'2'});assert.equal(run('state.title'),2);
  assert.equal((element('content').innerHTML.match(/data-chapter=/g)||[]).length,7);
  await click({chapter:'3'});assert.equal(run('request().chapterNumber'),3);assert(run('request().approximateStartSecondsInPgc')>0);
  await click({section:'tracks'});
  listeners.change({target:{name:'audio',value:'2'}});assert.equal(run('request().audioTrackNumber'),2);
  listeners.change({target:{name:'subtitle',value:'2'}});assert.equal(run('request().subtitleTrackNumber'),2);
  await click({section:'extras'});await click({extra:'0'});
  assert.equal(run('request().titleNumber'),11);assert.equal(run('request().audioTrackNumber'),1);
  assert.equal(run('request().subtitleTrackNumber'),null);assert(element('selection-dialog').open);
  element('close-dialog').onclick();assert(!element('selection-dialog').open);
  await click({extra:'4'});assert(element('content').innerHTML.includes('Studio Floor Plan'));
  assert.equal((element('content').innerHTML.match(/data-viewer-index=/g)||[]).length,7);
  await click({viewerIndex:'6'});assert.equal(run('state.viewerIndex'),6);
  await click({section:'extras'});await click({extra:'8'});assert.equal(run('state.section'),'tracks');
  assert.equal(run('request().subtitleTrackNumber'),null); // Unverified Info Text isn't silently mapped.
  await click({section:'home'});await click({home:'0'});assert.equal(run('request().titleNumber'),6);
  assert.equal(JSON.parse(element('dialog-request').textContent).mode,'preview-only');
  element('close-dialog').onclick();await click({section:'structure'});await click({title:'1'});
  assert.equal(run('request().audioTrackNumber'),null);assert.equal(run('audioLabel()'),'No audio declared');
  console.log('PASS: embedded media, initial home, hotspots, episode/scene navigation, chapter selection, audio/subtitles, extra selection, incompatible-track reset, dialog, floor-plan pages, unmapped Info Text, Play All, and silent-title handling.');
})().catch(error=>{console.error(error);process.exitCode=1});
