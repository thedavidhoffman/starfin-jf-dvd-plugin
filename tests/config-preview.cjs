// Isolated preview of the actual embedded HTML. No requests to Jellyfin, no data writes.
const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const source = path.resolve('src/Starfin.Dvd.Plugin/Configuration/configPage.html');
const posterRoot = 'C:/ProgramData/Jellyfin/Server/data/starfin-dvd/metadata';
const posters = {};
if (fs.existsSync(posterRoot)) for (const dir of fs.readdirSync(posterRoot)) {
    try {
        const m = JSON.parse(fs.readFileSync(path.join(posterRoot, dir, 'metadata.json')));
        if (m.posterFile && path.basename(m.posterFile) === m.posterFile) posters[m.name] = path.join(posterRoot, dir, m.posterFile);
    } catch {}
}
const names = ['Buck Rogers in the 25th Century', 'Doctor Who: The Robots of Death', 'Raiders of the Lost Ark', 'Pinocchio', 'Love Actually', 'Starship Troopers'];
const fixture = { catalog: { libraries: [{id:'library-one',name:'DVD ISO',path:'X:\\DVD ISO',enabled:true,discs:[]}] }, metadata:{} };
names.forEach((name,i) => {
    fixture.metadata['title-'+i] = {name,year:[1979,1977,1981,1940,2003,1997][i],status:i===5?'unmatched':'matched',posterPath:posters[name]?'poster/'+i:null};
    for(let j=0;j<(i===0?3:i===5?2:1);j++) fixture.catalog.libraries[0].discs.push({id:'disc-'+i+'-'+j,metadataId:'title-'+i,name,relativePath:name+'/Disc '+(j+1)+'.iso',state:'ready',discNumber:i===0?j+1:null,sideNumber:i===5?j+1:null});
});
const ffmpegRecord = JSON.parse(fs.readFileSync('tools/ffmpeg/downloads.lock.json', 'utf8')).find(p => p.rid === 'win-x64');
const nativeRecords = JSON.parse(fs.readFileSync('tools/dvdnav/native-packages.lock.json', 'utf8'));
const nativeVersion = name => nativeRecords.find(p => p.file.includes('-' + name + '-')).file.split('-' + name + '-')[1].split('-')[0];
const about = {
    version: fs.readFileSync('src/Starfin.Dvd.Plugin/Starfin.Dvd.Plugin.csproj', 'utf8').match(/<Version>([^<]+)<\/Version>/)[1],
    pluginDirectory: 'C:/ProgramData/Jellyfin/Server/plugins/Starfin DVD',
    dataDirectory: 'C:/ProgramData/Jellyfin/Server/data/starfin-dvd',
    components: [
        {name:'FFmpeg',version:ffmpegRecord.archive.slice(7).split('-win64-')[0],purpose:'Video processing and streaming',url:'https://ffmpeg.org/'},
        {name:'libdvdnav',version:nativeVersion('libdvdnav'),purpose:'DVD menu navigation',url:'https://www.videolan.org/developers/libdvdnav.html'},
        {name:'libdvdread',version:nativeVersion('libdvdread'),purpose:'DVD structure reading',url:'https://www.videolan.org/developers/libdvdnav.html'}
    ]
};
const stub = `
window.fixture=${JSON.stringify(fixture)};
window.previewRequests=[];
window.previewScan={state:'idle',running:false};
if(location.search.includes('empty'))fixture.catalog.libraries=[];
window.ApiClient={getUrl:p=>'/'+p,accessToken:()=> 'preview-only',getJSON:async()=>({Path:'X:\\\\'}),getDrives:async()=>[],ajax:async o=>{
 previewRequests.push(o);let p=o.url;
 if(p.endsWith('/About'))return ${JSON.stringify(about)};
 if(p.endsWith('/Filters'))return {noFilter:{id:'none',name:'None'},categories:[]};
 if(p.endsWith('/Libraries')&&o.type==='PUT'){fixture.catalog.libraries=JSON.parse(o.data).map((x,i)=>({...x,id:x.id==='00000000-0000-0000-0000-000000000000'?'saved-'+i:x.id,name:x.path.split(/[\\\\/]/).pop(),enabled:true,discs:[]}));return [];}
 if(p.endsWith('/Libraries'))return JSON.parse(JSON.stringify({...fixture,dataPath:'preview data',scan:previewScan}));
 if(p.endsWith('/Scan'))return previewScan={state:'running',running:true,jobId:'job',libraryId:fixture.catalog.libraries[0].id,stage:'Scanning disc',processed:1,total:9};
 if(p.endsWith('/Cancel'))return previewScan={...previewScan,state:'cancelled',running:false,stage:'Scan cancelled'};
 if(p.endsWith('/Search'))return {results:[{candidateId:'choice',name:'Identified fixture',year:2000,type:'Movie'}],errors:[]};
 if(p.endsWith('/Apply'))return {message:'Metadata saved'};
 if(p.endsWith('/Metadata'))return {queryName:'Buck Rogers',queryYear:1979,metadata:fixture.metadata['title-0']};
 if(p.endsWith('/Log'))return {lines:[],hasOlder:false};
 throw Error('Unhandled preview request '+p);
}};
window.Dashboard={DirectoryBrowser:class {show(o){window.previewPickerOptions=o;let d=document.createElement('dialog');d.innerHTML='<h2>Select a server folder</h2><p>Local preview picker</p><input value="X:\\\\New library"><button>Use this folder</button><button>Cancel</button>';document.body.append(d);this.d=d;d.querySelectorAll('button')[0].onclick=()=>o.callback(d.querySelector('input').value);d.querySelectorAll('button')[1].onclick=()=>this.close();d.showModal();}close(){if(this.d){this.d.close();this.d.remove();}}}};
addEventListener('DOMContentLoaded',()=>document.querySelector('#StarfinDvdConfigPage').dispatchEvent(new Event('pageshow')));
`;
const css = `<style>body{margin:0;background:#141416;color:#eee;font:15px system-ui} .content-primary{padding:24px 30px} h1{font-size:28px}button,input{font:inherit}button.raised{border:0;border-radius:5px;background:#33363a;color:#eee;padding:10px 15px;margin:5px 5px 5px 0;cursor:pointer}button.button-submit{background:#00a4dc;color:#fff}button:disabled{opacity:.45;cursor:default}.inputContainer{margin:15px 0}.inputLabel{display:block}input{background:#282a30;color:#eee;border:1px solid #666;padding:8px}dialog{color:#eee;background:#25262b;border:1px solid #666;border-radius:8px;padding:24px}#previewLabel{padding:8px 30px;background:#222;color:#aaa;font-size:12px}</style>`;
const server = http.createServer((req,res)=>{
    if(req.url === '/Starfin/Dvd/Configuration/ActiveSessions') {
        if(req.headers.authorization !== 'MediaBrowser Token="preview-only"') { res.writeHead(401); res.end(); return; }
        res.setHeader('Content-Type','application/json'); res.end(JSON.stringify({sessions:[]})); return;
    }
    const match=req.url.match(/^\/poster\/(\d+)/);
    if(match){if(req.headers.authorization!=='MediaBrowser Token="preview-only"'){res.writeHead(401);res.end();return;}const file=posters[names[+match[1]]];if(file&&fs.existsSync(file)){res.setHeader('Content-Type',file.endsWith('.png')?'image/png':'image/jpeg');res.end(fs.readFileSync(file));return;}res.writeHead(404);res.end();return;}
    res.setHeader('Content-Type','text/html; charset=utf-8');
    res.end(fs.readFileSync(source,'utf8').replace('</head>',css+'<script>'+stub+'</script></head>').replace('<body>','<body><div id="previewLabel">LOCAL PREVIEW · Fixture data · Production Jellyfin is untouched</div>'));
});
module.exports = server;
if (require.main === module) server.listen(8765,'127.0.0.1',()=>console.log('Preview: http://127.0.0.1:8765/ (or /?empty)'));
