// Executes the generated app using a small DOM/media adapter; not visual browser QA.
const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict'),crypto=require('node:crypto');
const html=fs.readFileSync('artifacts/robots/starfin-dvd-menu-poc.html','utf8');
const scripts=[...html.matchAll(/<script([^>]*)>([\s\S]*?)<\/script>/g)];
const read=id=>JSON.parse(scripts.find(s=>s[1].includes(`id="${id}"`))[2]);
const disc=read('disc-data'),map=read('menu-data'),media=read('media-data');
assert.equal(Object.keys(map.screens).length,22);
assert.equal(Object.keys(media.images).length,22);
assert.equal(Object.keys(media.videos).length,4);
assert(!/__APP_SCRIPT__|__MENU_DATA__|__MEDIA_DATA__|__DISC_DATA__/.test(html));
assert(!/<(?:script|link|img|video)[^>]+(?:src|href)=["']https?:/i.test(html));
for(const data of Object.values(media.images)){const b=Buffer.from(data.split(',')[1],'base64');assert.equal(b[0],255);assert.equal(b[1],216);}
for(const data of Object.values(media.videos)){const b=Buffer.from(data.split(',')[1],'base64');assert.equal(b.toString('ascii',4,8),'ftyp');}
const nodes=new Map(),listeners={};let focused=null,video=null,blockPlayback=false,playCalls=0,pauseCalls=0;
function element(id){if(nodes.has(id))return nodes.get(id);const node={id,hidden:false,open:false,textContent:'',dataset:{},listeners:{},
  focus(){focused=id;},setAttribute(k,v){this[k]=v},addEventListener(k,fn){this.listeners[k]=fn},
  showModal(){this.open=true},close(){this.open=false;this.listeners.close?.()},
  querySelector(selector){return {focus(){focused=selector}}}};
let content='';Object.defineProperty(node,'innerHTML',{get:()=>content,set:value=>{content=value;if(id==='content'){
  video=value.includes('id="menu-video"')?{hidden:true,paused:true,muted:true,
    pause(){this.paused=true;pauseCalls++},async play(){playCalls++;if(blockPlayback)throw new Error('Autoplay blocked');this.paused=false}}:null;
}}});nodes.set(id,node);return node;}
for(const id of ['disc-data','media-data','menu-data'])element(id).textContent=JSON.stringify(read(id));
const context=vm.createContext({document:{getElementById:id=>id==='menu-video'?video:element(id),addEventListener:(k,fn)=>listeners[k]=fn},
  console,setTimeout:()=>0,clearTimeout(){},navigator:{},Blob,URL});
vm.runInContext(scripts.find(s=>!s[1].trim())[2],context);
const run=s=>vm.runInContext(s,context),flush=async()=>{await Promise.resolve();await Promise.resolve()};
const click=async dataset=>{await listeners.click({target:{closest:()=>({dataset})}});await flush()};
(async()=>{
await flush();assert(playCalls>0);assert.equal(video.muted,true);assert.equal(video.hidden,false);
let actionCount=0;
for(const [name,screen] of Object.entries(map.screens)){
  const source=disc.menuAssets.find(a=>a.id===screen.assetId),dimensions=disc.titleSets.find(s=>s.number===source.titleSet).menuVideo;
  const buttons=source.navigation[0].buttons.filter(b=>b.group===1);
  assert.deepEqual(Object.keys(screen.buttons).sort(),buttons.map(b=>String(b.number)).sort());
  for(const button of buttons){assert(button.x>=0&&button.y>=0&&button.x+button.width<=dimensions.width&&button.y+button.height<=dimensions.height);}
  for(const [number,action] of Object.entries(screen.buttons)){
    run(`state.subtitles=false;state.infoText=false;state.featureAudio=1;selectTitle(6);go(${JSON.stringify(name)},null,false)`);await flush();
    assert.equal((element('content').innerHTML.match(/class="hotspot"/g)||[]).length,buttons.length);
    await click({button:number});actionCount++;
    if(action.action==='navigate')assert.equal(run('state.screen'),run(`resolveScreen(${JSON.stringify(action.screen)})`));
    if(action.action==='select'){assert.equal(run('request().titleNumber'),action.title);assert.equal(run('request().chapterNumber'),action.chapter);assert(element('selection-dialog').open);}
    if(action.action==='audio')assert.equal(run('request().audioTrackNumber'),action.track);
    if(action.action==='resume')assert(element('selection-dialog').open);
    if(action.action==='infoText')assert.equal(run('request().requestedInfoTextEnabled'),action.enabled);
    if(action.action==='subtitles')assert.equal(run('request().requestedSubtitlesEnabled'),action.enabled);
    assert.equal(run('request().subtitleTrackNumber'),null);
    if(element('selection-dialog').open)element('selection-dialog').close();
  }
}
run("state.history=[];go('home');go('episodes');back()");assert.equal(run('state.screen'),'home');
run("go('audio');action(3)");assert.equal(run('state.screen'),'audio3');
run("selectTitle(11)");assert.equal(run('state.audio'),1);
run("selectTitle(2)");assert.equal(run('state.audio'),3);
run("go('subtitles-off');action(1)");assert.equal(run('state.screen'),'subtitles-on');assert.equal(run('request().subtitleMappingStatus'),'unresolved');
run("action(1)");assert.equal(run('state.screen'),'subtitles-off');
run("go('extras2-off');action(3)");assert.equal(run('state.screen'),'extras2-on');
run("action(3)");assert.equal(run('state.screen'),'extras2-off');
run("selectTitle(1)");assert.equal(run('state.audio'),null);
run("go('home')");await flush();
const neighbor=disc.menuAssets.find(a=>a.id===map.screens.home.assetId).navigation[0].buttons[0].down;
let prevented=false;listeners.keydown({key:'ArrowDown',preventDefault(){prevented=true},target:{closest:()=>({dataset:{button:'1'}})}});
assert(prevented);assert.equal(focused,`.hotspot[data-button="${neighbor}"]`);
const previous=video;run("go('episodes')");await flush();assert(previous.paused);assert.equal(video,null);
blockPlayback=true;run("go('home')");await flush();assert(video.hidden);assert.equal(element('toggle-video').textContent,'Play animation');
blockPlayback=false;await run('startVideo()');assert(!video.hidden);
video.onerror();assert(video.hidden);assert.equal(element('toggle-video').textContent,'Retry animation');
await listeners.click({target:{closest:()=>({id:'toggle-sound',dataset:{},setAttribute(){}})}});assert.equal(run('state.sound'),true);
assert(pauseCalls>0);
const sha=path=>crypto.createHash('sha256').update(fs.readFileSync(path)).digest('hex');
assert.equal(sha('artifacts/robots/starfin-dvd-poc.html'),'397f2972fa0a8813391d2919b973c51722ad7283f62bbaaa286c3bf5de13adcd');
assert.equal(sha('web/dvd-poc.template.html'),'a4125363294860c4fc6ee540727a203590bde6ef998770027d2c3bc7311c7c2f');
console.log(`PASS: ${actionCount} actions across 22 screens; geometry, embedded media, keyboard navigation, state toggles, selections, track reset, autoplay/fallback, and unchanged POC 1.`);
})().catch(e=>{console.error(e);process.exitCode=1});
