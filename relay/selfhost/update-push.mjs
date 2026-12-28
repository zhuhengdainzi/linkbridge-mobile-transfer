import fs from 'node:fs';
import path from 'node:path';
import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { fileURLToPath } from 'node:url';

const run=promisify(execFile);
const PART=4*1024*1024,MAX_ASSET=512*1024**2,MAX_TOTAL=3*MAX_ASSET,MAX_FEED=128*1024;
const HEX=/^[a-f0-9]{64}$/,TAG=/^v([0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5})-preview$/;
const REPO='https://github.com/zhuhengdainzi/linkbridge-mobile-transfer',MIRROR='https://hengnuoan.cn/linkbridge/updates';
const TOOL=fileURLToPath(new URL('./receive-update-push.py',import.meta.url));
const sha=data=>createHash('sha256').update(data).digest('hex');
const version=t=>TAG.exec(t)?.[1].split('.').map(Number);
function compare(a,b){const x=version(a),y=version(b);for(let i=0;i<3;i++)if(x[i]!==y[i])return Math.sign(x[i]-y[i]);return 0;}
const names=v=>[`LinkBridge-Windows-x64-v${v}.exe`,`LinkBridge-Android-arm64-v${v}.apk`,`LinkBridge-iOS-v${v}-unsigned.ipa`];
class PushError extends Error{constructor(status,code){super(code);this.status=status;this.code=code;}}
const fail=(status,code)=>{throw new PushError(status,code);};
function normalFeed(payload,mirror=false){
 if(!Array.isArray(payload)||payload.length!==1)fail(400,'invalid_manifest');
 const r=payload[0],match=typeof r?.tag_name==='string'&&TAG.exec(r.tag_name);
 if(!match||r.draft!==false||!Array.isArray(r.assets))fail(400,'invalid_manifest');
 const tag=r.tag_name,wanted=names(match[1]),prefix=mirror?`${MIRROR}/${tag}/`:`${REPO}/releases/download/${tag}/`;
 const byName=new Map();
 for(const a of r.assets){
  if(!wanted.includes(a?.name))continue;
  if(byName.has(a.name)||a.browser_download_url!==prefix+a.name||typeof a.digest!=='string'||!/^sha256:[a-f0-9A-F]{64}$/.test(a.digest)||!Number.isSafeInteger(a.size)||a.size<=0||a.size>MAX_ASSET)fail(400,'invalid_asset');
  byName.set(a.name,{name:a.name,browser_download_url:`${REPO}/releases/download/${tag}/`+a.name,digest:a.digest.toLowerCase(),size:a.size});
 }
 if(byName.size!==3)fail(400,'incomplete_manifest');
 const assets=wanted.map(n=>byName.get(n));
 if(assets.reduce((n,a)=>n+a.size,0)>MAX_TOTAL)fail(400,'release_too_large');
 return [{tag_name:tag,draft:false,assets}];
}
function regular(file){try{return fs.lstatSync(file).isFile();}catch(e){if(e.code==='ENOENT')return false;throw e;}}
function directory(file){try{return fs.lstatSync(file).isDirectory();}catch(e){if(e.code==='ENOENT')return false;throw e;}}
function exists(file){try{fs.lstatSync(file);return true;}catch(e){if(e.code==='ENOENT')return false;throw e;}}
function readBounded(file,max){
 if(!regular(file))fail(409,'invalid_stage');
 const fd=fs.openSync(file,fs.constants.O_RDONLY|(fs.constants.O_NOFOLLOW??0));
 try{const size=fs.fstatSync(fd).size;if(size>max)fail(409,'invalid_stage');return fs.readFileSync(fd);}finally{fs.closeSync(fd);}
}
function readJson(file){try{return JSON.parse(readBounded(file,MAX_FEED));}catch(e){if(e instanceof PushError)throw e;fail(409,'invalid_stage');}}
function fsyncDir(dir){const fd=fs.openSync(dir,'r');try{fs.fsyncSync(fd);}finally{fs.closeSync(fd);}}
function atomicFile(file,bytes){
 const dir=path.dirname(file),tmp=file+'.'+randomBytes(8).toString('hex')+'.tmp';
 let fd;
 try{fd=fs.openSync(tmp,'wx',0o600);fs.writeFileSync(fd,bytes);fs.fsyncSync(fd);fs.closeSync(fd);fd=undefined;fs.renameSync(tmp,file);fsyncDir(dir);}
 finally{if(fd!==undefined)fs.closeSync(fd);fs.rmSync(tmp,{force:true});}
}
function response(res,status,payload){
 if(res.destroyed||res.headersSent)return;
 const body=Buffer.from(JSON.stringify(payload));
 res.writeHead(status,{'Content-Type':'application/json','Cache-Control':'no-store','Content-Length':body.length});res.end(body);
}
function readBody(req,max){
 return new Promise((resolve,reject)=>{
  let size=0,done=false;const chunks=[];
  const abort=error=>{if(done)return;done=true;chunks.length=0;reject(error);req.resume();};
  const length=req.headers['content-length'];
  if(length!==undefined&&(!/^\d+$/.test(length)||Number(length)>max)){abort(new PushError(413,'body_too_large'));return;}
  req.on('data',b=>{if(done)return;size+=b.length;if(size>max){abort(new PushError(413,'body_too_large'));return;}chunks.push(b);});
  req.on('end',()=>{if(!done){done=true;resolve(Buffer.concat(chunks,size));}});
  req.on('error',()=>abort(new PushError(400,'incomplete_request')));
  req.on('aborted',()=>abort(new PushError(400,'incomplete_request')));
 });
}
export function createUpdatePush(mirrorPath,secret){
 const root=mirrorPath?path.resolve(mirrorPath):null;
 const enabled=!!root&&typeof secret==='string'&&HEX.test(secret);
 const stageRoot=root?path.join(root,'.push-staging'):null;
 const busy=new Set();let inflight=0;
 function authorized(req){
  const auth=req.headers.authorization;
  return typeof auth==='string'&&auth.length===71&&auth.startsWith('Bearer ')&&timingSafeEqual(Buffer.from(auth.slice(7),'utf8'),Buffer.from(secret,'utf8'));
 }
 function init(){
  if(!directory(root))fail(503,'mirror_not_configured');
  if(!exists(stageRoot)){fs.mkdirSync(stageRoot,{mode:0o700});fsyncDir(root);}
  if(!directory(stageRoot))fail(503,'invalid_staging_root');
 }
 function readStage(id){
  if(!HEX.test(id))fail(404,'upload_not_found');
  const folder=path.join(stageRoot,id);
  if(!directory(folder))fail(404,'upload_not_found');
  const raw=readBounded(path.join(folder,'manifest.json'),MAX_FEED);
  if(sha(raw)!==id)fail(409,'invalid_stage');
  const feed=normalFeed(JSON.parse(raw));
  const {tag_name:tag,assets}=feed[0];
  return {id,folder,tag,assets,feed};
 }
 const nchunks=a=>Math.ceil(a.size/PART);
 function chunkSize(a,i){return Math.min(PART,a.size-i*PART);}
 function chunkPath(s,a,i){return path.join(s.folder,`asset-${a}`,`${i}.part`);}
 function status(s){
  const received=s.assets.map((a,j)=>{
   const out=[];for(let i=0;i<nchunks(a);i++){const f=chunkPath(s,j,i);if(regular(f)&&fs.statSync(f).size===chunkSize(a,i))out.push(i);}return out;
  });
  return {id:s.id,tag:s.tag,received,verified:directory(path.join(s.folder,'prepared'))&&regular(path.join(s.folder,'prepared','.verified.json')),committed:false};
 }
 function currentFeed(){
  const file=path.join(root,'update.json');
  if(!exists(file))return null;
  return normalFeed(readJson(file),true);
 }
 function checkVersion(feed){
  const old=currentFeed();if(!old)return false;
  const c=compare(feed[0].tag_name,old[0].tag_name);
  if(c<0)fail(409,'downgrade_refused');
  if(c===0&&JSON.stringify(feed)!==JSON.stringify(old))fail(409,'version_conflict');
  return c===0;
 }
 function cleanKnownStage(s){
  // Stage names are a digest strictly confined to the dedicated staging root.
  if(!HEX.test(s.id)||s.folder!==path.join(stageRoot,s.id)||!directory(s.folder))fail(409,'invalid_stage');
  fs.rmSync(s.folder,{recursive:true,force:true});fsyncDir(stageRoot);
 }
 function admit(feed,excluded=null){
  const total=feed[0].assets.reduce((n,a)=>n+a.size,0);
  let sessions=0,reserved=0;
  for(const e of fs.readdirSync(stageRoot,{withFileTypes:true})){
   if(!e.isDirectory()||!HEX.test(e.name)||e.name===excluded)continue;
   try{
    const s=readStage(e.name),st=fs.statSync(s.folder),verified=status(s).verified;
    if(!busy.has(s.id)&&Date.now()-st.mtimeMs>(verified?7:1)*86400000){cleanKnownStage(s);continue;}
    sessions++;reserved+=s.assets.reduce((n,a)=>n+a.size,0);
   }catch{sessions++;reserved+=MAX_TOTAL;} // Unknown state is never deleted.
  }
  if(sessions>=2||reserved+total>2*MAX_TOTAL)fail(429,'staging_quota');
  const f=fs.statfsSync(root);
  if(Number(f.bavail)*Number(f.bsize)<2*total+16*1024**2)fail(507,'insufficient_disk');
 }
 async function helper(operation,s){
  try{
   const {stdout}=await run('python3',[TOOL,'--directory',root,'--id',s.id,'--operation',operation],{
    timeout:120000,maxBuffer:1024,env:{PATH:process.env.PATH||'/usr/bin:/bin',LANG:'C.UTF-8',PYTHONDONTWRITEBYTECODE:'1'}});
   return stdout.trim();
  }catch(e){
   if(e.code===75)fail(409,'mirror_busy');
   if(e.code===76)fail(409,'upload_busy');
   if(e.code===65)fail(409,'verification_failed');
   if(e.code===73)fail(409,'version_conflict');
   if(e.code===74)fail(503,'publish_failed');
   fail(503,'receiver_failed');
  }
 }
 return async (req,res)=>{
  if(!enabled){req.resume();response(res,404,{error:'not_found'});return;}
  try{if(!authorized(req)){req.resume();response(res,401,{error:'unauthorized'});return;}}catch{req.resume();response(res,401,{error:'unauthorized'});return;}
  if(inflight>=8){req.resume();response(res,429,{error:'push_busy'});return;}inflight++;
  let locked=null;
  try{
   init();
   if(req.url==='/push/begin'&&req.method==='POST'){
    let body;try{body=JSON.parse(await readBody(req,MAX_FEED));}catch(e){if(e instanceof PushError)throw e;fail(400,'invalid_manifest');}
    const feed=normalFeed(body),raw=Buffer.from(JSON.stringify(feed)),id=sha(raw),folder=path.join(stageRoot,id);
    const same=checkVersion(feed);
    if(busy.has(id))fail(409,'upload_busy');busy.add(id);locked=id;
    const isNew=!exists(folder);
    if(isNew){
     // If already published, inspect via a small manifest-only staging dir;
     // no capacity reservation is required unless actual bytes need repair.
     if(!same)admit(feed);
     fs.mkdirSync(folder,{mode:0o700});
     try{atomicFile(path.join(folder,'manifest.json'),raw);fsyncDir(stageRoot);}
     catch(e){fs.rmSync(folder,{recursive:true,force:true});throw e;}
    }
    const s=readStage(id);
    if(same){
     const result=await helper('inspect',s);
     if(result==='published'){cleanKnownStage(s);response(res,200,{id,tag:s.tag,committed:true,verified:true,received:[[],[],[]]});return;}
     // The current feed matches but local bytes need recovery. At most one
     // deterministic stage for this exact release; check disk before repair.
     if(isNew){
      // A same-version corrupt repair needs the normal staging reservation.
      // Exclude our just-created tiny manifest from that count.
      try{admit(feed,id);}catch(e){cleanKnownStage(s);throw e;}
     }
    }
    response(res,200,status(s));return;
   }
   const m=/^\/push\/([a-f0-9]{64})(?:\/(verify|publish|parts\/([0-2])\/(0|[1-9][0-9]{0,2})))?$/.exec(req.url||'');
   if(!m)fail(404,'not_found');
   const [,id,action,assetText,indexText]=m,s=readStage(id);
   if(busy.has(id))fail(409,'upload_busy');busy.add(id);locked=id;
   if(!action&&req.method==='GET'){response(res,200,status(s));return;}
   if(action==='verify'&&req.method==='POST'){
    await helper('verify',s);response(res,200,status(s));return;
   }
   if(action==='publish'&&req.method==='POST'){
    if(!status(s).verified)fail(409,'verification_required');
    await helper('publish',s);
    cleanKnownStage(s);
    response(res,200,{id,tag:s.tag,verified:true,committed:true});return;
   }
   if(assetText!==undefined&&req.method==='PUT'){
    if(status(s).verified)fail(409,'already_verified');
    const j=Number(assetText),i=Number(indexText),a=s.assets[j];
    if(i>=nchunks(a))fail(400,'invalid_chunk_index');
    const digest=req.headers['x-linkbridge-chunk-sha256'];
    if(typeof digest!=='string'||!HEX.test(digest))fail(400,'invalid_chunk_digest');
    const data=await readBody(req,PART);
    if(data.length!==chunkSize(a,i)||sha(data)!==digest)fail(409,'chunk_checksum_failed');
    const dir=path.join(s.folder,`asset-${j}`);
    if(!exists(dir)){fs.mkdirSync(dir,{mode:0o700});fsyncDir(s.folder);}
    if(!directory(dir))fail(409,'invalid_stage');
    const file=chunkPath(s,j,i);
    if(exists(file)&&!regular(file))fail(409,'invalid_stage');
    if(!regular(file)||sha(readBounded(file,PART))!==digest)atomicFile(file,data);
    fs.utimesSync(s.folder,new Date(),new Date());
    response(res,200,{ok:true,index:i});return;
   }
   fail(405,'method_not_allowed');
  }catch(e){
   if(e instanceof PushError)response(res,e.status,{error:e.code,...(e.code==='mirror_busy'?{verified:true}: {})});
   else{console.error('Update push operation failed');response(res,503,{error:'push_unavailable'});}
  }finally{if(locked!==null)busy.delete(locked);inflight--;if(!req.complete)req.resume();}
 };
}
