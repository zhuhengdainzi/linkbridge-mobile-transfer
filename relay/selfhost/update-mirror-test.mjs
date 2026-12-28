import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import {spawn} from 'node:child_process';
const folder=fs.mkdtempSync(path.join(os.tmpdir(),'lb-updates-http-'));
const root=path.join(folder,'mirror'),tag='v0.4.6-preview',name='LinkBridge-Windows-x64-v0.4.6.exe';
fs.mkdirSync(path.join(root,tag),{recursive:true});
const payload=Buffer.from('verified installer fixture');
fs.writeFileSync(path.join(root,tag,name),payload);
fs.writeFileSync(path.join(root,tag,'.verified.json'),'[]');
fs.writeFileSync(path.join(root,'update.json'),'[]');
fs.writeFileSync(path.join(folder,'private'),'do not serve');
fs.symlinkSync(path.join(folder,'private'),path.join(root,tag,'LinkBridge-Android-arm64-v0.4.6.apk'));
fs.mkdirSync(path.join(root,'v0.4.7-preview'));
fs.writeFileSync(path.join(root,'v0.4.7-preview','LinkBridge-Windows-x64-v0.4.7.exe'),'incomplete');
const base='http://127.0.0.1:18783';
const child=spawn(process.execPath,['server.mjs'],{cwd:new URL('.',import.meta.url),env:{...process.env,PORT:'18783',LINKBRIDGE_ENROLLMENT:'mirror-test-only-not-a-secret-1234',LINKBRIDGE_STATE:path.join(folder,'rooms.json'),LINKBRIDGE_UPDATE_MIRROR:root},stdio:['ignore','pipe','pipe']});
let err='';child.stderr.on('data',x=>err+=x);
async function get(route,expected=200,options={}){
 const r=await fetch(base+route,options);assert.equal(r.status,expected,route);return r;
}
function rawGet(route){
 return new Promise((resolve,reject)=>{http.get(base,{path:route},res=>{res.resume();res.on('end',()=>resolve(res.statusCode));}).on('error',reject);});
}
try{
 for(let i=0;i<50;i++){if(child.exitCode!==null)throw Error(err);try{if((await fetch(base+'/healthz')).ok)break;}catch{}await new Promise(r=>setTimeout(r,100));}
 assert.equal(await (await get('/updates/update.json')).text(),'[]');
 const asset='/updates/'+tag+'/'+name;
 const full=await get(asset);assert.equal(full.headers.get('content-length'),String(payload.length));assert.deepEqual(Buffer.from(await full.arrayBuffer()),payload);
 const head=await get(asset,200,{method:'HEAD'});assert.equal(head.headers.get('content-length'),String(payload.length));assert.equal((await head.arrayBuffer()).byteLength,0);
 const range=await get(asset,206,{headers:{Range:'bytes=2-7'}});assert.equal(range.headers.get('content-range'),`bytes 2-7/${payload.length}`);assert.deepEqual(Buffer.from(await range.arrayBuffer()),payload.subarray(2,8));
 const suffix=await get(asset,206,{headers:{Range:'bytes=-3'}});assert.deepEqual(Buffer.from(await suffix.arrayBuffer()),payload.subarray(-3));
 const open=await get(asset,206,{headers:{Range:'bytes=5-'}});assert.deepEqual(Buffer.from(await open.arrayBuffer()),payload.subarray(5));
 const invalid=await get(asset,416,{headers:{Range:'bytes=999-'}});assert.equal(invalid.headers.get('content-range'),`bytes */${payload.length}`);
 await get(asset,416,{headers:{Range:'bytes=0-1,4-5'}});
 await get(asset,405,{method:'POST'});
 await get(asset+'?x=1',404);
 await get('/updates/'+tag+'/LinkBridge-Android-arm64-v0.4.6.apk',404); // symlink
 await get('/updates/'+tag+'/LinkBridge-Windows-x64-v0.4.5.exe',404);
 await get('/updates/'+tag+'/',404);
 await get('/updates/'+tag+'/.verified.json',404);
 await get('/updates/v0.4.7-preview/LinkBridge-Windows-x64-v0.4.7.exe',404); // no verified marker
 assert.equal(await rawGet('/updates/../private'),404);
 assert.equal(await rawGet('/updates/%2e%2e/private'),404);
 assert.equal(await rawGet('/updates/'+tag+'/%2Fprivate'),404);
 console.log('PASS: public update manifest/package GET/HEAD, bounds, range/resume, exact filenames, traversal/symlink and staging isolation.');
}finally{
 if(child.exitCode===null){const done=new Promise(resolve=>child.once('exit',resolve));child.kill('SIGTERM');await done;}
 fs.rmSync(folder,{recursive:true,force:true});
}
