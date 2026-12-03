const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
const handlers={},messages=[],app={innerHTML:''},content={scrollTop:0};let receive,scrolled=false,checks=0;
const document={activeElement:null,querySelector:s=>s==='#app'?app:s==='.content'?content:null,getElementById:id=>id==='storage-settings'?{scrollIntoView:()=>scrolled=true}:null,addEventListener:(name,fn)=>handlers[name]=fn};
const window={chrome:{webview:{postMessage:m=>messages.push(m),addEventListener:(_,fn)=>receive=fn}}};
const context=vm.createContext({document,window,Date,Intl,console});vm.runInContext(fs.readFileSync(require('node:path').join(__dirname,'../src/Desksync/UI/app.js'),'utf8'),context);
const base={type:'state',version:'0.3.0',managed:true,automaticUpdates:true,updates:{phase:'current',message:'Latest version'},sync:{setupCompleted:true,deviceName:'Server',deviceId:'server',folder:'C:\\Desksync',folderId:'desksync-fixture',role:'server',provider:'afrosoftware',paused:false,files:1,bytes:100,globalBytes:100,needed:0,neededBytes:0,uploadNeededBytes:0,uploadNeededItems:0,phase:'idle',presentation:'up-to-date',diskTotal:1800000000000,diskFree:6300000000,folderReserveBytes:2000000000,metadataReserveBytes:1000000000,errors:0,issues:[],transfers:[],activity:[],devices:[{id:'peer',name:'Desktop',connected:true,neededItems:0,neededBytes:0,completion:100,remoteState:'valid'}]}};
const show=changes=>receive({data:{...structuredClone(base),sync:{...structuredClone(base.sync),...changes}}});
const click=dataset=>handlers.click({target:{closest:()=>({dataset})}});
const check=(value,name)=>{assert(value,name);checks++;console.log('PASS '+name)};
show({});check(app.innerHTML.includes('card-link" data-page="devices"'),'Devices metric is an actionable button');click({page:'devices'});check(app.innerHTML.includes('Your devices'),'Clicking the devices metric opens the device list');click({device:'peer'});check(app.innerHTML.includes('Folder sync status')&&app.innerHTML.includes('100.0%'),'Device selection opens its completion details');
click({page:'home'});show({uploadNeededItems:1,uploadNeededBytes:0,transfers:[{Name:'empty.txt',Direction:'upload',DeviceId:'peer',DeviceName:'Desktop',BytesTotal:0,BytesDone:0,Percent:0,State:'queued'}]});check(app.innerHTML.includes('Waiting for files to transfer')&&!app.innerHTML.includes('Everything is up to date'),'Zero-byte pending changes never appear up to date');check(app.innerHTML.includes('empty.txt')&&app.innerHTML.includes('Queued'),'Upload queue shows the waiting filename');
show({errors:1,issues:[{Code:'metadata-space',Message:'The sync index needs more free space',DeviceId:''}]});check(app.innerHTML.includes('The sync index needs more free space')&&app.innerHTML.includes('What is stopping sync'),'The actual sync blocker is visible on Home');
show({transfers:[{Name:'<script>alert(1)</script>.bin',Direction:'upload',DeviceId:'peer',DeviceName:'Desktop',BytesTotal:100,BytesDone:50,Percent:50,State:'active'}]});check(app.innerHTML.includes('Uploading your files')&&app.innerHTML.includes('50%'),'Active upload shows direction and percentage');check(!app.innerHTML.includes('<script>alert(1)</script>')&&app.innerHTML.includes('&lt;script&gt;'),'Untrusted filenames are escaped in transfer markup');
click({action:'rescan'});check(messages.some(m=>m.action==='rescan'),'Scan now invokes the native scan command');click({action:'storage'});check(scrolled&&app.innerHTML.includes('folder reserve'),'Storage metric opens the reserve and folder settings');
receive({data:{...structuredClone(base),platform:'linux',managed:false,automaticUpdates:false,updates:{phase:'manual',message:'Linux preview updates are installed manually.'}}});
click({page:'settings'});check(app.innerHTML.includes('Start at login')&&!app.innerHTML.includes('id="auto-updates"'),'Linux settings explain startup and omit the unsupported automatic-update toggle');
receive({data:{...structuredClone(base),platform:'linux',managed:false,sync:{...structuredClone(base.sync),setupCompleted:false,role:'desktop',folder:'/home/test/Desksync'}}});
check(!app.innerHTML.includes('data-role="server"')&&app.innerHTML.includes('This is my desktop'),'Linux preview offers only the supported desktop role');
console.log(checks+' renderer contract checks passed.');

// File operations use the full relative path, not the truncated display name.
click({page:'activity'});
const file='Nested folder/Hello # 世界.zip',ago=new Date(Date.now()-5*60*1000).toISOString();
receive({data:{...structuredClone(base),platform:'windows',sync:{...structuredClone(base.sync),localItems:{[file]:{Available:true,IsDirectory:false},'Nested folder':{Available:true,IsDirectory:true}},activity:[{Name:file,Time:ago,Action:'Downloaded',Status:'complete'},{Name:'Nested folder',Time:ago,Action:'Changed locally',Status:'complete'},{Name:'deleted.txt',Time:ago,Action:'Deleted locally',Status:'complete'},{Name:'peer.txt',Time:ago,Action:'Device connected',Status:'complete'}]}}});
check(app.innerHTML.includes('5 minutes ago')&&app.innerHTML.includes('<time datetime=')&&app.innerHTML.includes('activity-date'),'Activity shows relative time and retains the exact timestamp');
check(app.innerHTML.includes('src="https://icons.desksync.local/file-icon?path='+encodeURIComponent(file)+'"'),'Windows file icons are loaded from the local native shell endpoint');
check(app.innerHTML.includes('data-file-action="open-item"')&&app.innerHTML.includes('Show in Explorer'),'Existing files expose open and reveal actions');
click({fileAction:'open-item',path:file});check(messages.at(-1).action==='open-item'&&messages.at(-1).path===file,'Open preserves the full Unicode relative path');
click({fileAction:'reveal-item',path:file});check(messages.at(-1).action==='reveal-item'&&messages.at(-1).path===file,'Reveal invokes the native file manager action');
check(app.innerHTML.includes('Not available locally')&&!app.innerHTML.includes('data-path="deleted.txt" title="Open'),'Deleted files have no open action');
check(!app.innerHTML.includes('data-path="peer.txt"'),'Device events never have file actions');
const relative=(value,now)=>vm.runInContext('relativeTime('+JSON.stringify(value)+','+now+')',context),now=Date.now();
for(const [seconds,label] of [[0,'Just now'],[59,'Just now'],[60,'1 minute ago'],[120,'2 minutes ago'],[3599,'59 minutes ago'],[3600,'1 hour ago'],[86400,'1 day ago'],[172800,'2 days ago']])check(relative(new Date(now-seconds*1000).toISOString(),now)===label,'Relative time boundary: '+label);
check(relative('invalid',now)==='Time unavailable','Invalid timestamps do not display NaN');
check(relative(new Date(now+60000).toISOString(),now)==='Just now','Future clock skew does not display negative minutes');
check(relative(ago,now+60000)==='6 minutes ago','Relative ages advance without changing event timestamps');
console.log(checks+' total renderer checks passed.');
show({activity:[
 {Name:'sent.zip',Action:'Uploaded to Desktop',Status:'ok',Time:new Date().toISOString()},
 {Name:'received.txt',Action:'Downloaded',Status:'ok',Time:'2020-01-01T00:00:00Z'},
 {Name:'edited.txt',Action:'Changed locally',Status:'ok',Time:new Date().toISOString()}
]});
click({page:'activity'});click({filter:'downloads'});
check(app.innerHTML.includes('received.txt')&&!app.innerHTML.includes('sent.zip'),'Downloaded activity is separate from uploads');
handlers.change({target:{id:'activity-period',value:'today'}});
check(app.innerHTML.includes('Clear filters')&&!app.innerHTML.includes('received.txt'),'An empty period offers a filter reset');
click({page:'home'});
check(app.innerHTML.includes('sent.zip')&&app.innerHTML.includes('received.txt'),'History filters do not hide Home activity');
click({page:'activity'});click({action:'clear-activity-filters'});
check(app.innerHTML.includes('sent.zip')&&app.innerHTML.includes('received.txt'),'Reset restores the complete activity list');

show({});click({action:'select-open'});
check(messages.at(-1).action==='selection-open'&&messages.at(-1).prefix==='',"Picker loads the shared root");
receive({data:{type:'selection',all:true,paths:[],revision:'first',tree:{prefix:'',items:[{path:'Art',name:'Art',directory:true}]}}});
handlers.change({target:{dataset:{scope:'some'}}});
handlers.change({target:{dataset:{pick:'Art'},checked:true}});
click({enter:'Art'});
receive({data:{type:'selection',all:true,paths:[],revision:'first',tree:{prefix:'Art',items:[{path:'Art/<draft>.jpg',name:'<draft>.jpg',directory:false}]}}});
check(app.innerHTML.includes('&lt;draft&gt;.jpg') && app.innerHTML.includes('data-unpick="Art"'),"Browsing preserves the selection and escapes file names");
show({});click({action:'select-save'});
check(messages.at(-1).action==='selection-save' && !messages.at(-1).all && messages.at(-1).paths.join(',')==='Art' && messages.at(-1).revision==='first',"Selection survives dashboard refresh and saves with its revision");
receive({data:{type:'selection-saved'}});check(app.innerHTML.includes('Choose what syncs'),"Saving returns to Settings");
