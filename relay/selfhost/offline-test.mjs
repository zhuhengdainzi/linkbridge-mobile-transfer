import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import {spawn} from 'node:child_process';
import {createCipheriv,createDecipheriv,randomBytes} from 'node:crypto';
import {OfflineMailbox,Limits} from './offline-mailbox.mjs';
const folder=fs.mkdtempSync(path.join(os.tmpdir(),'lb-offline-test-'));
const state=path.join(folder,'rooms.json');
const code='offline-test-enrollment-not-real-1234',room='a'.repeat(64),peer='b'.repeat(64),other='c'.repeat(64),host='d'.repeat(64),phone='e'.repeat(64),otherPhone='f'.repeat(64);
const id='1'.repeat(32),id2='2'.repeat(32);
const base='http://127.0.0.1:18782';
const prefix='/v2/offline/'+room;
const peerPath=prefix+'/peers/'+peer;
const key=randomBytes(32);
function enc(bytes,aad){const nonce=randomBytes(12),c=createCipheriv('aes-256-gcm',key,nonce);c.setAAD(Buffer.from(aad));return Buffer.concat([nonce,c.update(bytes),c.final(),c.getAuthTag()]);}
function dec(bytes,aad){const d=createDecipheriv('aes-256-gcm',key,bytes.subarray(0,12));d.setAAD(Buffer.from(aad));d.setAuthTag(bytes.subarray(-16));return Buffer.concat([d.update(bytes.subarray(12,-16)),d.final()]);}
const aad=(dir,id,index)=>'LinkBridge offline v1:'+room+':'+peer+':'+dir+':'+id+':'+index;
async function request(route,method='GET',auth,body,extra={},url=base){
 const headers={...extra};if(auth)headers.Authorization='Bearer '+auth;
 if(body!==undefined&&!Buffer.isBuffer(body)){body=JSON.stringify(body);headers['Content-Type']='application/json';}
 return fetch(url+route,{method,headers,body});
}
async function status(route,method,auth,body,expected=200,extra={},url=base){const r=await request(route,method,auth,body,extra,url);const text=await r.text();assert.equal(r.status,expected,method+' '+route+': '+text);try{return JSON.parse(text);}catch{return text;}}
let child;
async function start(){
 child=spawn(process.execPath,['server.mjs'],{cwd:new URL('.',import.meta.url),env:{...process.env,PORT:'18782',LINKBRIDGE_ENROLLMENT:code,LINKBRIDGE_STATE:state},stdio:['ignore','pipe','pipe']});
 let errors='';child.stderr.on('data',d=>errors+=d);
 for(let i=0;i<50;i++){if(child.exitCode!==null)throw Error(errors);try{if((await fetch(base+'/healthz')).ok)return;}catch{}await new Promise(r=>setTimeout(r,100));}
 throw Error('relay start timeout '+errors);
}
async function stop(){
 if(!child)return;const c=child;child=null;
 if(c.exitCode===null){const done=new Promise(resolve=>c.once('exit',resolve));c.kill('SIGTERM');await done;}
}
try{
 await start();
 await status(prefix+'/host','POST',code,undefined,403,{'X-LinkBridge-Host':host});
 await status('/v1/enroll/'+room,'POST',code);
 await status(prefix+'/host','POST',wrong(),undefined,401,{'X-LinkBridge-Host':host});
 await status(prefix+'/host','POST',code,undefined,200,{'X-LinkBridge-Host':host});
 await status(prefix+'/host','POST',code,undefined,200,{'X-LinkBridge-Host':host});
 await status(prefix+'/host','POST',code,undefined,409,{'X-LinkBridge-Host':phone});
 await status(peerPath,'PUT',phone,{auth:phone},401);
 await status(peerPath,'PUT',host,{auth:phone});
 await status(peerPath,'PUT',host,{auth:phone});
 await status(peerPath,'PUT',host,{auth:otherPhone},409);
 await status(prefix+'/peers/'+other,'PUT',host,{auth:otherPhone});
 const p=peerPath+'/h2p/'+id;
 // Real AES-GCM ciphertext; the server never receives plaintext or key.
 const metadata=Buffer.from('sensitive message and filename');
 const data=randomBytes(1048576);
 const a=enc(metadata,aad('h2p',id,0)),b=enc(data,aad('h2p',id,1));
 const manifest={parts:2,totalBytes:a.length+b.length};
 await status(p,'PUT',phone,manifest,403);
 await status(p,'PUT',host,{parts:0,totalBytes:0},400);
 assert.deepEqual((await status(p,'PUT',host,manifest)).received,[]);
 await status(p,'PUT',host,{parts:1,totalBytes:a.length},409);
 await status(p,'GET',phone,undefined,404);
 assert.deepEqual(await status(peerPath+'/h2p','GET',phone),[]);
 await status(peerPath+'/h2p','GET',host,undefined,403);
 await status(p+'/parts/2','PUT',host,a,400);
 await status(p+'/parts/0','PUT',host,Buffer.alloc(27),400);
 await status(p+'/parts/0','PUT',host,Buffer.alloc(Limits.chunk+1),413);
 await status(p+'/parts/0','PUT',host,a);
 await status(p+'/parts/0','PUT',host,Buffer.alloc(a.length,0xff)); // immutable: duplicate ignored
 await status(p+'/parts/0','GET',phone,undefined,404);
 await status(p+'/parts/0','GET',host,undefined,403);
 await status(p+'/commit','POST',host,undefined,409);
 // Server process restart during an interrupted upload; existing part durable.
 await stop();await start();
 assert.deepEqual((await status(p,'GET',host)).received,[0]);
 await status(p+'/parts/1','PUT',host,b);
 const committed=await status(p+'/commit','POST',host);
 assert.equal(committed.committed,true);assert.equal(committed.acked,false);
 assert.equal(await status(p+'/commit','POST',host).then(x=>x.committed),true);
 assert.equal(new Date(committed.expiresAt)-new Date(committed.createdAt),Limits.ttl);
 // Phone receives when it comes online, independently of host connection.
 await stop();await start();
 const list=await status(peerPath+'/h2p','GET',phone);assert.equal(list.length,1);assert.equal(list[0].id,id);
 await status(p,'GET',otherPhone,undefined,401);
 await status(prefix+'/peers/'+other+'/h2p','GET',phone,undefined,401);
 await status(p+'/ack','POST',host,undefined,403);
 const response0=await request(p+'/parts/0','GET',phone);
 const response1=await request(p+'/parts/1','GET',phone);
 assert.equal(response0.status,200);assert.equal(response1.status,200);
 assert.deepEqual(dec(Buffer.from(await response0.arrayBuffer()),aad('h2p',id,0)),metadata);
 assert.deepEqual(dec(Buffer.from(await response1.arrayBuffer()),aad('h2p',id,1)),data);
 assert.equal((await status(p+'/ack','POST',phone)).acked,true);
 assert.equal((await status(p+'/ack','POST',phone)).acked,true);
 assert.deepEqual(await status(peerPath+'/h2p','GET',phone),[]);
 assert.equal((await status(p,'GET',host)).acked,true);

 // Reverse direction, same phone isolation.
 const q=peerPath+'/p2h/'+id2,z=enc(Buffer.from('phone to computer offline'),aad('p2h',id2,0));
 await status(q,'PUT',phone,{parts:1,totalBytes:z.length});
 await status(q+'/parts/0','PUT',phone,z);
 await status(q+'/commit','POST',phone);
 await status(q+'/ack','POST',phone,undefined,403);
 assert.equal((await status(peerPath+'/p2h','GET',host))[0].id,id2);
 const r=await request(q+'/parts/0','GET',host);assert.deepEqual(dec(Buffer.from(await r.arrayBuffer()),aad('p2h',id2,0)),Buffer.from('phone to computer offline'));
 assert.equal((await status(q+'/ack','POST',host)).acked,true);
 // Reservations count toward quota before upload (four max manifests exceed 2 GiB).
 for(let i=3;i<=6;i++){
  const p2=peerPath+'/h2p/'+i.toString(16).repeat(32);
  await status(p2,'PUT',host,{parts:Limits.parts,totalBytes:Limits.total},i===6?429:200);
 }
 // Revocation removes auth & durable content. Re-enroll must not revive old peer.
 await status('/v1/revoke/'+room,'POST',code);
 await status(p,'GET',host,undefined,403);
 await status('/v1/enroll/'+room,'POST',code);
 await status(p,'GET',host,undefined,401);
 await status(prefix+'/host','POST',code,undefined,200,{'X-LinkBridge-Host':host});
 await status(peerPath,'PUT',host,{auth:phone});
 await status(p,'GET',host,undefined,404);
 await stop();

 // Deterministic clock verifies TTL, grace, receipts and quota release without
 // mutating production clocks or sleeping for days.
 let clock=1700000000000;
 const isolatedRoot=path.join(folder,'clock');
 const options={isEnrolled:r=>r===room,authorizeEnrollment:req=>req.headers.authorization==='Bearer '+code,now:()=>clock,ttl:10000,ackGrace:1000,quota:128};
 let box=new OfflineMailbox(isolatedRoot,options);
 const httpServer=http.createServer((req,res)=>void box.handle(req,res));
 await new Promise(resolve=>httpServer.listen(0,'127.0.0.1',resolve));
 const url='http://127.0.0.1:'+httpServer.address().port;
 const st=(route,method,auth,body,expected=200,extra={})=>status(route,method,auth,body,expected,extra,url);
 try{
  await st(prefix+'/host','POST',code,undefined,200,{'X-LinkBridge-Host':host});
  await st(peerPath,'PUT',host,{auth:phone});
  const p=peerPath+'/h2p/'+id;
  const q=peerPath+'/h2p/'+id2;
  await st(p,'PUT',host,{parts:1,totalBytes:80});
  await st(p+'/parts/0','PUT',host,Buffer.alloc(80,7));
  await st(p+'/commit','POST',host);
  await st(q,'PUT',host,{parts:1,totalBytes:80},429);
  await st(p+'/ack','POST',phone);
  clock+=999;box.prune();assert.equal(fs.existsSync(box.file(room,peer,'h2p',id,0)),true);
  clock++;box.prune();assert.equal(fs.existsSync(box.file(room,peer,'h2p',id,0)),false);
  assert.equal((await st(p,'GET',host)).acked,true);
  await st(q,'PUT',host,{parts:1,totalBytes:80});
  box.close();box=new OfflineMailbox(isolatedRoot,options);
  assert.equal((await st(p,'GET',host)).acked,true);
  clock+=10000;box.prune();await st(p,'GET',host,undefined,404);await st(q,'GET',host,undefined,404);
 }finally{await new Promise(resolve=>httpServer.close(resolve));box.close();}
 console.log('PASS: real HTTP server, encrypted chunks, interruption/resume/restart, both offline directions, peer/token isolation, acknowledgements, malformed input, quota, revocation, TTL and grace cleanup.');
}finally{await stop();fs.rmSync(folder,{recursive:true,force:true});}
function wrong(){return '9'.repeat(64);}
