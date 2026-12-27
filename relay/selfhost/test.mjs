import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { WebSocket } from 'ws';
const folder=fs.mkdtempSync(path.join(os.tmpdir(),'lb-test-'));
const port=18781,code='test-only-not-a-production-secret-1234';
const base='http://127.0.0.1:'+port,wsBase=base.replace('http','ws');
const room='a'.repeat(64),wrong='b'.repeat(64), headers={Authorization:'Bearer '+code};
const child=spawn(process.execPath,['server.mjs'],{env:{...process.env,PORT:String(port),LINKBRIDGE_ENROLLMENT:code,LINKBRIDGE_STATE:path.join(folder,'rooms.json')},stdio:['ignore','pipe','pipe']});
function msg(socket){return new Promise((resolve,reject)=>{const timer=setTimeout(()=>reject(Error('websocket timeout')),4000);socket.once('message',(data,binary)=>{clearTimeout(timer);resolve(binary?data:data.toString());});});}
function make(role,id=room){const socket=new WebSocket(wsBase+'/v1/connect/'+id+'/'+role,{perMessageDeflate:false});return socket;}
const sockets=[];
try{
 for(let i=0;i<50;i++){try{if((await fetch(base+'/healthz')).ok)break;}catch{} await new Promise(r=>setTimeout(r,100));}
 assert.equal(await(await fetch(base+'/healthz')).text(),'LinkBridge relay v1');
 assert.equal((await fetch(base+'/v1/enroll/'+room,{method:'POST'})).status,401);
 assert.equal((await fetch(base+'/v1/enroll/'+room,{method:'POST',headers})).status,200);
 const invalid=make('phone',wrong);sockets.push(invalid);
 await new Promise((resolve,reject)=>{invalid.on('error',e=>{assert.match(e.message,/403/);resolve();});invalid.once('open',()=>reject(Error('unknown room accepted')));});
 const host1=make('host');sockets.push(host1);assert.equal(await msg(host1),'waiting');
 const host2=make('host');sockets.push(host2);assert.equal(await msg(host2),'waiting');
 const h1=msg(host1), phone1=make('phone');sockets.push(phone1);
 assert.equal(await msg(phone1),'ready');assert.equal(await h1,'ready');
 const h2=msg(host2),phone2=make('phone');sockets.push(phone2);
 assert.equal(await msg(phone2),'ready');assert.equal(await h2,'ready');
 const p1=msg(phone1),p2=msg(phone2);
 host1.send(Buffer.from('android'));host2.send(Buffer.from('ios'));
 assert.equal((await p1).toString(),'android');assert.equal((await p2).toString(),'ios');
 let a1=msg(host1),a2=msg(host2);phone1.send('ack');phone2.send('ack');
 assert.equal(await a1,'ack');assert.equal(await a2,'ack');
 a1=msg(host1);a2=msg(host2);phone1.send(Buffer.from('return A'));phone2.send(Buffer.from('return B'));
 assert.equal((await a1).toString(),'return A');assert.equal((await a2).toString(),'return B');
 const r1=msg(phone1),r2=msg(phone2);host1.send('ack');host2.send('ack');assert.equal(await r1,'ack');assert.equal(await r2,'ack');
 assert.equal((await fetch(base+'/v1/revoke/'+room,{method:'POST',headers})).status,200);
 assert.deepEqual(JSON.parse(fs.readFileSync(path.join(folder,'rooms.json'))),[]);
 console.log('PASS: two simultaneous independently isolated full duplex relay sessions; invalid code/room rejected, revocation persisted.');
}finally{for(const ws of sockets)ws.terminate();child.kill('SIGTERM');await new Promise(r=>child.once('exit',r));fs.rmSync(folder,{recursive:true,force:true});}
