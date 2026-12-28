import fs from 'node:fs';
import path from 'node:path';
import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { DatabaseSync } from 'node:sqlite';

export const Limits=Object.freeze({chunk:1048576+28,parts:513,total:513*(1048576+28),quota:2*1024**3,ttl:7*86400000,ackGrace:86400000,peers:128,messages:4096,partsReserved:32768,inflight:24});
const ROOM=/^[a-f0-9]{64}$/;
const ROUTE=/^\/v2\/offline\/([a-f0-9]{64})\/(host|peers\/([a-f0-9]{64})(?:\/(h2p|p2h)(?:\/([a-f0-9]{32})(?:\/(commit|ack|parts\/(0|[1-9][0-9]{0,2})))?)?)?)$/;
class HttpError extends Error{constructor(status,message){super(message);this.status=status;}}
const fail=(status,message)=>{throw new HttpError(status,message);};
const hash=token=>createHash('sha256').update(token,'ascii').digest();
function matches(stored,token){return stored&&ROOM.test(token)&&timingSafeEqual(Buffer.from(stored),hash(token));}
function bearer(req){const value=req.headers.authorization;return typeof value==='string'&&value.startsWith('Bearer ')?value.slice(7):'';}
function send(res,status,value){if(res.destroyed||res.headersSent)return;const body=Buffer.from(JSON.stringify(value));res.writeHead(status,{'Content-Type':'application/json','Content-Length':body.length,'Cache-Control':'no-store'});res.end(body);}
function sendPart(res,body){if(res.destroyed||res.headersSent)return;res.writeHead(200,{'Content-Type':'application/octet-stream','Content-Length':body.length,'Cache-Control':'no-store'});res.end(body);}
function readBody(req,max){
 return new Promise((resolve,reject)=>{
  let size=0,done=false;const chunks=[];
  function rejectBody(error){if(done)return;done=true;chunks.length=0;reject(error);req.resume();}
  const length=req.headers['content-length'];
  if(length!==undefined&&(!/^\d+$/.test(length)||Number(length)>max)){rejectBody(new HttpError(413,'Request body too large'));return;}
  req.on('data',data=>{if(done)return;size+=data.length;if(size>max){rejectBody(new HttpError(413,'Request body too large'));return;}chunks.push(data);});
  req.on('end',()=>{if(done)return;done=true;resolve(Buffer.concat(chunks,size));});
  req.on('error',()=>rejectBody(new HttpError(400,'Incomplete request')));
  req.on('aborted',()=>rejectBody(new HttpError(400,'Incomplete request')));
 });
}
async function readJson(req){
 const buffer=await readBody(req,4096);
 try{const x=JSON.parse(buffer.toString('utf8'));if(!x||typeof x!=='object'||Array.isArray(x))throw Error();return x;}catch{fail(400,'Invalid JSON');}
}
function syncDir(dir){
 let fd;
 try{fd=fs.openSync(dir,'r');fs.fsyncSync(fd);}finally{if(fd!==undefined)fs.closeSync(fd);}
}
function writeAtomic(file,bytes){
 const dir=path.dirname(file);
 // fsync each newly created directory's parent; sync the final file contents
 // and rename before recording its existence in SQLite.
 const absent=[];for(let p=dir;!fs.existsSync(p);p=path.dirname(p))absent.push(p);
 fs.mkdirSync(dir,{recursive:true,mode:0o700});
 for(const p of absent.reverse())syncDir(path.dirname(p));
 const temp=file+'.'+randomBytes(8).toString('hex')+'.tmp';
 let fd;
 try{
  fd=fs.openSync(temp,'wx',0o600);fs.writeFileSync(fd,bytes);fs.fsyncSync(fd);fs.closeSync(fd);fd=undefined;
  fs.renameSync(temp,file);syncDir(dir);
 }finally{if(fd!==undefined)fs.closeSync(fd);fs.rmSync(temp,{force:true});}
}
export class OfflineMailbox {
 constructor(root,{isEnrolled,authorizeEnrollment,now=Date.now,quota=Limits.quota,ttl=Limits.ttl,ackGrace=Limits.ackGrace}={}){
  this.root=path.resolve(root);this.blobs=path.join(this.root,'blobs');this.isEnrolled=isEnrolled;this.authorizeEnrollment=authorizeEnrollment;this.now=now;this.quota=quota;this.ttl=ttl;this.ackGrace=ackGrace;this.inflight=0;
  fs.mkdirSync(this.blobs,{recursive:true,mode:0o700});
  const dbPath=path.join(this.root,'mailbox.sqlite');
  this.db=new DatabaseSync(dbPath);
  fs.chmodSync(dbPath,0o600);
  this.db.exec(`PRAGMA foreign_keys=ON;PRAGMA journal_mode=WAL;PRAGMA synchronous=FULL;
  CREATE TABLE IF NOT EXISTS hosts(room TEXT PRIMARY KEY,auth BLOB NOT NULL);
  CREATE TABLE IF NOT EXISTS peers(room TEXT NOT NULL REFERENCES hosts(room) ON DELETE CASCADE,peer TEXT NOT NULL,auth BLOB NOT NULL,PRIMARY KEY(room,peer));
  CREATE TABLE IF NOT EXISTS messages(room TEXT NOT NULL,peer TEXT NOT NULL,dir TEXT NOT NULL,id TEXT NOT NULL,parts INTEGER NOT NULL,totalBytes INTEGER NOT NULL,createdAt INTEGER NOT NULL,expiresAt INTEGER NOT NULL,committed INTEGER NOT NULL DEFAULT 0,ackedAt INTEGER,purged INTEGER NOT NULL DEFAULT 0,
   PRIMARY KEY(room,peer,dir,id),FOREIGN KEY(room,peer) REFERENCES peers(room,peer) ON DELETE CASCADE);
  CREATE TABLE IF NOT EXISTS chunks(room TEXT NOT NULL,peer TEXT NOT NULL,dir TEXT NOT NULL,id TEXT NOT NULL,idx INTEGER NOT NULL,size INTEGER NOT NULL,
   PRIMARY KEY(room,peer,dir,id,idx),FOREIGN KEY(room,peer,dir,id) REFERENCES messages(room,peer,dir,id) ON DELETE CASCADE);`);
  this.recover();
  this.timer=setInterval(()=>{try{this.prune();}catch{console.error('Offline mailbox cleanup unavailable');}},60000);
  this.timer.unref();
 }
 close(){clearInterval(this.timer);this.db.close();}
 dir(room,peer,dir,id){return path.join(this.blobs,room,peer,dir,id);}
 file(room,peer,dir,id,index){return path.join(this.dir(room,peer,dir,id),String(index)+'.part');}
 message(key){return this.db.prepare('SELECT * FROM messages WHERE room=? AND peer=? AND dir=? AND id=?').get(...key);}
 chunks(key){return this.db.prepare('SELECT idx,size FROM chunks WHERE room=? AND peer=? AND dir=? AND id=? ORDER BY idx').all(...key);}
 manifest(row){
  const key=[row.room,row.peer,row.dir,row.id];
  return {id:row.id,parts:row.parts,totalBytes:row.totalBytes,received:this.chunks(key).map(x=>x.idx),committed:!!row.committed,acked:row.ackedAt!==null,createdAt:new Date(row.createdAt).toISOString(),expiresAt:new Date(row.expiresAt).toISOString()};
 }
 removeMessage(row){
  const key=[row.room,row.peer,row.dir,row.id];
  // Only expired or invalid messages reach here. Preserve their quota
  // reservation until unlink completes; restart cleanup resumes safely.
  fs.rmSync(this.dir(...key),{recursive:true,force:true}); 
  this.db.prepare('DELETE FROM messages WHERE room=? AND peer=? AND dir=? AND id=?').run(...key);
 }
 revoke(room){
  if(!ROOM.test(room))return;
  // Disable auth even if blob cleanup fails. Startup recover removes orphaned rooms.
  this.db.prepare('DELETE FROM hosts WHERE room=?').run(room);
  fs.rmSync(path.join(this.blobs,room),{recursive:true,force:true});
 }
 prune(){
  const now=this.now();
  for(const row of this.db.prepare('SELECT * FROM messages WHERE expiresAt<=?').all(now))this.removeMessage(row);
  for(const row of this.db.prepare('SELECT * FROM messages WHERE ackedAt IS NOT NULL AND ackedAt<=? AND purged=0').all(now-this.ackGrace)){
   const key=[row.room,row.peer,row.dir,row.id];
   fs.rmSync(this.dir(...key),{recursive:true,force:true});
   this.db.prepare('UPDATE messages SET purged=1 WHERE room=? AND peer=? AND dir=? AND id=?').run(...key);
  }
 }
 recover(){
  for(const row of this.db.prepare('SELECT room FROM hosts').all())if(!this.isEnrolled(row.room))this.revoke(row.room);
  this.prune();
  const referenced=new Set();
  for(const row of this.db.prepare('SELECT * FROM messages WHERE purged=0').all()){
   const key=[row.room,row.peer,row.dir,row.id],chunks=this.chunks(key);
   const missing=chunks.some(c=>{try{return fs.statSync(this.file(...key,c.idx)).size!==c.size;}catch{return true;}});
   if(missing){
    // Committed ciphertext is never served in a corrupted/partial state.
    // Acked rows remain receipts; interrupted grace cleanup releases quota.
    if(row.ackedAt!==null){fs.rmSync(this.dir(...key),{recursive:true,force:true});this.db.prepare('UPDATE messages SET purged=1 WHERE room=? AND peer=? AND dir=? AND id=?').run(...key);}
    else this.removeMessage(row);
    continue;
   }
   for(const c of chunks)referenced.add(this.file(...key,c.idx));
  }
  const walk=dir=>{
   for(const e of fs.readdirSync(dir,{withFileTypes:true})){
    const f=path.join(dir,e.name);
    if(e.isDirectory())walk(f);
    else if(!referenced.has(f))fs.rmSync(f,{force:true});
   }
   if(dir!==this.blobs&&fs.readdirSync(dir).length===0)fs.rmdirSync(dir);
  };
  walk(this.blobs);
 }
 requireRoom(room){if(!this.isEnrolled(room))fail(403,'Forbidden');}
 hostAuth(room,token){
  const row=this.db.prepare('SELECT auth FROM hosts WHERE room=?').get(room);
  if(!matches(row?.auth,token))fail(401,'Unauthorized');
 }
 role(room,peer,token){
  const host=this.db.prepare('SELECT auth FROM hosts WHERE room=?').get(room);
  if(matches(host?.auth,token)){
   if(!this.db.prepare('SELECT 1 FROM peers WHERE room=? AND peer=?').get(room,peer))fail(404,'Unknown peer');
   return 'host';
  }
  const phone=this.db.prepare('SELECT auth FROM peers WHERE room=? AND peer=?').get(room,peer);
  if(matches(phone?.auth,token))return 'phone';
  fail(401,'Unauthorized');
 }
 requireMessage(key){const row=this.message(key);if(!row||row.expiresAt<=this.now())fail(404,'Message unavailable');return row;}
 async handle(req,res){
  if(this.inflight>=Limits.inflight){req.resume();send(res,429,{error:'Mailbox busy'});return;}
  this.inflight++;
  try{
   const m=ROUTE.exec(req.url||'');
   if(!m)fail(404,'Not found');
   const [,room,action,peer,dir,id,tail,indexStr]=m,method=req.method,token=bearer(req);
   this.requireRoom(room);
   if(action==='host'){
    if(method!=='POST')fail(405,'Method not allowed');
    if(!this.authorizeEnrollment(req))fail(401,'Unauthorized');
    const secret=req.headers['x-linkbridge-host'];
    if(typeof secret!=='string'||!ROOM.test(secret))fail(400,'Invalid host secret');
    const old=this.db.prepare('SELECT auth FROM hosts WHERE room=?').get(room);
    if(old&&!matches(old.auth,secret))fail(409,'Host already registered');
    if(!old)this.db.prepare('INSERT INTO hosts(room,auth) VALUES (?,?)').run(room,hash(secret));
    send(res,200,{ok:true});return;
   }
   if(!dir){
    if(method!=='PUT')fail(405,'Method not allowed');
    this.hostAuth(room,token);
    const body=await readJson(req);
    this.requireRoom(room);this.hostAuth(room,token);
    if(typeof body.auth!=='string'||!ROOM.test(body.auth))fail(400,'Invalid peer secret');
    if(matches(this.db.prepare('SELECT auth FROM hosts WHERE room=?').get(room).auth,body.auth))fail(400,'Invalid peer secret');
    const old=this.db.prepare('SELECT auth FROM peers WHERE room=? AND peer=?').get(room,peer);
    if(old&&!matches(old.auth,body.auth))fail(409,'Peer already registered');
    if(!old){
     if(this.db.prepare('SELECT count(*) AS n FROM peers WHERE room=?').get(room).n>=Limits.peers)fail(429,'Peer limit');
     if(this.db.prepare('SELECT peer FROM peers WHERE room=? AND auth=?').get(room,hash(body.auth)))fail(409,'Peer secret already used');
     this.db.prepare('INSERT INTO peers(room,peer,auth) VALUES (?,?,?)').run(room,peer,hash(body.auth));
    }
    send(res,200,{ok:true});return;
   }
   const sender=dir==='h2p'?'host':'phone',recipient=sender==='host'?'phone':'host';
   const role=this.role(room,peer,token);
   const requireSender=()=>{if(role!==sender)fail(403,'Forbidden');};
   const requireRecipient=()=>{if(role!==recipient)fail(403,'Forbidden');};
   const verifyAgain=()=>{this.requireRoom(room);if(this.role(room,peer,token)!==role)fail(403,'Forbidden');};
   if(!id){
    if(method!=='GET')fail(405,'Method not allowed');requireRecipient();
    const rows=this.db.prepare('SELECT * FROM messages WHERE room=? AND peer=? AND dir=? AND committed=1 AND ackedAt IS NULL AND expiresAt>? ORDER BY createdAt,id').all(room,peer,dir,this.now());
    send(res,200,rows.map(r=>this.manifest(r)));return;
   }
   const key=[room,peer,dir,id];
   if(!tail){
    if(method==='GET'){
     const row=this.requireMessage(key);
     if(role===recipient&&!row.committed)fail(404,'Message unavailable');
     send(res,200,this.manifest(row));return;
    }
    if(method!=='PUT')fail(405,'Method not allowed');requireSender();
    const body=await readJson(req);verifyAgain();
    const {parts,totalBytes}=body;
    if(!Number.isSafeInteger(parts)||parts<1||parts>Limits.parts||!Number.isSafeInteger(totalBytes)||totalBytes<parts*28||totalBytes>parts*Limits.chunk||totalBytes>Limits.total)fail(400,'Invalid manifest');
    this.prune();
    const old=this.message(key);
    if(old){
     if(old.parts!==parts||old.totalBytes!==totalBytes)fail(409,'Manifest already exists with different size');
     send(res,200,this.manifest(old));return;
    }
    if(this.db.prepare('SELECT count(*) AS n FROM messages').get().n>=Limits.messages)fail(429,'Message limit');
    if(this.db.prepare('SELECT coalesce(sum(parts),0) AS n FROM messages WHERE purged=0').get().n+parts>Limits.partsReserved)fail(429,'Part limit');
    const reserved=this.db.prepare('SELECT coalesce(sum(totalBytes),0) AS n FROM messages WHERE purged=0').get().n;
    if(totalBytes+reserved>this.quota)fail(429,'Mailbox quota exceeded');
    const created=this.now();
    this.db.prepare('INSERT INTO messages(room,peer,dir,id,parts,totalBytes,createdAt,expiresAt) VALUES (?,?,?,?,?,?,?,?)').run(...key,parts,totalBytes,created,created+this.ttl);
    send(res,200,this.manifest(this.message(key)));return;
   }
   let row=this.requireMessage(key);
   if(tail==='commit'){
    if(method!=='POST')fail(405,'Method not allowed');requireSender();
    if(!row.committed){
     const chunks=this.chunks(key);
     if(chunks.length!==row.parts||chunks.reduce((n,c)=>n+c.size,0)!==row.totalBytes)fail(409,'Missing or incorrect-sized parts');
     this.db.prepare('UPDATE messages SET committed=1 WHERE room=? AND peer=? AND dir=? AND id=?').run(...key);
    }
    send(res,200,this.manifest(this.message(key)));return;
   }
   if(tail==='ack'){
    if(method!=='POST')fail(405,'Method not allowed');requireRecipient();
    if(!row.committed)fail(409,'Message not committed');
    if(row.ackedAt===null)this.db.prepare('UPDATE messages SET ackedAt=? WHERE room=? AND peer=? AND dir=? AND id=?').run(this.now(),...key);
    send(res,200,this.manifest(this.message(key)));return;
   }
   const index=Number(indexStr);
   if(index>=row.parts)fail(400,'Invalid part index');
   if(method==='GET'){
    requireRecipient();
    if(!row.committed||row.purged)fail(404,'Part unavailable');
    const c=this.db.prepare('SELECT size FROM chunks WHERE room=? AND peer=? AND dir=? AND id=? AND idx=?').get(...key,index);
    if(!c)fail(404,'Part unavailable');
    const data=fs.readFileSync(this.file(...key,index));
    if(data.length!==c.size)fail(503,'Part unavailable');
    sendPart(res,data);return;
   }
   if(method!=='PUT')fail(405,'Method not allowed');requireSender();
   const data=await readBody(req,Limits.chunk);verifyAgain();
   row=this.requireMessage(key);
   if(data.length<28)fail(400,'Invalid encrypted part');
   const existing=this.db.prepare('SELECT size FROM chunks WHERE room=? AND peer=? AND dir=? AND id=? AND idx=?').get(...key,index);
   if(existing){
    if(data.length!==existing.size)fail(409,'Part size already fixed');
    send(res,200,this.manifest(row));return;
   }
   if(row.committed)fail(409,'Message already committed');
   const chunks=this.chunks(key),used=chunks.reduce((n,c)=>n+c.size,0),remaining=row.parts-chunks.length-1;
   if(used+data.length+remaining*28>row.totalBytes||used+data.length+remaining*Limits.chunk<row.totalBytes)fail(409,'Parts cannot match manifest size');
   writeAtomic(this.file(...key,index),data);
   this.db.prepare('INSERT INTO chunks(room,peer,dir,id,idx,size) VALUES (?,?,?,?,?,?)').run(...key,index,data.length);
   send(res,200,this.manifest(row));
  }catch(error){
   if(error instanceof HttpError)send(res,error.status,{error:error.message});
   else{console.error('Offline mailbox operation failed');send(res,503,{error:'Mailbox unavailable'});}
  }finally{
   this.inflight--;
   if(!req.complete)req.resume();
  }
 }
}
