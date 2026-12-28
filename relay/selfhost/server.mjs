import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { timingSafeEqual } from 'node:crypto';
import { WebSocket, WebSocketServer } from 'ws';
import { OfflineMailbox } from './offline-mailbox.mjs';
import { createUpdateMirror } from './update-mirror.mjs';
import { createUpdatePush } from './update-push.mjs';

const code=process.env.LINKBRIDGE_ENROLLMENT;
if(!code||code.length<32||code.length>128)throw Error('Set a private LINKBRIDGE_ENROLLMENT (32-128 characters)');
const port=Number(process.env.PORT||17781);
const state=process.env.LINKBRIDGE_STATE||path.resolve('rooms.json');
const maxRooms=3,maxFrame=65536,maxBytes=550*1024*1024,maxSockets=12,maxWaiting=3;
const pattern=/^\/v1\/connect\/([a-f0-9]{64})\/(host|phone)$/;
const enrollPattern=/^\/v1\/(enroll|revoke)\/([a-f0-9]{64})$/;
let rooms=new Set();
try{const raw=JSON.parse(fs.readFileSync(state,'utf8'));if(!Array.isArray(raw)||raw.length>maxRooms||raw.some(v=>typeof v!=='string'||!/^[a-f0-9]{64}$/.test(v)))throw Error('Invalid room registry');rooms=new Set(raw);}
catch(e){if(e.code!=='ENOENT')throw e;}
function persist(next){
 fs.mkdirSync(path.dirname(state),{recursive:true,mode:0o700});
 const temp=state+'.tmp';
 fs.writeFileSync(temp,JSON.stringify([...next]),{mode:0o600});
 fs.renameSync(temp,state);
 rooms=next;
}
function authorized(req){
 const a=Buffer.from(req.headers.authorization||''),b=Buffer.from('Bearer '+code);
 return a.length===b.length&&timingSafeEqual(a,b);
}
function respond(res,status,body){res.writeHead(status,{'Content-Type':'text/plain','Cache-Control':'no-store'});res.end(body);}
const mailbox=new OfflineMailbox(process.env.LINKBRIDGE_OFFLINE_STATE||state+'.offline', {isEnrolled:room=>rooms.has(room),authorizeEnrollment:authorized});
const updateMirror=createUpdateMirror(process.env.LINKBRIDGE_UPDATE_MIRROR);
const pushToken=process.env.LINKBRIDGE_UPDATE_PUSH_TOKEN;
const updatePush=createUpdatePush(process.env.LINKBRIDGE_UPDATE_MIRROR,pushToken===code?undefined:pushToken);
const wss=new WebSocketServer({noServer:true,maxPayload:maxFrame,perMessageDeflate:false});
const live=new Map();
function disconnect(ws){
 const entry=live.get(ws);if(!entry)return;
 live.delete(ws);clearTimeout(entry.deadline);
 if(entry.peer){
  const opposite=live.get(entry.peer);
  if(opposite){live.delete(entry.peer);clearTimeout(opposite.deadline);try{entry.peer.close(1000,'Peer closed');}catch{}}
 }
 try{if(ws.readyState===WebSocket.OPEN)ws.close(1000,'Closed');}catch{}
}
function closeRoom(room){for(const [ws,v] of live)if(v.room===room)disconnect(ws);}
const server=http.createServer((req,res)=>{
 const route=req.url;
 if(route?.startsWith('/v2/offline/')){void mailbox.handle(req,res);return;}
 if(route?.startsWith('/updates/')){void updateMirror(req,res);return;}
 if(route?.startsWith('/push/')){void updatePush(req,res);return;}
 if(req.method==='GET'&&route==='/healthz'){respond(res,200,'LinkBridge relay v1');return;}
 if(req.method==='GET'&&route==='/v1/activated'){
  if(!authorized(req)){respond(res,401,'Unauthorized');return;}
  res.writeHead(200,{'Content-Type':'application/json','Cache-Control':'no-store'});res.end(JSON.stringify([...rooms]));return;
 }
 const m=enrollPattern.exec(route||'');
 if(req.method!=='POST'||!m){respond(res,404,'Not found');return;}
 if(!authorized(req)){respond(res,401,'Unauthorized');return;}
 const [,operation,room]=m;
 try{
  const next=new Set(rooms);
  if(operation==='enroll'){
   if(next.has(room)){respond(res,200,'OK');return;}
   if(next.size>=maxRooms){respond(res,429,'Activation limit');return;}
   next.add(room);
  }else{next.delete(room);}
  persist(next);
  if(operation==='revoke'){closeRoom(room);mailbox.revoke(room);}
  respond(res,200,'OK');
 }catch{respond(res,500,'Registry unavailable');}
});
server.requestTimeout=15000;server.headersTimeout=10000;server.keepAliveTimeout=5000;
function reject(socket,code,reason){socket.end('HTTP/1.1 '+code+' '+reason+'\r\nConnection: close\r\nContent-Length: 0\r\n\r\n');}
server.on('upgrade',(req,socket,head)=>{
 const m=pattern.exec(req.url||'');
 if(!m){reject(socket,404,'Not Found');return;}
 const [,room,role]=m;
 if(!rooms.has(room)){reject(socket,403,'Forbidden');return;}
 const members=[...live].filter(([ws,e])=>e.room===room&&ws.readyState===WebSocket.OPEN);
 if(members.length>=maxSockets||members.filter(([,e])=>e.role===role&&!e.peer).length>=maxWaiting){reject(socket,429,'Too Many Requests');return;}
 wss.handleUpgrade(req,socket,head,ws=>{
  const entry={room,role,peer:null,pending:false,bytes:0,alive:true,deadline:null};live.set(ws,entry);
  ws.on('pong',()=>{entry.alive=true;});
  ws.on('error',()=>disconnect(ws));ws.on('close',()=>disconnect(ws));
  ws.on('message',(data,binary)=>{
   const peer=entry.peer,other=live.get(peer);
   if(!other||peer.readyState!==WebSocket.OPEN){disconnect(ws);return;}
   if(binary){
    if(!data.length||data.length>maxFrame||entry.pending||entry.bytes+data.length>maxBytes){disconnect(ws);return;}
    entry.bytes+=data.length;entry.pending=true;
    peer.send(data,{binary:true},err=>{if(err)disconnect(ws);});
   }else{
    if(data.toString()!=='ack'||!other.pending){disconnect(ws);return;}
    other.pending=false;peer.send('ack',err=>{if(err)disconnect(ws);});
   }
  });
  const candidate=members.find(([,e])=>e.role!==role&&!e.peer);
  if(candidate){
   const [peer,other]=candidate;entry.peer=peer;other.peer=ws;clearTimeout(other.deadline);
   peer.send('ready',err=>{if(err)disconnect(ws);});ws.send('ready',err=>{if(err)disconnect(ws);});
  }else{
   ws.send('waiting',err=>{if(err)disconnect(ws);});
   if(role==='phone')entry.deadline=setTimeout(()=>disconnect(ws),15000);
  }
 });
});
const heartbeat=setInterval(()=>{
 for(const [ws,e] of live){
  if(!e.alive){disconnect(ws);ws.terminate();continue;}
  e.alive=false;try{ws.ping();}catch{disconnect(ws);}
 }
},30000);
heartbeat.unref();
server.listen(port,'127.0.0.1',()=>console.log('LinkBridge relay health endpoint ready on loopback'));
function stop(){clearInterval(heartbeat);for(const [ws] of live){disconnect(ws);ws.terminate();}server.close(()=>{mailbox.close();process.exit(0);});setTimeout(()=>process.exit(0),2000).unref();}
process.on('SIGTERM',stop);process.on('SIGINT',stop);
