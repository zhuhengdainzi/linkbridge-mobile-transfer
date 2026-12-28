import fs from 'node:fs';
import path from 'node:path';
import { pipeline } from 'node:stream/promises';

const PATH=/^\/updates\/(?:update\.json|(v(\d{1,5}\.\d{1,5}\.\d{1,5})-preview)\/([^/]+))$/;
const names=v=>[`LinkBridge-Windows-x64-v${v}.exe`,`LinkBridge-Android-arm64-v${v}.apk`,`LinkBridge-iOS-v${v}-unsigned.ipa`];
function respond(res,code){res.writeHead(code,{'Cache-Control':'no-store','Content-Length':0});res.end();}
function regular(file){const s=fs.lstatSync(file);return s.isFile()&&!s.isSymbolicLink();}
function directory(dir){const s=fs.lstatSync(dir);return s.isDirectory()&&!s.isSymbolicLink();}
function rangeHeader(value,size){
 if(typeof value!=='string'||!Number.isSafeInteger(size)||size<=0)return null;
 const m=/^bytes=(\d*)-(\d*)$/.exec(value);
 if(!m||(!m[1]&&!m[2]))return null;
 let start,end;
 if(!m[1]){
  const suffix=Number(m[2]);if(!Number.isSafeInteger(suffix)||suffix<=0)return null;
  start=Math.max(size-suffix,0);end=size-1;
 }else{
  start=Number(m[1]);end=m[2]?Number(m[2]):size-1;
  if(!Number.isSafeInteger(start)||!Number.isSafeInteger(end)||start<0||start>=size||end<start)return null;
  end=Math.min(end,size-1);
 }
 return {start,end};
}
/** Only an explicitly configured, dedicated mirror directory is exposed.
 * The exact raw path is checked before any filesystem access (no percent
 * decoding, query strings, directory listings, generic static middleware).
 */
export function createUpdateMirror(directoryPath){
 const root=directoryPath?path.resolve(directoryPath):null;
 return async (req,res)=>{
  if(!root){respond(res,404);return;}
  if(req.method!=='GET'&&req.method!=='HEAD'){respond(res,405);return;}
  const m=PATH.exec(req.url||'');if(!m){respond(res,404);return;}
  const [,tag,version,name]=m;
  if(tag&&!names(version).includes(name)){respond(res,404);return;}
  let handle;
  try{
   if(!directory(root)){respond(res,404);return;}
   if(tag){
    const versionDir=path.join(root,tag);
    if(!directory(versionDir)||!regular(path.join(versionDir,'.verified.json'))){respond(res,404);return;}
   }
   const file=tag?path.join(root,tag,name):path.join(root,'update.json');
   if(!regular(file)){respond(res,404);return;}
   handle=await fs.promises.open(file,fs.constants.O_RDONLY|(fs.constants.O_NOFOLLOW??0));
   const s=await handle.stat();
   if(!s.isFile()||s.size<=0||s.size>(tag?512*1024**2:128*1024)){respond(res,404);return;}
   const headers={'Content-Type':tag?(name.endsWith('.apk')?'application/vnd.android.package-archive':'application/octet-stream'):'application/json; charset=utf-8',
    'Cache-Control':tag?'public, max-age=86400, immutable':'no-cache',
    'X-Content-Type-Options':'nosniff',
    'Accept-Ranges':'bytes'};
   if(tag)headers['Content-Disposition']=`attachment; filename="${name}"`;
   let start=0,end=s.size-1,status=200;
   if(req.headers.range!==undefined){
    const range=rangeHeader(req.headers.range,s.size);
    if(!range){res.writeHead(416,{...headers,'Content-Range':`bytes */${s.size}`,'Content-Length':0});res.end();return;}
    ({start,end}=range);status=206;
    headers['Content-Range']=`bytes ${start}-${end}/${s.size}`;
   }
   headers['Content-Length']=end-start+1;
   res.writeHead(status,headers);
   if(req.method==='HEAD'){res.end();return;}
   const stream=handle.createReadStream({start,end,autoClose:false});
   await pipeline(stream,res);
  }catch(e){
   if(!res.headersSent&&!res.destroyed)respond(res,e?.code==='ENOENT'||e?.code==='ELOOP'||e?.code==='ENOTDIR'?404:503);
   else if(!res.destroyed)res.destroy();
  }finally{if(handle)await handle.close().catch(()=>{});}
 };
}
