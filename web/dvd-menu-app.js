'use strict';
const $ = id => document.getElementById(id);
const disc = JSON.parse($('disc-data').textContent);
const media = JSON.parse($('media-data').textContent);
const menuMap = JSON.parse($('menu-data').textContent);
const annotations = disc.reviewedInterpretation;
const state = { screen:'home', title:6, chapter:1, featureAudio:1, audio:1,
  subtitles:false, infoText:false, sound:false, history:[], generation:0 };
const sections = [['home','Disc menu'],['episodes','Episodes'],['scenes','Scenes'],
  ['extras','Extras'],['audio','Audio'],['subtitles','Subtitles'],['structure','Structure']];
const esc = value => String(value ?? '').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const title = n => disc.titles.find(t=>t.number===n);
const current = () => title(state.title);
const asset = id => disc.menuAssets.find(a=>a.id===id);
const label = n => n===6 ? 'Play All' : annotations.episodes.find(e=>e.candidateTitle===n)?.label
  || annotations.specialFeatures.find(e=>e.candidateTitle===n)?.label || `Title ${n}`;
const formatTime = seconds => seconds==null ? 'Unknown' :
  `${Math.floor(seconds/3600)?Math.floor(seconds/3600)+':':''}${String(Math.floor(seconds/60)%60).padStart(2,'0')}:${String(Math.floor(seconds)%60).padStart(2,'0')}`;
function resolveScreen(name) {
  if(name==='audio') return `audio${state.featureAudio}`;
  if(name==='subtitles') return `subtitles-${state.subtitles?'on':'off'}`;
  if(name==='extras2') return `extras2-${state.infoText?'on':'off'}`;
  return name;
}
function availableAudio(t) {
  const set=disc.titleSets.find(s=>s.number===t.titleSet);
  const enabled=new Set(set.programChains.filter(p=>t.pgcs.includes(p.number)).flatMap(p=>p.audioMappings.map(a=>a.trackNumber)));
  return set.audio.filter(a=>enabled.has(a.number));
}
function audioLabel() {
  if(state.audio==null)return 'No audio declared';
  return current().titleSet===2 ? annotations.audioOptions.options.find(a=>a.candidateTrackNumber===state.audio)?.label
    || `Audio ${state.audio}` : `English audio ${state.audio}`;
}
function request() {
  const t=current(), c=t.chapters.find(c=>c.number===state.chapter);
  return {schemaVersion:'starfin-dvd-selection/0.2-preview',discId:disc.ifoSha256,
    titleNumber:t.number,titleSet:t.titleSet,titleWithinSet:t.titleWithinSet,
    chapterNumber:c.number,pgc:c.pgc,program:c.program,audioTrackNumber:state.audio,
    subtitleTrackNumber:null,requestedSubtitlesEnabled:state.subtitles,requestedInfoTextEnabled:state.infoText,
    subtitleMappingStatus:(state.subtitles||state.infoText)?'unresolved':'off',
    approximateStartSecondsInPgc:c.startSecondsInPgc,mode:'preview-only',mappingStatus:'reviewed-candidate'};
}
function sync() {
  const t=current(),c=t.chapters.find(c=>c.number===state.chapter);
  $('selected-title').textContent=label(t.number);
  $('selection-details').innerHTML=`<dt>Chapter</dt><dd>${state.chapter} of ${t.chapters.length} · ${formatTime(c.startSecondsInPgc)}</dd>
    <dt>Audio</dt><dd>${esc(audioLabel())}</dd><dt>Subtitles</dt><dd>${state.subtitles?'On requested · stream unverified':'Off'}</dd>
    <dt>Info Text</dt><dd>${state.infoText?'On requested · stream unverified':'Off'}</dd><dt>Source</dt><dd>Title ${t.number} / title set ${t.titleSet}</dd>`;
  $('request').textContent=JSON.stringify(request(),null,2);
}
function selectTitle(n,chapter=1) {
  const t=title(n);
  if(!t||!t.chapters.some(c=>c.number===chapter))throw new Error('Invalid reviewed title/chapter mapping');
  state.title=n;state.chapter=chapter;
  const tracks=availableAudio(t),desired=t.titleSet===2?state.featureAudio:1;
  state.audio=tracks.some(a=>a.number===desired)?desired:tracks[0]?.number??null;
  sync();
}
function stopVideo() { const video=$('menu-video');if(video)video.pause(); }
function notify(message) {
  $('toast').textContent=message;$('toast').hidden=false;
  clearTimeout(notify.timer);notify.timer=setTimeout(()=>$('toast').hidden=true,4000);
}
function go(name,focusButton=null,push=true) {
  name=resolveScreen(name);
  if(name!=='structure'&&!menuMap.screens[name])throw new Error('Unknown menu screen');
  if(push&&state.screen!==name)state.history.push(state.screen);
  stopVideo();state.screen=name;render();
  if(name!=='structure') {
    const buttons=asset(menuMap.screens[name].assetId).navigation[0].buttons.filter(b=>b.group===1);
    const requested=focusButton??asset(menuMap.screens[name].assetId).navigation[0].forcedSelect;
    const focus=buttons.some(b=>b.number===requested)?requested:buttons[0]?.number;
    $('content').querySelector(`[data-button="${focus}"]`)?.focus({preventScroll:true});
  }
}
function back() {
  const previous=state.history.pop();
  if(!previous){go('home',null,false);return;}
  // Resolve toggle artwork against current settings rather than resurrecting a stale state.
  go(previous.startsWith('audio')?'audio':previous.startsWith('subtitles-')?'subtitles':previous.startsWith('extras2-')?'extras2':previous,null,false);
}
function prepare() {
  stopVideo();sync();
  $('dialog-summary').textContent=`${label(state.title)} · chapter ${state.chapter} · ${audioLabel()}`;
  $('dialog-request').textContent=JSON.stringify(request(),null,2);
  $('selection-dialog').showModal();
}
function download() {
  const url=URL.createObjectURL(new Blob([JSON.stringify(request(),null,2)],{type:'application/json'}));
  const link=document.createElement('a');link.href=url;link.download='starfin-dvd-menu-selection.json';link.click();
  setTimeout(()=>URL.revokeObjectURL(url),1000);
}
function action(number) {
  const mapping=menuMap.screens[state.screen]?.buttons[String(number)];
  if(!mapping)return;
  switch(mapping.action) {
    case 'navigate':go(mapping.screen,mapping.focusButton);break;
    case 'select':selectTitle(mapping.title,mapping.chapter);prepare();break;
    case 'audio':
      state.featureAudio=mapping.track;
      if(current().titleSet===2)state.audio=mapping.track;
      go('audio',mapping.track,false);
      notify(current().titleSet===2?'Audio selection updated.':'Episode audio preference updated; this extra retains its own audio track.');break;
    case 'subtitles':state.subtitles=mapping.enabled;go('subtitles',1,false);notify('Subtitle preference updated. Exact stream mapping remains unverified.');break;
    case 'infoText':state.infoText=mapping.enabled;go('extras2',3,false);notify('Info Text preference updated. Exact stream mapping remains unverified.');break;
    case 'resume':prepare();break;
    default:throw new Error('Unsupported reviewed action');
  }
}
function renderScreen() {
  const screen=menuMap.screens[state.screen],a=asset(screen.assetId),n=a.navigation[0];
  const v=disc.titleSets.find(s=>s.number===a.titleSet).menuVideo;
  const video=media.videos[a.id];
  const buttons=n.buttons.filter(b=>b.group===1);
  const hints=state.screen.startsWith('audio')?'These audio preferences apply to the four parts and Play All.':
    state.screen.startsWith('subtitles')?'The artwork reflects your requested setting; the exact subtitle stream is unverified.':
    state.screen==='pdf'?'This is the disc’s PDF information screen; the PDF files themselves are not included.':
    state.screen.startsWith('scenes')?'Only the six scenes offered by the original menu are shown. Short end-marker chapters remain in the Structure view.':
    'Select a button on the original screen. Arrow keys follow the DVD’s directional navigation; Enter activates.';
  return `<div class="section-intro"><h2 class="screen-title">${esc(screen.name)}</h2><button id="back-screen" style="font-size:12px">← Back</button></div>
    <div class="screen" style="aspect-ratio:${v.aspectRatio.replace(':','/')}">
    <img src="${media.images[a.id]}" alt="${esc(screen.name)} — original DVD artwork">
    ${video?`<video id="menu-video" hidden autoplay muted loop playsinline preload="auto" src="${video}" aria-label="Animated ${esc(screen.name)} preview"></video>`:''}
    <div class="hotspots" aria-label="${esc(screen.name)} controls">${buttons.map(b=>{
      const choice=screen.buttons[String(b.number)];
      return `<button class="hotspot" data-button="${b.number}" aria-label="${esc(choice.label)}" title="${esc(choice.label)}"
      style="left:${b.x/v.width*100}%;top:${b.y/v.height*100}%;width:${b.width/v.width*100}%;height:${b.height/v.height*100}%"></button>`;
    }).join('')}</div></div>
    <div class="media-controls"><span>${video?'Original menu video · repeated 12-second sample':'Original menu image'}</span>
    ${video?`<div><button id="toggle-video">Pause animation</button> <button id="toggle-sound" aria-pressed="${state.sound}">${state.sound?'Sound on':'Sound off'}</button></div>`:''}</div>
    <p class="menu-help">${esc(hints)}</p>
    <details><summary>Accessible menu options</summary><div class="actions compact">${buttons.map(b=>`<button data-button="${b.number}">${esc(screen.buttons[String(b.number)].label)}</button>`).join('')}</div></details>`;
}
function renderStructure() {
  return `<h2>Inside this disc</h2><p class="muted">Automatically parsed structure with reviewed title names.</p>
    <div class="table-wrap"><table><thead><tr><th>Title</th><th>Name</th><th>Duration</th><th>Chapters</th></tr></thead><tbody>
    ${disc.titles.map(t=>`<tr><td>${t.number}</td><td><button data-title="${t.number}">${esc(label(t.number))}</button></td><td>${formatTime(t.linearDurationSeconds)}</td><td>${t.chapters.length}</td></tr>`).join('')}
    </tbody></table></div><details><summary>Current title’s raw data</summary><pre>${esc(JSON.stringify(current(),null,2))}</pre></details>
    <p class="note">This prototype follows reviewed screen mappings for this disc. It does not execute the DVD virtual machine. Title selection prepares a request; episode streaming is not connected.</p>`;
}
async function startVideo() {
  const video=$('menu-video'),generation=state.generation;
  if(!video)return;
  video.muted=!state.sound;
  video.onerror=()=>{if(generation!==state.generation)return;video.hidden=true;$('toggle-video').textContent='Retry animation';notify('Menu video unavailable; showing the original image.');};
  try {
    await video.play();
    if(generation!==state.generation){video.pause();return;}
    video.hidden=false;$('toggle-video').textContent='Pause animation';
  } catch {
    if(generation!==state.generation)return;
    video.hidden=true;$('toggle-video').textContent='Play animation';
  }
}
function render() {
  state.generation++;
  const section=state.screen==='structure'?'structure':menuMap.screens[state.screen].section;
  $('nav').innerHTML=sections.map(([id,name])=>`<button data-section="${id}" ${id===section?'aria-current="page"':''}>${name}</button>`).join('');
  $('content').innerHTML=state.screen==='structure'?renderStructure():renderScreen();
  sync();startVideo();
}
document.addEventListener('click',async event=>{
  const button=event.target.closest('button');if(!button)return;
  if(button.dataset.button!==undefined)action(Number(button.dataset.button));
  else if(button.dataset.section) {
    const section=button.dataset.section;
    go(section==='scenes'?'scenes1':section==='extras'?'extras1':section);
  } else if(button.dataset.title){selectTitle(Number(button.dataset.title));prepare();}
  else if(button.id==='back-screen')back();
  else if(button.id==='toggle-video') {
    const video=$('menu-video');if(video.paused)await startVideo();else{video.pause();button.textContent='Resume animation';}
  } else if(button.id==='toggle-sound') {
    state.sound=!state.sound;const video=$('menu-video');video.muted=!state.sound;
    button.textContent=state.sound?'Sound on':'Sound off';button.setAttribute('aria-pressed',String(state.sound));
  }
});
document.addEventListener('keydown',event=>{
  if($('selection-dialog').open)return;
  if(event.key==='Escape'){event.preventDefault();back();return;}
  const direction={ArrowUp:'up',ArrowDown:'down',ArrowLeft:'left',ArrowRight:'right'}[event.key];
  if(!direction)return;
  const target=event.target.closest('button.hotspot');if(!target)return;
  const buttons=asset(menuMap.screens[state.screen].assetId).navigation[0].buttons.filter(b=>b.group===1);
  const source=buttons.find(b=>b.number===Number(target.dataset.button));
  const next=buttons.find(b=>b.number===source?.[direction]);
  if(next){event.preventDefault();$('content').querySelector(`.hotspot[data-button="${next.number}"]`)?.focus();}
});
$('prepare').onclick=prepare;
$('track-shortcut').onclick=()=>go('audio');
$('close-dialog').onclick=()=>$('selection-dialog').close();
$('selection-dialog').addEventListener('close',()=>{startVideo();});
$('download').onclick=download;$('dialog-download').onclick=download;
$('copy').onclick=async()=>{
  try{await navigator.clipboard.writeText(JSON.stringify(request(),null,2));notify('Selection JSON copied.');}
  catch{notify('Clipboard unavailable. Use Download JSON instead.');}
};
render();
