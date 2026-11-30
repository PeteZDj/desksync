'use strict';
const {app,shell}=require('electron');
const fs=require('node:fs'),path=require('node:path'),crypto=require('node:crypto');
const {Readable,Transform}=require('node:stream');
const {pipeline}=require('node:stream/promises');
const publicKey=fs.readFileSync(path.join(__dirname,'UpdatePublicKey.pem'));
const platform=process.platform==='darwin'?'mac':'linux',arch=process.arch;
const feed='https://raw.githubusercontent.com/PeteZDj/desksync/main/releases/'+platform+'-'+arch;
let state={phase:'idle',message:'Checks at startup and every four hours.'},busy=false,next=0,ready;
const newer=(a,b)=>{for(let i=0;i<3;i++){const d=Number(a.split('.')[i])-Number(b.split('.')[i]);if(d)return d>0;}return false;};
async function fetchOk(url,timeout){const r=await fetch(url,{cache:'no-store',signal:AbortSignal.timeout(timeout)});if(!r.ok)throw Error('Update server returned '+r.status);return r;}
async function check(manual=false){
 if(busy||(!manual&&Date.now()<next))return state;
 busy=true;next=Date.now()+15*60*1000;
 try{
  state={phase:'checking',message:'Checking for updates…'};
  const bytes=Buffer.from(await (await fetchOk(feed+'.json',15000)).arrayBuffer());
  const signature=Buffer.from(await (await fetchOk(feed+'.sig',15000)).text(),'base64');
  if(bytes.length>8192||!crypto.verify('sha256',bytes,{key:publicKey,padding:crypto.constants.RSA_PKCS1_PSS_PADDING,saltLength:32},signature))throw Error('Unverified update feed');
  const m=JSON.parse(bytes);
  if(!/^\d+\.\d+\.\d+$/.test(m.version)||m.platform!==platform||m.arch!==arch)throw Error('Invalid release');
  if(!newer(m.version,app.getVersion())){state={phase:'current',message:'Up to date'};return state;}
  const name=platform==='mac'?'Desksync-'+m.version+'-mac-'+arch+'.pkg':'Desksync-'+m.version+'-linux-'+(arch==='x64'?'amd64':'arm64')+'.deb';
  if(m.url!=='https://github.com/PeteZDj/desksync/releases/download/v'+m.version+'-desktop/'+name||!Number.isSafeInteger(m.bytes)||m.bytes<=0||m.bytes>600000000||!/^[0-9a-f]{64}$/.test(m.sha256))throw Error('Invalid installer');
  const cache=path.join(app.getPath('userData'),'updates');fs.mkdirSync(cache,{recursive:true,mode:0o700});
  const target=path.join(cache,name),tmp=target+'.partial';
  state={phase:'downloading',message:'Downloading '+m.version,progress:0};
  const hash=crypto.createHash('sha256');let count=0;
  try{
   const response=await fetchOk(m.url,600000);
   await pipeline(Readable.fromWeb(response.body),new Transform({transform(chunk,enc,done){count+=chunk.length;if(count>m.bytes)return done(Error('Installer too large'));hash.update(chunk);state.progress=Math.floor(count*100/m.bytes);done(null,chunk);}}),fs.createWriteStream(tmp,{mode:0o600}));
   if(count!==m.bytes||hash.digest('hex')!==m.sha256)throw Error('Installer checksum mismatch');
   fs.renameSync(tmp,target);
  }finally{fs.rmSync(tmp,{force:true});}
  ready={target,hash:m.sha256};state={phase:'ready',message:'Verified '+m.version+' · Open the installer to apply'};
 }catch{state={phase:'error',message:'Could not verify the update feed. Check again to retry.'};}
 finally{busy=false;if(state.phase!=='error')next=Date.now()+4*3600000;}
 return state;
}
async function install(){if(!ready)return state;const hash=crypto.createHash('sha256');for await(const chunk of fs.createReadStream(ready.target))hash.update(chunk);if(hash.digest('hex')!==ready.hash)throw Error('Installer changed. Check for updates again.');const error=await shell.openPath(ready.target);if(error)throw Error(error);return state;}
module.exports={check,install,status:()=>state};
